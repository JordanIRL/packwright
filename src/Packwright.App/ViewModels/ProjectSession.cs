using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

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
    }

    public PackageProject Project { get; }

    public string? FilePath => Project.FilePath;

    public string DisplayName => string.IsNullOrWhiteSpace(Project.App.DisplayTitle)
        ? (FilePath is null ? "New package" : Path.GetFileNameWithoutExtension(FilePath))
        : Project.App.DisplayTitle;

    [ObservableProperty] public partial bool IsDirty { get; set; }

    public ObservableCollection<ValidationIssue> Issues { get; } = [];

    /// <summary>Imported steps carried over as PowerShell that haven't been checked yet.</summary>
    public HashSet<Guid> StepsToReview { get; } = [];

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

        OnPropertyChanged(nameof(ErrorCount));
        OnPropertyChanged(nameof(WarningCount));
        OnPropertyChanged(nameof(DisplayName));
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void Save(string path)
    {
        ProjectSerializer.Save(Project, path);
        _savedSnapshot = ProjectSerializer.Serialize(Project);
        _lastSnapshot = string.Empty;
        OnPropertyChanged(nameof(FilePath));
        Refresh(force: true);
    }
}
