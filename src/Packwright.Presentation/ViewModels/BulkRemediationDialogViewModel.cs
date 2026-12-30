using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.App.ViewModels;

/// <summary>Remembers bulk remediation choices for the current app session.</summary>
internal sealed class BulkRemediationPreferences
{
    public RemovalScope Scope { get; set; } = RemovalScope.Everywhere;

    public bool IncludeSubfolders { get; set; }

    public bool RestartIntuneAfterRemoval { get; set; }

    public bool UseWingetLookup { get; set; }

    public bool SignScripts { get; set; }

    public string SigningThumbprint { get; set; } = string.Empty;

    public string TimestampServer { get; set; } = string.Empty;

    public bool SignPublishScript { get; set; }
}

/// <summary>Options shown before generating removal remediations in bulk.</summary>
public sealed partial class BulkRemediationDialogViewModel : DialogViewModel
{
    private readonly MainWindowViewModel _main;
    private bool _refreshingCertificates;
    private bool _lookedForCertificates;
    private bool _wantsOutputFolder;

    internal BulkRemediationDialogViewModel(
        MainWindowViewModel main,
        IReadOnlyList<string> inputPaths,
        BulkRemediationPreferences preferences)
    {
        _main = main;
        InputPaths = inputPaths;
        ConfirmLabel = "Generate";

        var folderCount = inputPaths.Count(Directory.Exists);
        var fileCount = inputPaths.Count - folderCount;
        HasFolders = folderCount > 0;
        SourceSummary = BuildSourceSummary(inputPaths, folderCount, fileCount);
        SourceDetail = HasFolders
            ? "Reads each MSI, EXE and MSIX/APPX installer without running it. Existing remediations are updated, except ones made from a project."
            : "Reads each selected installer without running it. Existing remediations are updated, except ones made from a project.";

        _scope = preferences.Scope;
        _includeSubfolders = preferences.IncludeSubfolders;
        _restartIntuneAfterRemoval = preferences.RestartIntuneAfterRemoval;
        _useWingetLookup = preferences.UseWingetLookup;
        _signScripts = preferences.SignScripts;
        _signingThumbprint = preferences.SigningThumbprint;
        _timestampServer = preferences.TimestampServer;
        _signPublishScript = preferences.SignPublishScript;
        _isSigningExpanded = preferences.SignScripts;

        var currentRoot = main.Settings.RemediationsRoot ?? string.Empty;
        _outputFolder = currentRoot;
        NeedsOutputFolder = string.IsNullOrWhiteSpace(currentRoot) || ValidateOutputFolder(currentRoot) is not null;

        if (_signScripts)
        {
            FindCertificates();
        }

        Revalidate();
    }

    public override string Title => "Generate removal remediations";

    public IReadOnlyList<string> InputPaths { get; }

    public bool HasFolders { get; }

    public string SourceSummary { get; }

    public string SourceDetail { get; }

    public bool NeedsOutputFolder { get; }

    public string DestinationCaption => $"Saves to {NormalizedOutputFolder}";

    private string _outputFolder;

    public string OutputFolder
    {
        get => _outputFolder;
        set
        {
            var next = value ?? string.Empty;
            if (SetProperty(ref _outputFolder, next))
            {
                OnPropertyChanged(nameof(NormalizedOutputFolder));
                OnPropertyChanged(nameof(DestinationCaption));
                Revalidate();
            }
        }
    }

    public string NormalizedOutputFolder => OutputFolder.Trim();

    [ObservableProperty] public partial string OutputFolderProblem { get; private set; } = string.Empty;

    public bool HasOutputFolderProblem => OutputFolderProblem.Length > 0;

    partial void OnOutputFolderProblemChanged(string value) => OnPropertyChanged(nameof(HasOutputFolderProblem));

    [RelayCommand]
    private void BrowseOutputFolder()
    {
        _wantsOutputFolder = true;
        RequestClose();
    }

    [RelayCommand]
    private void UseDefaultOutputFolder() => OutputFolder = AppSettings.DefaultRemediationsFolder;

    internal bool TakeWantsOutputFolder()
    {
        var wanted = _wantsOutputFolder;
        _wantsOutputFolder = false;
        return wanted;
    }

    // ------------------------------------------------------------------ scope & behaviour

    private RemovalScope _scope;

    public RemovalScope Scope
    {
        get => _scope;
        set
        {
            if (SetProperty(ref _scope, value))
            {
                if (value == RemovalScope.Everywhere && RestartIntuneAfterRemoval)
                {
                    RestartIntuneAfterRemoval = false;
                }

                OnPropertyChanged(nameof(RemovesEveryCopy));
                OnPropertyChanged(nameof(RemovesUserCopies));
                OnPropertyChanged(nameof(ShowEveryCopyWarning));
                OnPropertyChanged(nameof(ShowImeRestartConflictWarning));
            }
        }
    }

    public bool RemovesEveryCopy
    {
        get => Scope == RemovalScope.Everywhere;
        set
        {
            if (value)
            {
                Scope = RemovalScope.Everywhere;
            }
        }
    }

    public bool RemovesUserCopies
    {
        get => Scope == RemovalScope.InstalledByUsers;
        set
        {
            if (value)
            {
                Scope = RemovalScope.InstalledByUsers;
            }
        }
    }

    public bool ShowEveryCopyWarning => RemovesEveryCopy;

    public string EveryCopyWarningText =>
        "Removes copies installed by Intune too. Avoid assigning these remediations to devices that still need the apps.";

    private bool _includeSubfolders;

    public bool IncludeSubfolders
    {
        get => _includeSubfolders;
        set => SetProperty(ref _includeSubfolders, value);
    }

    private bool _restartIntuneAfterRemoval;

    public bool RestartIntuneAfterRemoval
    {
        get => _restartIntuneAfterRemoval;
        set
        {
            if (SetProperty(ref _restartIntuneAfterRemoval, value))
            {
                OnPropertyChanged(nameof(ShowImeRestartConflictWarning));
            }
        }
    }

    public bool ShowImeRestartConflictWarning => RemovesEveryCopy && RestartIntuneAfterRemoval;

    public string ImeRestartConflictWarningText =>
        "Triggering an Intune check-in is intended for 'User profiles only' removals so a Required app reinstalls. With 'Every copy', the remediation removes Intune-managed copies too.";

    private bool _useWingetLookup;

    public bool UseWingetLookup
    {
        get => _useWingetLookup;
        set => SetProperty(ref _useWingetLookup, value);
    }

    /// <summary>Also replaces scripts built or exported from a project. Off each time, as it isn't remembered.</summary>
    [ObservableProperty] public partial bool ReplaceProjectRemediations { get; set; }

    // ------------------------------------------------------------------ optional script signing

    private bool _signScripts;
    private string _signingThumbprint;
    private string _timestampServer;
    private bool _signPublishScript;
    private bool _isSigningExpanded;

    public bool IsSigningExpanded
    {
        get => _isSigningExpanded;
        set => SetProperty(ref _isSigningExpanded, value);
    }

    public bool SignScripts
    {
        get => _signScripts;
        set
        {
            if (SetProperty(ref _signScripts, value))
            {
                if (value && !_lookedForCertificates)
                {
                    FindCertificates();
                }

                if (value && _signingThumbprint.Length == 0 && Certificates.Count == 1)
                {
                    _signingThumbprint = Certificates[0].Certificate.Thumbprint;
                    OnPropertyChanged(nameof(SelectedCertificate));
                    OnPropertyChanged(nameof(CertificateText));
                    OnPropertyChanged(nameof(HasCertificateText));
                }

                OnPropertyChanged(nameof(SigningSummary));
                Revalidate();
            }
        }
    }

    [ObservableProperty] public partial IReadOnlyList<SigningCertificateOption> Certificates { get; private set; } = [];

    public bool HasCertificates => Certificates.Count > 0;

    public SigningCertificateOption? SelectedCertificate
    {
        get => Certificates.FirstOrDefault(c => string.Equals(c.Certificate.Thumbprint, _signingThumbprint, StringComparison.OrdinalIgnoreCase));
        set
        {
            if (!_refreshingCertificates && value is not null && !string.Equals(_signingThumbprint, value.Certificate.Thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                _signingThumbprint = value.Certificate.Thumbprint;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CertificateText));
                OnPropertyChanged(nameof(HasCertificateText));
                OnPropertyChanged(nameof(SigningSummary));
                Revalidate();
            }
        }
    }

    public string CertificateText => SelectedCertificate?.Detail ?? string.Empty;

    public bool HasCertificateText => CertificateText.Length > 0;

    public string TimestampServer
    {
        get => _timestampServer;
        set
        {
            var next = value ?? string.Empty;
            if (SetProperty(ref _timestampServer, next))
            {
                Revalidate();
            }
        }
    }

    public bool SignPublishScript
    {
        get => _signPublishScript;
        set => SetProperty(ref _signPublishScript, value);
    }

    public string SigningSummary => !SignScripts
        ? "Script signing · Off"
        : SelectedCertificate is { } chosen
            ? $"Script signing · {chosen.Certificate.Name}"
            : "Script signing · Choose a certificate";

    [ObservableProperty] public partial string SigningProblem { get; private set; } = string.Empty;

    public bool HasSigningProblem => SigningProblem.Length > 0;

    partial void OnSigningProblemChanged(string value) => OnPropertyChanged(nameof(HasSigningProblem));

    [RelayCommand]
    private void LookForCertificatesAgain()
    {
        FindCertificates();
        if (SignScripts && _signingThumbprint.Length == 0 && Certificates.Count == 1)
        {
            _signingThumbprint = Certificates[0].Certificate.Thumbprint;
        }

        OnPropertyChanged(nameof(SelectedCertificate));
        OnPropertyChanged(nameof(CertificateText));
        OnPropertyChanged(nameof(HasCertificateText));
        OnPropertyChanged(nameof(SigningSummary));
        Revalidate();
    }

    private void FindCertificates()
    {
        _lookedForCertificates = true;
        _refreshingCertificates = true;
        try
        {
            var now = DateTimeOffset.Now;
            Certificates = _main.Signer.FindCertificates()
                .Where(c => c.Problem(now) is null)
                .Select(c => new SigningCertificateOption(c))
                .ToList();
        }
        finally
        {
            _refreshingCertificates = false;
        }

        OnPropertyChanged(nameof(HasCertificates));
        OnPropertyChanged(nameof(SelectedCertificate));
        OnPropertyChanged(nameof(CertificateText));
        OnPropertyChanged(nameof(HasCertificateText));
        OnPropertyChanged(nameof(SigningSummary));
    }

    public SigningSettings? BuildSigningSettings() => !SignScripts ? null : new SigningSettings
    {
        Enabled = true,
        Thumbprint = _signingThumbprint,
        TimestampServer = TimestampServer.Trim(),
        Remediation = true,
        PublishScripts = SignPublishScript,
    };

    public BulkRemediationOptions BuildOptions() => new()
    {
        Scope = Scope,
        IncludeSubfolders = HasFolders && IncludeSubfolders,
        RestartIntuneAfterRemoval = RestartIntuneAfterRemoval,
        UseWingetLookup = UseWingetLookup,
        ReplaceProjectRemediations = ReplaceProjectRemediations,
        Author = _main.Settings.Author,
        Company = _main.Settings.Company,
        Signing = BuildSigningSettings(),
        Signer = _main.Signer,
        Winget = _main.Winget,
    };

    internal void SavePreferences(BulkRemediationPreferences preferences)
    {
        preferences.Scope = Scope;
        if (HasFolders)
        {
            preferences.IncludeSubfolders = IncludeSubfolders;
        }

        preferences.RestartIntuneAfterRemoval = RestartIntuneAfterRemoval;
        preferences.UseWingetLookup = UseWingetLookup;
        preferences.SignScripts = SignScripts;
        preferences.SigningThumbprint = _signingThumbprint;
        preferences.TimestampServer = TimestampServer.Trim();
        preferences.SignPublishScript = SignPublishScript;
    }

    private void Revalidate()
    {
        OutputFolderProblem = ValidateOutputFolder(NormalizedOutputFolder) ?? string.Empty;
        SigningProblem = SignScripts
            ? ScriptSigning.Problem(BuildSigningSettings()!, _main.Signer, DateTimeOffset.Now) ?? string.Empty
            : string.Empty;
        CanConfirm = OutputFolderProblem.Length == 0 && SigningProblem.Length == 0;
    }

    private static string? ValidateOutputFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "Choose a folder where Packwright can save the removal remediations.";
        }

        if (path.Contains('\0') || !Path.IsPathFullyQualified(path))
        {
            return "Enter a full path for the remediations folder.";
        }

        try
        {
            _ = Path.GetFullPath(path);
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ex.Message;
        }
    }

    private static string BuildSourceSummary(IReadOnlyList<string> paths, int folders, int files)
    {
        if (folders == 1 && files == 0)
        {
            return paths[0];
        }

        if (folders == 0 && files == 1)
        {
            return Path.GetFileName(paths[0]);
        }

        if (folders > 0 && files == 0)
        {
            return $"{folders} folders selected";
        }

        if (folders == 0)
        {
            return $"{files} files selected";
        }

        var folderPart = folders == 1 ? "1 folder" : $"{folders} folders";
        var filePart = files == 1 ? "1 file" : $"{files} files";
        return $"{folderPart} and {filePart} selected";
    }
}
