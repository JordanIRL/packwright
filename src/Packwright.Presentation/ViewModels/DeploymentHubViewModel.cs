using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>Sub-tabs inside the Deployment hub.</summary>
public enum DeploymentHubTab
{
    Install,
    Uninstall,
    Repair,
    Upgrade,
    Script,
}

/// <summary>Brings Install, Uninstall, Repair deployment flows and the generated Script into one hub.</summary>
public sealed partial class DeploymentHubViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;

    public DeploymentHubViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
        Install = CreateFlow(DeploymentType.Install);
        Uninstall = CreateFlow(DeploymentType.Uninstall);
        Repair = CreateFlow(DeploymentType.Repair);
        Upgrade = new UpgradePageViewModel(main, session);
        Script = new ScriptPageViewModel(main, session);
        _session.PropertyChanged += OnSessionPropertyChanged;
    }

    public override string Title => "Deployment";

    public override string Subtitle => "Steps for install, uninstall and repair, upgrade rules and the generated PowerShell script.";

    public override string Icon => "play";

    [ObservableProperty] public partial FlowPageViewModel Install { get; private set; }

    [ObservableProperty] public partial FlowPageViewModel Uninstall { get; private set; }

    [ObservableProperty] public partial FlowPageViewModel Repair { get; private set; }

    public UpgradePageViewModel Upgrade { get; }

    public ScriptPageViewModel Script { get; }

    [ObservableProperty] public partial DeploymentHubTab SelectedTab { get; set; } = DeploymentHubTab.Install;

    public bool IsInstallTab => SelectedTab == DeploymentHubTab.Install;

    public bool IsUninstallTab => SelectedTab == DeploymentHubTab.Uninstall;

    public bool IsRepairTab => SelectedTab == DeploymentHubTab.Repair;

    public bool IsUpgradeTab => SelectedTab == DeploymentHubTab.Upgrade;

    public bool IsScriptTab => SelectedTab == DeploymentHubTab.Script;

    public string InstallTabLabel => $"Install ({CountSteps(DeploymentType.Install)})";

    public string UninstallTabLabel => $"Uninstall ({CountSteps(DeploymentType.Uninstall)})";

    public string RepairTabLabel => $"Repair ({CountSteps(DeploymentType.Repair)})";

    public bool InstallHasErrors => HasIssue(IssueArea.Install, IssueSeverity.Error);

    public bool InstallHasWarningsOnly => !InstallHasErrors && HasIssue(IssueArea.Install, IssueSeverity.Warning);

    public bool UninstallHasErrors => HasIssue(IssueArea.Uninstall, IssueSeverity.Error);

    public bool UninstallHasWarningsOnly => !UninstallHasErrors && HasIssue(IssueArea.Uninstall, IssueSeverity.Warning);

    public bool RepairHasErrors => HasIssue(IssueArea.Repair, IssueSeverity.Error);

    public bool RepairHasWarningsOnly => !RepairHasErrors && HasIssue(IssueArea.Repair, IssueSeverity.Warning);

    public bool UpgradeHasErrors => HasIssue(IssueArea.Upgrade, IssueSeverity.Error);

    public bool UpgradeHasWarningsOnly => !UpgradeHasErrors && HasIssue(IssueArea.Upgrade, IssueSeverity.Warning);

    public bool ScriptHasErrors => HasIssue(IssueArea.Script, IssueSeverity.Error);

    partial void OnSelectedTabChanged(DeploymentHubTab oldValue, DeploymentHubTab newValue)
    {
        ActivePage(oldValue).OnHidden();
        OnPropertyChanged(nameof(IsInstallTab));
        OnPropertyChanged(nameof(IsUninstallTab));
        OnPropertyChanged(nameof(IsRepairTab));
        OnPropertyChanged(nameof(IsUpgradeTab));
        OnPropertyChanged(nameof(IsScriptTab));
        ActivePage(newValue).OnShown();
    }

    public FlowPageViewModel FlowFor(DeploymentType type) => type switch
    {
        DeploymentType.Install => Install,
        DeploymentType.Uninstall => Uninstall,
        _ => Repair,
    };

    public void SelectFlow(DeploymentType type, Step? step = null)
    {
        SelectedTab = type switch
        {
            DeploymentType.Install => DeploymentHubTab.Install,
            DeploymentType.Uninstall => DeploymentHubTab.Uninstall,
            _ => DeploymentHubTab.Repair,
        };
        if (step is not null)
        {
            FlowFor(type).Select(step);
        }
    }

    public void SelectUpgrade() => SelectedTab = DeploymentHubTab.Upgrade;

    public void SelectScript() => SelectedTab = DeploymentHubTab.Script;

    public void ReloadFlow(DeploymentType type)
    {
        var old = FlowFor(type);
        var isActive = (type == DeploymentType.Install && SelectedTab == DeploymentHubTab.Install)
            || (type == DeploymentType.Uninstall && SelectedTab == DeploymentHubTab.Uninstall)
            || (type == DeploymentType.Repair && SelectedTab == DeploymentHubTab.Repair);

        if (isActive)
        {
            old.OnHidden();
        }

        old.PropertyChanged -= OnFlowPropertyChanged;
        old.Dispose();

        var replacement = CreateFlow(type);
        switch (type)
        {
            case DeploymentType.Install:
                Install = replacement;
                break;
            case DeploymentType.Uninstall:
                Uninstall = replacement;
                break;
            default:
                Repair = replacement;
                break;
        }

        if (isActive)
        {
            replacement.OnShown();
        }

        RefreshTabMeta();
    }

    public override void OnShown()
    {
        ActivePage(SelectedTab).OnShown();
        RefreshTabMeta();
    }

    public override void OnHidden()
    {
        Install.OnHidden();
        Uninstall.OnHidden();
        Repair.OnHidden();
        Upgrade.OnHidden();
        Script.OnHidden();
    }

    public override void OnProjectChanged()
    {
        Install.OnProjectChanged();
        Uninstall.OnProjectChanged();
        Repair.OnProjectChanged();
        if (SelectedTab == DeploymentHubTab.Upgrade)
        {
            Upgrade.OnProjectChanged();
        }
        else if (SelectedTab == DeploymentHubTab.Script)
        {
            Script.OnProjectChanged();
        }

        RefreshTabMeta();
    }

    public override void Dispose()
    {
        _session.PropertyChanged -= OnSessionPropertyChanged;
        Install.PropertyChanged -= OnFlowPropertyChanged;
        Uninstall.PropertyChanged -= OnFlowPropertyChanged;
        Repair.PropertyChanged -= OnFlowPropertyChanged;
        Install.Dispose();
        Uninstall.Dispose();
        Repair.Dispose();
        Upgrade.Dispose();
        Script.Dispose();
    }

    private FlowPageViewModel CreateFlow(DeploymentType type)
    {
        var flow = new FlowPageViewModel(_main, _session, type);
        flow.PropertyChanged += OnFlowPropertyChanged;
        return flow;
    }

    private PageViewModel ActivePage(DeploymentHubTab tab) => tab switch
    {
        DeploymentHubTab.Install => Install,
        DeploymentHubTab.Uninstall => Uninstall,
        DeploymentHubTab.Repair => Repair,
        DeploymentHubTab.Upgrade => Upgrade,
        _ => Script,
    };

    /// <summary>Counts in the project, as a tab only lists the steps that other pages added once it's opened.</summary>
    private int CountSteps(DeploymentType type) => _session.Project.AllSteps().Count(s => s.Type == type);

    private bool HasIssue(IssueArea area, IssueSeverity severity) =>
        _session.Issues.Any(i => i.Area == area && i.Severity == severity);

    private void OnFlowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FlowPageViewModel.StepCount))
        {
            RefreshTabMeta();
        }
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProjectSession.Workflow))
        {
            RefreshTabMeta();
        }
    }

    private void RefreshTabMeta()
    {
        OnPropertyChanged(nameof(InstallTabLabel));
        OnPropertyChanged(nameof(UninstallTabLabel));
        OnPropertyChanged(nameof(RepairTabLabel));
        OnPropertyChanged(nameof(InstallHasErrors));
        OnPropertyChanged(nameof(InstallHasWarningsOnly));
        OnPropertyChanged(nameof(UninstallHasErrors));
        OnPropertyChanged(nameof(UninstallHasWarningsOnly));
        OnPropertyChanged(nameof(RepairHasErrors));
        OnPropertyChanged(nameof(RepairHasWarningsOnly));
        OnPropertyChanged(nameof(UpgradeHasErrors));
        OnPropertyChanged(nameof(UpgradeHasWarningsOnly));
        OnPropertyChanged(nameof(ScriptHasErrors));
    }
}
