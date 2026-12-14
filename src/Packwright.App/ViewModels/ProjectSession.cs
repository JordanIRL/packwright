using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>The open project, its file, unsaved changes and current problems.</summary>
public sealed partial class ProjectSession : ObservableObject
{
    private string _savedSnapshot;
    private string _lastSnapshot;

    public ProjectSession(PackageProject project, string? path)
    {
        Project = project;
        Project.FilePath = path;
        _savedSnapshot = path is null ? string.Empty : ProjectSerializer.Serialize(project);
        _lastSnapshot = string.Empty;

        // Values filled in from the app's details follow them when they change.
        var before = new Dictionary<string, string>();
        project.App.PropertyChanging += (_, e) =>
        {
            if (LinkedValue(e.PropertyName) is { } value)
            {
                before[e.PropertyName!] = value;
            }
        };
        project.App.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is { } name && before.Remove(name, out var old))
            {
                ProjectLinks.Follow(project, name, old, LinkedValue(name));
            }
        };
    }

    private string? LinkedValue(string? property) => property switch
    {
        nameof(AppInfo.Version) => Project.App.Version,
        nameof(AppInfo.Name) => Project.App.Name,
        nameof(AppInfo.Vendor) => Project.App.Vendor,
        nameof(AppInfo.Architecture) => Project.App.Architecture,
        _ => null,
    };

    public PackageProject Project { get; }

    public string? FilePath => Project.FilePath;

    public string DisplayName => string.IsNullOrWhiteSpace(Project.App.DisplayTitle)
        ? (FilePath is null ? "New package" : Path.GetFileNameWithoutExtension(FilePath))
        : Project.App.DisplayTitle;

    [ObservableProperty] public partial bool IsDirty { get; set; }

    public ObservableCollection<ValidationIssue> Issues { get; } = [];

    /// <summary>Imported steps carried over as PowerShell that haven't been checked yet.</summary>
    public HashSet<Guid> StepsToReview { get; } = [];

    /// <summary>Where the package is in the workflow, and what to do next.</summary>
    [ObservableProperty] public partial WorkflowState? Workflow { get; set; }

    public int ErrorCount => Issues.Count(i => i.Severity == IssueSeverity.Error);

    public int WarningCount => Issues.Count(i => i.Severity == IssueSeverity.Warning);

    public event EventHandler? Changed;

    /// <summary>Compares the project with the last check and refreshes problems when it changed. Returns true when it changed.</summary>
    public bool Refresh(bool force = false)
    {
        var snapshot = ProjectSerializer.Serialize(Project);
        if (!force && snapshot == _lastSnapshot)
        {
            return false;
        }

        _lastSnapshot = snapshot;
        IsDirty = snapshot != _savedSnapshot;
        var issues = ProjectValidator.Validate(Project);
        Issues.Clear();
        foreach (var issue in issues.OrderByDescending(i => i.Severity))
        {
            Issues.Add(issue);
        }

        Workflow = PackageWorkflow.Evaluate(Project, issues);
        OnPropertyChanged(nameof(ErrorCount));
        OnPropertyChanged(nameof(WarningCount));
        OnPropertyChanged(nameof(DisplayName));
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>True when the project file holds every change, so status updates can be saved without asking.</summary>
    public bool IsSavedAndClean => FilePath is not null && ProjectSerializer.Serialize(Project) == _savedSnapshot;

    public void Save(string path)
    {
        ProjectSerializer.Save(Project, path);
        _savedSnapshot = ProjectSerializer.Serialize(Project);
        _lastSnapshot = string.Empty;
        OnPropertyChanged(nameof(FilePath));
        Refresh(force: true);
    }
}
