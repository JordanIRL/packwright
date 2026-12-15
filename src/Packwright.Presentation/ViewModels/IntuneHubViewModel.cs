using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>Sub-tabs inside the Intune &amp; detection hub.</summary>
public enum IntuneHubTab
{
    Detection,
    CompanyPortal,
    Remediation,
}

/// <summary>Brings detection rules, Company Portal settings and removal remediation into one hub.</summary>
public sealed partial class IntuneHubViewModel : PageViewModel
{
    private readonly ProjectSession _session;

    public IntuneHubViewModel(MainWindowViewModel main, ProjectSession session, AppIconViewModel appIcon)
    {
        _session = session;
        Detection = new DetectionPageViewModel(main, session);
        Intune = new IntunePageViewModel(main, session, appIcon);
        _session.PropertyChanged += OnSessionPropertyChanged;
    }

    public override string Title => "Intune & detection";

    public override string Subtitle => "How Intune detects the app, shows it in Company Portal and removes unwanted copies.";

    public override string Icon => "cloud-upload";

    public DetectionPageViewModel Detection { get; }

    public IntunePageViewModel Intune { get; }

    [ObservableProperty] public partial IntuneHubTab SelectedTab { get; set; } = IntuneHubTab.Detection;

    public bool IsDetectionTab => SelectedTab == IntuneHubTab.Detection;

    public bool IsCompanyPortalTab => SelectedTab == IntuneHubTab.CompanyPortal;

    public bool IsRemediationTab => SelectedTab == IntuneHubTab.Remediation;

    public bool DetectionHasErrors => HasIssue(IssueArea.Detection, IssueSeverity.Error);

    public bool DetectionHasWarningsOnly => !DetectionHasErrors && HasIssue(IssueArea.Detection, IssueSeverity.Warning);

    public bool IntuneHasErrors => HasIssue(IssueArea.Intune, IssueSeverity.Error);

    public bool IntuneHasWarningsOnly => !IntuneHasErrors && HasIssue(IssueArea.Intune, IssueSeverity.Warning);

    partial void OnSelectedTabChanged(IntuneHubTab oldValue, IntuneHubTab newValue)
    {
        if (oldValue == IntuneHubTab.Detection)
        {
            Detection.OnHidden();
        }
        else if (newValue == IntuneHubTab.Detection)
        {
            Intune.OnHidden();
        }

        OnPropertyChanged(nameof(IsDetectionTab));
        OnPropertyChanged(nameof(IsCompanyPortalTab));
        OnPropertyChanged(nameof(IsRemediationTab));

        if (newValue == IntuneHubTab.Detection)
        {
            Detection.OnShown();
        }
        else
        {
            Intune.OnShown();
        }
    }

    public void SelectDetection(DetectionRule? rule = null)
    {
        SelectedTab = IntuneHubTab.Detection;
        if (rule is not null)
        {
            Detection.SelectedRule = Detection.Rules.FirstOrDefault(r => r.Rule == rule);
        }
    }

    public void SelectCompanyPortal() => SelectedTab = IntuneHubTab.CompanyPortal;

    public void SelectRemediation() => SelectedTab = IntuneHubTab.Remediation;

    public override void OnShown()
    {
        if (SelectedTab == IntuneHubTab.Detection)
        {
            Detection.OnShown();
        }
        else
        {
            Intune.OnShown();
        }

        RefreshTabMeta();
    }

    public override void OnHidden()
    {
        Detection.OnHidden();
        Intune.OnHidden();
    }

    public override void OnAdvancedChanged()
    {
        Detection.OnAdvancedChanged();
        Intune.OnAdvancedChanged();
    }

    public override void OnProjectChanged()
    {
        Detection.OnProjectChanged();
        Intune.OnProjectChanged();
        RefreshTabMeta();
    }

    public override void Dispose()
    {
        _session.PropertyChanged -= OnSessionPropertyChanged;
        Detection.Dispose();
        Intune.Dispose();
    }

    private bool HasIssue(IssueArea area, IssueSeverity severity) =>
        _session.Issues.Any(i => i.Area == area && i.Severity == severity);

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProjectSession.Workflow))
        {
            RefreshTabMeta();
        }
    }

    private void RefreshTabMeta()
    {
        OnPropertyChanged(nameof(DetectionHasErrors));
        OnPropertyChanged(nameof(DetectionHasWarningsOnly));
        OnPropertyChanged(nameof(IntuneHasErrors));
        OnPropertyChanged(nameof(IntuneHasWarningsOnly));
    }
}
