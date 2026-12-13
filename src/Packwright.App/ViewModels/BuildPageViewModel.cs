using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>Checks the project, builds the package and .intunewin, and tests the result.</summary>
public sealed partial class BuildPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;
    private CancellationTokenSource? _cts;

    public BuildPageViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
        Log.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasLog));
        RefreshToolkits();
    }

    public override string Title => "Build & test";

    public override string Subtitle => "Check for problems, build the package and the .intunewin file, then try it out.";

    public override string Icon => "hammer";

    public ProjectSession Session => _session;

    public PackageProject Project => _session.Project;

    public ObservableCollection<ToolkitInfo> Toolkits { get; } = [];

    [ObservableProperty] public partial ToolkitInfo? SelectedToolkit { get; set; }

    public bool HasToolkits => Toolkits.Count > 0;

    [ObservableProperty] public partial bool CreateIntuneWin { get; set; } = true;

    [ObservableProperty] public partial bool CreateSandboxFiles { get; set; } = true;

    [ObservableProperty] public partial bool IsBuilding { get; set; }

    [ObservableProperty] public partial bool IsTesting { get; set; }

    [ObservableProperty] public partial BuildResult? Result { get; set; }

    [ObservableProperty] public partial string? BuildError { get; set; }

    [ObservableProperty] public partial string TestResult { get; set; } = string.Empty;

    public ObservableCollection<string> Log { get; } = [];

    public IReadOnlyList<ValidationIssueView> Errors => ValidationIssueView.From(_session.Issues.Where(i => i.Severity == IssueSeverity.Error));

    public IReadOnlyList<ValidationIssueView> Warnings => ValidationIssueView.From(_session.Issues.Where(i => i.Severity == IssueSeverity.Warning));

    public bool HasErrors => Errors.Count > 0;

    public bool HasWarnings => Warnings.Count > 0;

    public bool IsClean => !HasErrors && !HasWarnings;

    public bool HasWarningsOnlyState => !HasErrors && HasWarnings;

    public bool HasLog => Log.Count > 0;

    public string CheckHeadline => HasErrors
        ? (Errors.Count == 1 ? "1 problem stops the build" : $"{Errors.Count} problems stop the build")
        : HasWarnings
            ? (Warnings.Count == 1 ? "Ready to build, with 1 warning" : $"Ready to build, with {Warnings.Count} warnings")
            : "Ready to build";

    /// <summary>The resolved output folder, or null when the project hasn't been saved and the folder is relative.</summary>
    public string? OutputPath
    {
        get
        {
            var folder = Project.Intune.OutputFolder.Trim();
            if (folder.Length == 0)
            {
                folder = "Output";
            }

            if (Path.IsPathRooted(folder))
            {
                return folder;
            }

            return Project.ProjectDirectory is { } dir ? Path.GetFullPath(Path.Combine(dir, folder)) : null;
        }
    }

    public string OutputDisplay => OutputPath ?? "Save the project first, or choose a folder.";

    public bool HasResult => Result is not null;

    public bool HasBuildError => !string.IsNullOrEmpty(BuildError);

    public bool HasIntuneWin => Result?.IntuneWinFile is not null;

    public bool HasResultWarnings => Result?.Warnings.Count > 0;

    public bool HasTestResult => TestResult.Length > 0;

    public bool CanRunHere => Shell.IsWindows && HasResult;

    public bool CanUseSandbox => Shell.IsSandboxAvailable && HasResult && CreateSandboxFiles;

    public bool IsWindows => Shell.IsWindows;

    public string SandboxHint => !Shell.IsWindows
        ? "Copy the output folder to a Windows PC with Windows Sandbox turned on, then open a .wsb file in the Sandbox folder."
        : Shell.IsSandboxAvailable
            ? "Each test starts a clean copy of Windows, runs the package and copies the logs back to the Sandbox\\Logs folder."
            : "Windows Sandbox isn't turned on. Turn on the Windows Sandbox feature in Windows Features, then restart.";

    public string ResultHeadline => Result is null ? string.Empty
        : $"Built in {Result.Duration.TotalSeconds:0.0} seconds";

    public string IntuneWinName => Result?.IntuneWinFile is { } f ? Path.GetFileName(f) : string.Empty;

    public string IntuneWinSize => Result?.IntuneWinFile is { } f && File.Exists(f) ? $"{new FileInfo(f).Length / 1024.0 / 1024.0:0.0} MB" : string.Empty;

    partial void OnSelectedToolkitChanged(ToolkitInfo? value)
    {
        if (value is not null && Project.Toolkit.Version != value.Version)
        {
            Project.Toolkit.Version = value.Version;
        }

        BuildCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBuildingChanged(bool value) => BuildCommand.NotifyCanExecuteChanged();

    partial void OnResultChanged(BuildResult? value)
    {
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(HasIntuneWin));
        OnPropertyChanged(nameof(HasResultWarnings));
        OnPropertyChanged(nameof(CanRunHere));
        OnPropertyChanged(nameof(CanUseSandbox));
        OnPropertyChanged(nameof(ResultHeadline));
        OnPropertyChanged(nameof(IntuneWinName));
        OnPropertyChanged(nameof(IntuneWinSize));
    }

    partial void OnBuildErrorChanged(string? value) => OnPropertyChanged(nameof(HasBuildError));

    partial void OnTestResultChanged(string value) => OnPropertyChanged(nameof(HasTestResult));

    partial void OnCreateSandboxFilesChanged(bool value) => OnPropertyChanged(nameof(CanUseSandbox));

    public override void OnShown()
    {
        RefreshToolkits();
        RefreshChecks();
    }

    public override void OnProjectChanged() => RefreshChecks();

    private void RefreshChecks()
    {
        OnPropertyChanged(nameof(Errors));
        OnPropertyChanged(nameof(Warnings));
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(HasWarnings));
        OnPropertyChanged(nameof(IsClean));
        OnPropertyChanged(nameof(HasWarningsOnlyState));
        OnPropertyChanged(nameof(CheckHeadline));
        OnPropertyChanged(nameof(OutputPath));
        OnPropertyChanged(nameof(OutputDisplay));
        BuildCommand.NotifyCanExecuteChanged();
    }

    private void RefreshToolkits()
    {
        var current = SelectedToolkit?.Version;
        Toolkits.Clear();
        foreach (var toolkit in _main.Toolkits.List())
        {
            Toolkits.Add(toolkit);
        }

        SelectedToolkit = Toolkits.FirstOrDefault(t => t.Version == Project.Toolkit.Version)
            ?? Toolkits.FirstOrDefault(t => t.Version == current)
            ?? Toolkits.FirstOrDefault(t => t.Version == _main.Settings.DefaultToolkitVersion)
            ?? Toolkits.FirstOrDefault(t => !t.IsPrerelease)
            ?? Toolkits.FirstOrDefault();
        OnPropertyChanged(nameof(HasToolkits));
    }

    private bool CanBuild() => !IsBuilding && SelectedToolkit is not null && !HasErrors;

    [RelayCommand(CanExecute = nameof(CanBuild))]
    private async Task Build()
    {
        if (SelectedToolkit is not { } toolkit)
        {
            return;
        }

        var output = OutputPath;
        if (output is null)
        {
            output = await _main.Dialogs.PickFolderAsync("Choose where to put the package");
            if (output is null)
            {
                return;
            }

            Project.Intune.OutputFolder = output;
            OnPropertyChanged(nameof(OutputPath));
            OnPropertyChanged(nameof(OutputDisplay));
        }

        IsBuilding = true;
        BuildError = null;
        Result = null;
        TestResult = string.Empty;
        Log.Clear();
        _cts = new CancellationTokenSource();
        var progress = new Progress<string>(line => Log.Add(line));
        try
        {
            var options = new BuildOptions
            {
                ToolkitPath = toolkit.Path,
                OutputPath = output,
                CreateIntuneWin = CreateIntuneWin,
                CreateSandboxFiles = CreateSandboxFiles,
            };
            Result = await Task.Run(() => PackageBuilder.BuildAsync(Project, options, progress, _cts.Token));
            _main.ShowToast(Result.IntuneWinFile is null ? "Package built." : $"Built {Path.GetFileName(Result.IntuneWinFile)}.");
        }
        catch (OperationCanceledException)
        {
            BuildError = "The build was stopped.";
        }
        catch (Exception ex)
        {
            BuildError = ex.Message;
        }
        finally
        {
            IsBuilding = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void CancelBuild() => _cts?.Cancel();

    [RelayCommand]
    private async Task ChooseOutputFolder()
    {
        var folder = await _main.Dialogs.PickFolderAsync("Choose where to put the package");
        if (folder is null)
        {
            return;
        }

        if (Project.ProjectDirectory is { } dir && folder.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
        {
            var relative = Path.GetRelativePath(dir, folder);
            Project.Intune.OutputFolder = relative == "." ? "Output" : relative;
        }
        else
        {
            Project.Intune.OutputFolder = folder;
        }

        OnPropertyChanged(nameof(OutputPath));
        OnPropertyChanged(nameof(OutputDisplay));
    }

    [RelayCommand]
    private void GetToolkit() => _main.Navigate<SettingsPageViewModel>();

    [RelayCommand]
    private void GoTo(ValidationIssueView issue) => _main.GoTo(issue.Issue);

    [RelayCommand]
    private void OpenOutput(string which)
    {
        if (Result is null)
        {
            return;
        }

        var path = which switch
        {
            "Package" => Result.PackagePath,
            "Intune" => Result.IntuneWinFile ?? Result.IntunePath,
            "Sandbox" => Result.SandboxPath,
            _ => Path.GetDirectoryName(Result.PackagePath)!,
        };
        Shell.OpenFolder(path);
    }

    [RelayCommand]
    private void TestInSandbox(string mode)
    {
        if (Result is null)
        {
            return;
        }

        var file = mode switch
        {
            "InstallUninstall" => "Test-InstallUninstall.wsb",
            "Interactive" => "Test-Interactive.wsb",
            _ => "Test-Install.wsb",
        };
        var path = Path.Combine(Result.SandboxPath, file);
        if (File.Exists(path))
        {
            Shell.OpenFile(path);
            TestResult = "Windows Sandbox is starting. When the test finishes, open the logs to see what happened.";
        }
    }

    [RelayCommand]
    private async Task OpenTestLogs()
    {
        if (Result is null)
        {
            return;
        }

        var logs = Path.Combine(Result.SandboxPath, "Logs");
        var newest = Directory.Exists(logs)
            ? new DirectoryInfo(logs).EnumerateFiles("*.log", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()
            : null;
        if (newest is null)
        {
            await _main.Dialogs.AskAsync("No logs yet", "Run a sandbox test first. Logs appear here when the test finishes.", "OK");
            return;
        }

        _main.Navigate<LogsPageViewModel>();
        await _main.LogsPage.OpenAsync(newest.FullName);
    }

    [RelayCommand]
    private async Task RunHere(string deploymentType)
    {
        if (Result is null || !Shell.IsWindows)
        {
            return;
        }

        var verb = deploymentType.ToLowerInvariant();
        var answer = await _main.Dialogs.AskAsync(
            $"{deploymentType} on this computer?",
            $"This runs the package's {verb} as an administrator on this computer, showing every dialog. Changes it makes are real.",
            deploymentType,
            "Cancel");
        if (answer != 0)
        {
            return;
        }

        IsTesting = true;
        TestResult = string.Empty;
        try
        {
            var code = await Shell.RunPackageAsync(Result.PackagePath, deploymentType, "Interactive");
            TestResult = $"{deploymentType} finished with exit code {code}. {ExitCodeMeaning(code)}";
        }
        catch (Exception ex)
        {
            TestResult = $"The package didn't start: {ex.Message}";
        }
        finally
        {
            IsTesting = false;
        }
    }

    public static string ExitCodeMeaning(int code) => code switch
    {
        0 => "It succeeded.",
        3010 => "It succeeded and a restart is needed.",
        1641 => "It succeeded and a restart was started.",
        1602 => "The user deferred it.",
        1618 => "Another installation was running, or a dialog timed out.",
        60001 => "The script stopped with an error. Open the log to see why.",
        60008 => "The toolkit module couldn't be loaded. Check that the PSAppDeployToolkit folder is complete.",
        _ => "Open the log to see what happened.",
    };
}
