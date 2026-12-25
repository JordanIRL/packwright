using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>
/// The choices for signing the scripts Packwright writes, and the exact files they cover. Used under Build &amp; test, and
/// beside the export of a remediation that has no package.
/// </summary>
public sealed partial class SigningViewModel : ObservableObject
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;
    private bool _refreshing;
    private bool _looked;

    public SigningViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
        Groups = (IsRemediationOnly
            ? new[] { SigningGroup.Remediation, SigningGroup.PublishScripts }
            : Enum.GetValues<SigningGroup>()).Select(g => new SigningGroupViewModel(this, session.Project, g)).ToList();
    }

    private SigningSettings Settings => _session.Project.Signing;

    public bool IsRemediationOnly => _session.Project.RemediationOnly;

    public string Intro => IsRemediationOnly
        ? "Adds your organisation's signature to the exported scripts, for devices that only run signed scripts."
        : "Adds your organisation's signature to the scripts Packwright writes, for devices that only run signed scripts.";

    public bool IsEnabled
    {
        get => Settings.Enabled;
        set
        {
            if (Settings.Enabled == value)
            {
                return;
            }

            Settings.Enabled = value;
            FindCertificates();

            // With a single certificate there's nothing to choose between.
            if (value && Settings.Thumbprint.Length == 0 && Certificates.Count == 1)
            {
                Settings.Thumbprint = Certificates[0].Certificate.Thumbprint;
            }

            Changed();
        }
    }

    // ------------------------------------------------------------------ certificate

    /// <summary>The certificates that can sign at the moment.</summary>
    [ObservableProperty] public partial IReadOnlyList<SigningCertificateOption> Certificates { get; private set; } = [];

    public bool HasCertificates => Certificates.Count > 0;

    public SigningCertificateOption? SelectedCertificate
    {
        get => Certificates.FirstOrDefault(c => c.Certificate.Thumbprint == Settings.Thumbprint);
        set
        {
            // The list clears its selection while it's being replaced. That isn't a choice.
            if (!_refreshing && value is not null && Settings.Thumbprint != value.Certificate.Thumbprint)
            {
                Settings.Thumbprint = value.Certificate.Thumbprint;
                Changed();
            }
        }
    }

    public string CertificateText => SelectedCertificate?.Detail ?? string.Empty;

    public bool HasCertificateText => CertificateText.Length > 0;

    [RelayCommand]
    private void LookAgain() => Refresh(findCertificates: true);

    private void FindCertificates()
    {
        _looked = true;
        _refreshing = true;
        try
        {
            var now = DateTimeOffset.Now;
            Certificates = _main.Signer.FindCertificates().Where(c => c.Problem(now) is null).Select(c => new SigningCertificateOption(c)).ToList();
        }
        finally
        {
            _refreshing = false;
        }

        OnPropertyChanged(nameof(HasCertificates));
        OnPropertyChanged(nameof(SelectedCertificate));
    }

    // ------------------------------------------------------------------ timestamp

    public string TimestampServer
    {
        get => Settings.TimestampServer;
        set
        {
            if (Settings.TimestampServer != value)
            {
                Settings.TimestampServer = value;
                Changed();
            }
        }
    }

    public string TimestampText => Settings.TimestampServer.Length > 0
        ? "Windows asks this service for a timestamp for each file. The scripts themselves aren't sent. The signatures then stay valid after the certificate expires."
        : SelectedCertificate is { } selected
            ? $"Optional. Without a timestamp, the signatures stop being valid when the certificate expires on {SigningCertificate.Day(selected.Certificate.ValidTo)}."
            : "Optional. A timestamp keeps the signatures valid after the certificate expires.";

    // ------------------------------------------------------------------ files

    public IReadOnlyList<SigningGroupViewModel> Groups { get; }

    /// <summary>Exactly what the next build or export signs.</summary>
    [ObservableProperty] public partial IReadOnlyList<string> Files { get; private set; } = [];

    [ObservableProperty] public partial string FilesHeading { get; private set; } = string.Empty;

    /// <summary>Why the files can't be listed.</summary>
    [ObservableProperty] public partial string FilesProblem { get; private set; } = string.Empty;

    public bool HasFilesProblem => FilesProblem.Length > 0;

    partial void OnFilesProblemChanged(string value) => OnPropertyChanged(nameof(HasFilesProblem));

    public string UnsignedText => IsRemediationOnly
        ? "README.txt isn't a script, so it has no signature."
        : "Installers, support files and the toolkit's own module stay as they are.";

    [ObservableProperty] public partial IReadOnlyList<ValidationIssueView> Issues { get; private set; } = [];

    public bool HasIssues => Issues.Count > 0;

    internal void Changed()
    {
        _main.RefreshSession(force: true);
        Refresh();
    }

    /// <summary>Shows the project as it is now.</summary>
    /// <param name="findCertificates">Also look for certificates added or removed in Windows.</param>
    public void Refresh(bool findCertificates = false)
    {
        if (findCertificates || (!_looked && IsEnabled))
        {
            FindCertificates();
        }

        if (findCertificates)
        {
            // The checks look the certificate up too.
            _main.RefreshSession(force: true);
        }

        Issues = ValidationIssueView.From(_session.Issues.Where(i => i.Area == IssueArea.Signing));
        RefreshFiles();
        OnPropertyChanged(nameof(HasIssues));
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(SelectedCertificate));
        OnPropertyChanged(nameof(CertificateText));
        OnPropertyChanged(nameof(HasCertificateText));
        OnPropertyChanged(nameof(TimestampServer));
        OnPropertyChanged(nameof(TimestampText));
    }

    private void RefreshFiles()
    {
        var project = _session.Project;
        IReadOnlyList<SigningFile> all = [];
        var problem = string.Empty;
        if (project.Signing.Enabled)
        {
            try
            {
                all = SigningPlan.Expected(project, _session.ActiveToolkit?.Path, _main.Extensions.Root);
                problem = IsRemediationOnly || _session.ActiveToolkit is not null ? string.Empty
                    : "Add PSAppDeployToolkit to see the extensions and settings files that belong to it.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem = $"Couldn't read the files to sign: {ex.Message}";
            }
        }

        foreach (var group in Groups)
        {
            group.Show(all.Count(f => f.Group == group.Group));
        }

        Files = [.. all.Where(f => SigningPlan.Includes(project, f.Group)).Select(f => f.Path)];
        FilesHeading = $"{(IsRemediationOnly ? "The next export signs" : "The next build signs")} {(Files.Count == 1 ? "1 file" : $"{Files.Count} files")}";
        FilesProblem = problem;
    }
}

/// <summary>A certificate to choose.</summary>
public sealed record SigningCertificateOption(SigningCertificate Certificate)
{
    public string Title => $"{Certificate.Name}, expires {SigningCertificate.Day(Certificate.ValidTo)}";

    public string Detail => $"Issued by {Certificate.Issuer}. Thumbprint {Certificate.Thumbprint}.";

    public override string ToString() => Title;
}

/// <summary>One kind of file that can be signed.</summary>
public sealed partial class SigningGroupViewModel(SigningViewModel owner, PackageProject project, SigningGroup group) : ObservableObject
{
    public SigningGroup Group { get; } = group;

    public string Title => Group switch
    {
        SigningGroup.DeploymentScript => "Deployment script",
        SigningGroup.Extensions => "Extensions without a signature",
        SigningGroup.SettingsFiles => "Toolkit settings and text",
        SigningGroup.DetectionScript => "Detection script",
        SigningGroup.Remediation => "Removal remediation",
        _ => "Publishing scripts",
    };

    public string Description => Group switch
    {
        SigningGroup.DeploymentScript => "Always signed.",
        SigningGroup.Extensions => "PowerShell loads these with the deployment script. Extensions that already have a signature keep it.",
        SigningGroup.SettingsFiles => "config.psd1 and strings.psd1. PowerShell doesn't check them when the package runs, so only sign them if your organisation asks for it.",
        SigningGroup.DetectionScript => "Needed when Require a signed script is on for the detection rule.",
        SigningGroup.Remediation when project.RemediationOnly => "Detect.ps1 and Remediate.ps1. Always signed.",
        SigningGroup.Remediation => "Detect.ps1 and Remediate.ps1, in builds and exports.",
        _ => "For administrators whose PC only runs signed scripts.",
    };

    /// <summary>False for scripts that signing always includes.</summary>
    public bool CanChoose => Group != SigningGroup.DeploymentScript && !(Group == SigningGroup.Remediation && project.RemediationOnly);

    public bool IsIncluded
    {
        get => !CanChoose || Group switch
        {
            SigningGroup.Extensions => project.Signing.Extensions,
            SigningGroup.SettingsFiles => project.Signing.SettingsFiles,
            SigningGroup.DetectionScript => project.Signing.DetectionScript,
            SigningGroup.Remediation => project.Signing.Remediation,
            _ => project.Signing.PublishScripts,
        };
        set
        {
            if (!CanChoose || IsIncluded == value)
            {
                return;
            }

            switch (Group)
            {
                case SigningGroup.Extensions:
                    project.Signing.Extensions = value;
                    break;
                case SigningGroup.SettingsFiles:
                    project.Signing.SettingsFiles = value;
                    break;
                case SigningGroup.DetectionScript:
                    project.Signing.DetectionScript = value;
                    break;
                case SigningGroup.Remediation:
                    project.Signing.Remediation = value;
                    break;
                default:
                    project.Signing.PublishScripts = value;
                    break;
            }

            owner.Changed();
        }
    }

    /// <summary>How many files of this kind the package has.</summary>
    [ObservableProperty] public partial string CountText { get; private set; } = string.Empty;

    internal void Show(int count)
    {
        CountText = count switch
        {
            0 => "None in this package",
            1 => "1 file",
            _ => $"{count} files",
        };
        OnPropertyChanged(nameof(IsIncluded));
    }
}