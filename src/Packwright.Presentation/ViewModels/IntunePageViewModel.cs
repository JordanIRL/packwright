using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>The Win32 app as it appears in Intune and the Company Portal.</summary>
public sealed partial class IntunePageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;

    public IntunePageViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
    }

    public override string Title => "Intune";

    public override string Subtitle => "How the app appears in Intune and the Company Portal, and how Intune runs it.";

    public override string Icon => "cloud-upload";

    public IntuneSettings Intune => _session.Project.Intune;

    public PackageProject Project => _session.Project;

    public ObservableCollection<ReturnCodeEntry> ReturnCodes => Intune.ReturnCodes;

    /// <summary>The app's name in Intune and the Company Portal: its name alone, as the publisher has its own field.</summary>
    public string IntuneName => IntuneArtifacts.DisplayName(Project) is { Length: > 0 } name ? name : "Not set";

    public string IntunePublisher => IntuneArtifacts.Publisher(Project) is { Length: > 0 } publisher ? publisher : "Not set";

    public string IntuneVersion => Project.App.Version.Trim() is { Length: > 0 } version ? version : "Not set";

    public string InstallCommand => IntuneArtifacts.InstallCommand(Project);

    public string UninstallCommand => IntuneArtifacts.UninstallCommand(Project);

    public string DefaultInstallCommand => IntuneArtifacts.InstallCommand(WithoutOverrides());

    public string DefaultUninstallCommand => IntuneArtifacts.UninstallCommand(WithoutOverrides());

    public IReadOnlyList<ChoiceItem> InstallExperiences { get; } =
    [
        new("system", "System (all users)"),
        new("user", "Signed-in user"),
    ];

    public ChoiceItem SelectedInstallExperience
    {
        get => InstallExperiences.FirstOrDefault(c => c.Value == Intune.InstallExperience) ?? InstallExperiences[0];
        set
        {
            if (value is not null && Intune.InstallExperience != value.Value)
            {
                Intune.InstallExperience = value.Value;
                Project.App.RequireAdmin = value.Value == "system";
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasRemovalConflict));
            }
        }
    }

    public IReadOnlyList<ChoiceItem> RestartBehaviors { get; } =
    [
        new("basedOnReturnCode", "Restart based on the return code"),
        new("allow", "Intune may restart the device"),
        new("suppress", "Never restart"),
        new("force", "Always restart"),
    ];

    public ChoiceItem SelectedRestartBehavior
    {
        get => RestartBehaviors.FirstOrDefault(c => c.Value == Intune.RestartBehavior) ?? RestartBehaviors[0];
        set
        {
            if (value is not null)
            {
                Intune.RestartBehavior = value.Value;
                OnPropertyChanged();
            }
        }
    }

    public IReadOnlyList<ChoiceItem> DeployModes { get; } =
    [
        new(string.Empty, "Toolkit decides (Auto)"),
        new("Interactive", "Interactive"),
        new("NonInteractive", "Non-interactive"),
        new("Silent", "Silent"),
    ];

    public ChoiceItem SelectedDeployMode
    {
        get => DeployModes.FirstOrDefault(c => c.Value == (Intune.DeployMode == "Auto" ? string.Empty : Intune.DeployMode)) ?? DeployModes[0];
        set
        {
            if (value is not null)
            {
                Intune.DeployMode = value.Value;
                OnPropertyChanged();
                RefreshCommands();
            }
        }
    }

    public double MaxRuntime
    {
        get => Intune.MaxRuntimeMinutes;
        set
        {
            Intune.MaxRuntimeMinutes = double.IsNaN(value) ? 60 : (int)Math.Clamp(Math.Round(value), 10, 1440);
            OnPropertyChanged();
        }
    }

    // ------------------------------------------------------------------ removal remediation

    private TestReport? _latestTest;
    private RemovalPlan? _removal;

    private RemovalPlan Removal => _removal ??= RemovalPlan.For(Project, _latestTest);

    public bool RemovesUserCopies
    {
        get => Intune.RemovalScope == RemovalScope.InstalledByUsers;
        set
        {
            if (value)
            {
                SetRemovalScope(RemovalScope.InstalledByUsers);
            }
        }
    }

    public bool RemovesEveryCopy
    {
        get => Intune.RemovalScope == RemovalScope.Everywhere;
        set
        {
            if (value)
            {
                SetRemovalScope(RemovalScope.Everywhere);
            }
        }
    }

    public bool RemovalCanFind => Removal.CanFind;

    public string RemovalCantFindText => RemovalPlan.CantFindMessage;

    public IReadOnlyList<string> RemovalSummary => Removal.Summary();

    /// <summary>Where the cleanup comes from: the latest full lifecycle test, or a nudge to run one.</summary>
    public string RemovalTestText
    {
        get
        {
            var text = Removal.Test is { } test && (test.Finished ?? test.Started) is { } when
                ? $"The cleanup includes what the full lifecycle test on {when.ToLocalTime():d MMM} found."
                : "Run the full lifecycle test on Build & test, then build again, to add what the uninstall leaves behind.";
            var leftOut = Removal.LeftOut.Count;
            return leftOut == 0
                ? text
                : text + (leftOut == 1
                    ? " 1 cleanup item uses a toolkit variable a remediation can't, so it's left out."
                    : $" {leftOut} cleanup items use toolkit variables a remediation can't, so they're left out.");
        }
    }

    /// <summary>The remediation would also remove what this package installs.</summary>
    public bool HasRemovalConflict => RemovesEveryCopy || string.Equals(Intune.InstallExperience, "user", StringComparison.OrdinalIgnoreCase);

    private void SetRemovalScope(RemovalScope scope)
    {
        if (Intune.RemovalScope != scope)
        {
            Intune.RemovalScope = scope;
            RefreshRemoval(readTest: false);
        }
    }

    private void RefreshRemoval(bool readTest)
    {
        if (readTest)
        {
            var output = Project.Status.LastBuildOutput;
            _latestTest = !string.IsNullOrWhiteSpace(output)
                ? RemovalPlan.LatestTest(Path.Combine(output, "Sandbox"), Project)
                : null;
        }

        _removal = null;
        OnPropertyChanged(nameof(RemovesUserCopies));
        OnPropertyChanged(nameof(RemovesEveryCopy));
        OnPropertyChanged(nameof(RemovalCanFind));
        OnPropertyChanged(nameof(RemovalSummary));
        OnPropertyChanged(nameof(RemovalTestText));
        OnPropertyChanged(nameof(HasRemovalConflict));
    }

    [ObservableProperty] public partial IReadOnlyList<ValidationIssueView> Issues { get; set; } = [];

    public bool HasIssues => Issues.Count > 0;

    partial void OnIssuesChanged(IReadOnlyList<ValidationIssueView> value) => OnPropertyChanged(nameof(HasIssues));

    public override void OnShown()
    {
        RefreshCommands();
        RefreshRemoval(readTest: true);
    }

    public override void OnProjectChanged()
    {
        RefreshCommands();
        RefreshRemoval(readTest: false);
    }

    private void RefreshCommands()
    {
        Issues = ValidationIssueView.From(_session.Issues.Where(i => i.Area == IssueArea.Intune));
        OnPropertyChanged(nameof(IntuneName));
        OnPropertyChanged(nameof(IntunePublisher));
        OnPropertyChanged(nameof(IntuneVersion));
        OnPropertyChanged(nameof(InstallCommand));
        OnPropertyChanged(nameof(UninstallCommand));
        OnPropertyChanged(nameof(DefaultInstallCommand));
        OnPropertyChanged(nameof(DefaultUninstallCommand));
    }

    /// <summary>A copy of the project with the Intune overrides cleared, to show what the defaults would be.</summary>
    private PackageProject WithoutOverrides() => new()
    {
        App = Project.App,
        Intune = new IntuneSettings { DeployMode = Intune.DeployMode },
    };

    [RelayCommand]
    private void AddReturnCode()
    {
        // A code that isn't listed yet, so the new row doesn't start as a duplicate that stops the build.
        var code = 1;
        while (ReturnCodes.Any(r => r.Code == code))
        {
            code++;
        }

        ReturnCodes.Add(new ReturnCodeEntry { Code = code, Type = "failed" });
    }

    [RelayCommand]
    private void RemoveReturnCode(ReturnCodeEntry entry) => ReturnCodes.Remove(entry);

    [RelayCommand]
    private void ResetReturnCodes()
    {
        ReturnCodes.Clear();
        foreach (var entry in ReturnCodeEntry.Defaults())
        {
            ReturnCodes.Add(entry);
        }
    }

    [RelayCommand]
    private async Task BrowseIcon()
    {
        var path = await _main.Dialogs.OpenFileAsync("Choose the Company Portal icon", FileTypes.Images);
        if (path is not null)
        {
            Intune.IconPath = path;
        }
    }

    [RelayCommand]
    private void ClearIcon() => Intune.IconPath = string.Empty;

    [RelayCommand]
    private async Task CopyText(string text)
    {
        await _main.Dialogs.CopyTextAsync(text);
        _main.ShowToast("Copied.");
    }
}
