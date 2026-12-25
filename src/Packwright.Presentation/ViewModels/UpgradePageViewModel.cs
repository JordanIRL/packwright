using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>
/// The Upgrade tab: what the package does on a device that has another version of the app or an app it replaces, and how
/// that differs from updating the installer in the project and from supersedence in Intune.
/// </summary>
public sealed partial class UpgradePageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;
    private bool _syncing;

    public UpgradePageViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
        LegacyApps = new(session.Project.Upgrade.LegacyApps.Select(a => new LegacyAppViewModel(a, this)));
        SelectedOlder = OlderChoices.First(c => c.Value == Settings.Older);
        SelectedNewer = NewerChoices.First(c => c.Value == Settings.Newer);
        Refresh();
    }

    public override string Title => "Upgrade";

    public override string Subtitle => "What the package does when another version is already installed.";

    public override string Icon => "refresh-cw";

    private UpgradeSettings Settings => _session.Project.Upgrade;

    // ------------------------------------------------------------------ rules

    public IReadOnlyList<OlderVersionChoice> OlderChoices { get; } =
    [
        new(OlderVersionAction.Installer, "Let the installer handle it", "Recommended. Most installers replace an older version themselves and keep its settings."),
        new(OlderVersionAction.Remove, "Uninstall older versions first", "For installers that leave the old version behind. If the new install then fails, the device is left without the app."),
    ];

    public IReadOnlyList<NewerVersionChoice> NewerChoices { get; } =
    [
        new(NewerVersionAction.Installer, "Let the installer handle it", "Many installers refuse to go back to an older version. Some replace the newer one."),
        new(NewerVersionAction.Skip, "Leave it and finish", "The package reports success without changing anything. Detection has to accept the newer version."),
        new(NewerVersionAction.Stop, "Stop with an error", $"The package changes nothing and exits with {UpgradePlan.NewerVersionExitCode}, so Intune reports a failure."),
    ];

    [ObservableProperty] public partial OlderVersionChoice? SelectedOlder { get; set; }

    [ObservableProperty] public partial NewerVersionChoice? SelectedNewer { get; set; }

    partial void OnSelectedOlderChanged(OlderVersionChoice? value)
    {
        if (!_syncing && value is not null && Settings.Older != value.Value)
        {
            Settings.Older = value.Value;
            Changed();
        }
    }

    partial void OnSelectedNewerChanged(NewerVersionChoice? value)
    {
        if (!_syncing && value is not null && Settings.Newer != value.Value)
        {
            Settings.Newer = value.Value;
            Changed();
        }
    }

    /// <summary>False for MSIX packages and patches, whose versions Windows compares itself.</summary>
    [ObservableProperty] public partial bool CanCheckVersions { get; private set; } = true;

    public ObservableCollection<LegacyAppViewModel> LegacyApps { get; }

    public bool HasLegacyApps => LegacyApps.Count > 0;

    [RelayCommand]
    private void AddLegacyApp()
    {
        var app = new LegacyApp();
        Settings.LegacyApps.Add(app);
        LegacyApps.Add(new LegacyAppViewModel(app, this));
        OnPropertyChanged(nameof(HasLegacyApps));
        Changed();
    }

    internal void Remove(LegacyAppViewModel row)
    {
        Settings.LegacyApps.Remove(row.App);
        LegacyApps.Remove(row);
        OnPropertyChanged(nameof(HasLegacyApps));
        Changed();
    }

    internal void Changed()
    {
        _main.RefreshSession(force: true);
        Refresh();
    }

    // ------------------------------------------------------------------ what it does

    /// <summary>Everything the package will do, with the publisher, identity, versions and commands.</summary>
    [ObservableProperty] public partial IReadOnlyList<UpgradeAction> Actions { get; private set; } = [];

    public bool HasActions => Actions.Count > 0;

    [ObservableProperty] public partial IReadOnlyList<ValidationIssueView> Issues { get; private set; } = [];

    public bool HasIssues => Issues.Count > 0;

    /// <summary>What Intune does with the version published before, in one sentence.</summary>
    [ObservableProperty] public partial string IntuneText { get; private set; } = string.Empty;

    /// <summary>The latest upgrade test of this build, or that there isn't one.</summary>
    [ObservableProperty] public partial string TestText { get; private set; } = string.Empty;

    [ObservableProperty] public partial string TestTone { get; private set; } = "Muted";

    public string TestIcon => TestTone switch { "Success" => "circle-check", "Warning" => "triangle-alert", "Error" => "circle-x", _ => "circle-minus" };

    partial void OnActionsChanged(IReadOnlyList<UpgradeAction> value) => OnPropertyChanged(nameof(HasActions));

    partial void OnIssuesChanged(IReadOnlyList<ValidationIssueView> value) => OnPropertyChanged(nameof(HasIssues));

    partial void OnTestToneChanged(string value) => OnPropertyChanged(nameof(TestIcon));

    public override void OnShown() => Refresh();

    public override void OnProjectChanged() => Refresh();

    private void Refresh()
    {
        var project = _session.Project;
        var plan = UpgradePlan.For(project);

        // Opening another project or updating the installer replaces the settings, not this page's choices.
        _syncing = true;
        SelectedOlder = OlderChoices.First(c => c.Value == Settings.Older);
        SelectedNewer = NewerChoices.First(c => c.Value == Settings.Newer);
        _syncing = false;

        // Rules that a changed installer no longer allows stay visible, so they can be turned off.
        CanCheckVersions = !plan.InstallerKindHandlesVersions || plan.ChecksVersions;
        var actions = plan.Actions();
        if (!actions.Select(a => (a.Title, a.Publisher, a.Identity, a.Versions, a.CommandText)).SequenceEqual(Actions.Select(a => (a.Title, a.Publisher, a.Identity, a.Versions, a.CommandText))))
        {
            Actions = actions;
        }

        var issues = ValidationIssueView.From(_session.Issues.Where(i => i.Area == IssueArea.Upgrade && i.Target is not LegacyApp));
        if (!issues.Select(i => i.Message).SequenceEqual(Issues.Select(i => i.Message)))
        {
            Issues = issues;
        }

        foreach (var row in LegacyApps)
        {
            row.Problems = string.Join(Environment.NewLine, _session.Issues.Where(i => i.Area == IssueArea.Upgrade && ReferenceEquals(i.Target, row.App)).Select(i => i.Message));
        }

        var publishing = project.Publishing;
        var previous = publishing.PreviousVersions(project.Status.LastBuildId).FirstOrDefault();
        IntuneText = previous is null ? "Nothing was published from this project before, so there's nothing to supersede yet."
            : !publishing.SupersedePrevious ? $"{previous.Title} was published before. The next version won't be linked to it."
            : publishing.UninstallPrevious ? $"Intune uninstalls {previous.Title} before it installs the next version."
            : $"Intune lets the next version update {previous.Title} in place.";
        RefreshTest(project);
    }

    private void RefreshTest(PackageProject project)
    {
        if (project.Status.LastUpgradeTest is not { } test)
        {
            (TestText, TestTone) = ("No upgrade has been tested yet.", "Muted");
            return;
        }

        var inputs = $"{test.Previous} → {test.Target}";
        if (test.BuildId != project.Status.LastBuildId || _session.Workflow?.Stage is not (WorkflowStage.Built or WorkflowStage.Tested))
        {
            (TestText, TestTone) = ($"{inputs} was tested {PackageWorkflow.When(test.Finished)} with an earlier build.", "Muted");
            return;
        }

        (TestText, TestTone) = test.Failed > 0 ? ($"{inputs}: {PackageWorkflow.Plural(test.Failed, "check")} failed {PackageWorkflow.When(test.Finished)}.", "Error")
            : test.Warnings > 0 ? ($"{inputs}: passed with {PackageWorkflow.Plural(test.Warnings, "warning")} {PackageWorkflow.When(test.Finished)}.", "Warning")
            : ($"{inputs}: every check passed {PackageWorkflow.When(test.Finished)}.", "Success");
    }

    // ------------------------------------------------------------------ the other two kinds of upgrade

    public IAsyncRelayCommand UpdateInstallerCommand => _main.UpdateInstallerCommand;

    [RelayCommand]
    private void OpenPublish() => _main.GoToSection("publish");

    [RelayCommand]
    private void OpenTest() => _main.GoToSection("upgrade-test");

    [RelayCommand]
    private void OpenScript() => _main.GoToSection("script");
}

/// <summary>One answer to what happens with an older or a newer version.</summary>
public abstract record UpgradeChoice(string Title, string Description);

public sealed record OlderVersionChoice(OlderVersionAction Value, string Title, string Description) : UpgradeChoice(Title, Description);

public sealed record NewerVersionChoice(NewerVersionAction Value, string Title, string Description) : UpgradeChoice(Title, Description);

/// <summary>A row for an app that the package replaces.</summary>
public sealed partial class LegacyAppViewModel(LegacyApp app, UpgradePageViewModel page) : ObservableObject
{
    public LegacyApp App { get; } = app;

    public string Name
    {
        get => App.Name;
        set => Set(App.Name, value, v => App.Name = v, nameof(Name));
    }

    public string Publisher
    {
        get => App.Publisher;
        set => Set(App.Publisher, value, v => App.Publisher = v, nameof(Publisher));
    }

    public string ProductCode
    {
        get => App.ProductCode;
        set => Set(App.ProductCode, value, v => App.ProductCode = v, nameof(ProductCode));
    }

    public string FromVersion
    {
        get => App.FromVersion;
        set => Set(App.FromVersion, value, v => App.FromVersion = v, nameof(FromVersion));
    }

    public string BelowVersion
    {
        get => App.BelowVersion;
        set => Set(App.BelowVersion, value, v => App.BelowVersion = v, nameof(BelowVersion));
    }

    public string Arguments
    {
        get => App.Arguments;
        set => Set(App.Arguments, value, v => App.Arguments = v, nameof(Arguments));
    }

    public string RemoveLabel => App.Name.Trim() is { Length: > 0 } name ? $"Remove {name} from the list" : "Remove this app from the list";

    /// <summary>What has to change in this row before the package can be built.</summary>
    [ObservableProperty] public partial string Problems { get; set; } = string.Empty;

    public bool HasProblems => Problems.Length > 0;

    partial void OnProblemsChanged(string value) => OnPropertyChanged(nameof(HasProblems));

    [RelayCommand]
    private void Remove() => page.Remove(this);

    private void Set(string old, string? value, Action<string> store, string property)
    {
        var next = value ?? string.Empty;
        if (old == next)
        {
            return;
        }

        store(next);
        OnPropertyChanged(property);
        if (property == nameof(Name))
        {
            OnPropertyChanged(nameof(RemoveLabel));
        }
    }
}
