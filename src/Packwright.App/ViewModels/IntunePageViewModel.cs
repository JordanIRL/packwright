using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Generation;
using Packwright.Core.Models;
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

    public string DisplayNamePlaceholder => IntuneArtifacts.DisplayName(WithoutOverrides());

    public string PublisherPlaceholder => IntuneArtifacts.Publisher(WithoutOverrides());

    public string DescriptionPlaceholder => IntuneArtifacts.Description(WithoutOverrides());

    public string InstallCommand => IntuneArtifacts.InstallCommand(Project);

    public string UninstallCommand => IntuneArtifacts.UninstallCommand(Project);

    public string DefaultInstallCommand => IntuneArtifacts.InstallCommand(WithoutOverrides());

    public string DefaultUninstallCommand => IntuneArtifacts.UninstallCommand(WithoutOverrides());

    public IReadOnlyList<ChoiceItem> InstallExperiences { get; } =
    [
        new("system", "System (recommended)"),
        new("user", "User"),
    ];

    public ChoiceItem SelectedInstallExperience
    {
        get => InstallExperiences.FirstOrDefault(c => c.Value == Intune.InstallExperience) ?? InstallExperiences[0];
        set
        {
            if (value is not null)
            {
                Intune.InstallExperience = value.Value;
                OnPropertyChanged();
            }
        }
    }

    public IReadOnlyList<ChoiceItem> RestartBehaviors { get; } =
    [
        new("basedOnReturnCode", "Decide from the return code"),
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

    public decimal? MaxRuntime
    {
        get => Intune.MaxRuntimeMinutes;
        set
        {
            Intune.MaxRuntimeMinutes = (int)Math.Clamp(value ?? 60, 10, 1440);
            OnPropertyChanged();
        }
    }

    [ObservableProperty] public partial IReadOnlyList<ValidationIssueView> Issues { get; set; } = [];

    public bool HasIssues => Issues.Count > 0;

    partial void OnIssuesChanged(IReadOnlyList<ValidationIssueView> value) => OnPropertyChanged(nameof(HasIssues));

    public override void OnShown() => RefreshCommands();

    public override void OnProjectChanged() => RefreshCommands();

    private void RefreshCommands()
    {
        Issues = ValidationIssueView.From(_session.Issues.Where(i => i.Area == IssueArea.Intune));
        OnPropertyChanged(nameof(InstallCommand));
        OnPropertyChanged(nameof(UninstallCommand));
        OnPropertyChanged(nameof(DefaultInstallCommand));
        OnPropertyChanged(nameof(DefaultUninstallCommand));
        OnPropertyChanged(nameof(DisplayNamePlaceholder));
        OnPropertyChanged(nameof(PublisherPlaceholder));
        OnPropertyChanged(nameof(DescriptionPlaceholder));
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

        ReturnCodes.Add(new ReturnCodeEntry { Code = code, Type = "success" });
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
        var path = await _main.Dialogs.OpenFileAsync("Choose the Company Portal icon", Services.Dialogs.Images);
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
