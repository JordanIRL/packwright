using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>
/// Shows each step of a group with its PowerShell, what it deletes or stops, and what it needs, before the group is
/// saved, imported or added to a package. The steps shown are copies, and showing them runs nothing.
/// </summary>
public sealed partial class StepGroupReviewViewModel : DialogViewModel
{
    private readonly StepGroup _group;
    private readonly IReadOnlyList<StepGroup> _others;
    private readonly bool _replaces;
    private readonly List<(HashSet<StepGroupStepViewModel> Rows, PackageFile File)> _files = [];
    private (StepGroupStepViewModel Row, MissingFile File, bool Folder)? _wanted;

    // Set when the steps are about to go into a package.
    private readonly ProjectSession? _session;
    private readonly DeploymentType _type;
    private readonly PhaseViewModel? _phase;

    private StepGroupReviewViewModel(string title, string intro, StepGroup group, IReadOnlyList<StepGroup> saved, bool replaces, ProjectSession? session = null, DeploymentType type = default, PhaseViewModel? phase = null)
    {
        Title = title;
        Intro = intro;
        _group = group;
        _others = saved.Where(g => g.Id != group.Id).ToList();
        _replaces = replaces;
        _session = session;
        _type = type;
        _phase = phase;
        Name = group.Name;
        Description = group.Description;
    }

    /// <summary>Choose which steps of a phase to keep. Steps that only suit this app start unticked.</summary>
    internal static StepGroupReviewViewModel ForSaving(PackageProject project, IReadOnlyList<Step> steps, IReadOnlyList<StepGroup> saved)
    {
        var review = new StepGroupReviewViewModel(
            "Save steps to reuse",
            "Choose the steps to keep, in this order. You can add them to any package from Add step.",
            new StepGroup { Steps = steps.Select(s => s.Clone()).ToList() },
            saved,
            replaces: true);
        review.SetRows(step =>
        {
            var reason = OnlySuitsThisApp(project, step);
            var files = StepGroupCheck.Files(new PackageProject(), step, steps).Select(p => p.File!.Path).ToList();
            var notes = new List<StepProblem>();
            if (reason is not null)
            {
                notes.Add(new(reason));
            }
            else if (files.Count > 0)
            {
                notes.Add(new($"Other packages will need {string.Join(", ", files)} too."));
            }

            notes.AddRange(SharedRule(step));

            return (reason is null, notes);
        });
        return review;
    }

    internal static StepGroupReviewViewModel ForImporting(StepGroup group, IReadOnlyList<StepGroup> saved)
    {
        var review = new StepGroupReviewViewModel(
            "Import step group",
            "Check what these steps do before you keep them. Nothing runs until a package with them is installed.",
            group,
            saved,
            replaces: false);
        review.SetRows(step => (true, StepCatalog.Find(step.Type) is null
            ? [new($"This version of Packwright doesn't know the step \"{step.Type}\", so it can't be added to a package.")]
            : []));
        return review;
    }

    internal static StepGroupReviewViewModel ForAdding(StepGroup group, ProjectSession session, DeploymentType type, PhaseViewModel phase)
    {
        var review = new StepGroupReviewViewModel(
            $"Add \"{group.Name}\"",
            $"These steps go into \"{phase.Title}\"{(phase.SelectedStep is { } after ? $", after \"{after.Summary}\"" : string.Empty)}. You can change them afterwards without affecting the saved group.",
            new StepGroup { Id = group.Id, Name = group.Name, Description = group.Description, Steps = group.CreateCopies() },
            [],
            replaces: false,
            session,
            type,
            phase);
        review.SetRows(step =>
        {
            var blocker = StepGroupCheck.Blocker(session.Project, type, step, session.ActiveToolkitVersion);
            return (blocker is null, blocker is null ? [.. SharedRule(step)] : [blocker]);
        });
        return review;
    }

    public override string Title { get; }

    public string Intro { get; }

    /// <summary>The name and description can be set, because the group is about to be saved.</summary>
    public bool CanEditDetails => _session is null;

    /// <summary>Shown when the group will be saved, since anything typed into the steps goes with it.</summary>
    public bool ShowsSharingNote => CanEditDetails;

    public IReadOnlyList<StepGroupStepViewModel> Steps { get; private set; } = [];

    [ObservableProperty] public partial string Name { get; set; }

    [ObservableProperty] public partial string Description { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string Notice { get; private set; } = string.Empty;

    public bool HasNotice => Notice.Length > 0;

    /// <summary>The steps that were kept, in order.</summary>
    public IReadOnlyList<Step> IncludedSteps => Steps.Where(s => s.IsIncluded).Select(s => s.Step).ToList();

    /// <summary>Files chosen for the steps that were kept.</summary>
    public IReadOnlyList<PackageFile> IncludedFiles => _files.Where(f => f.Rows.Any(r => r.IsIncluded)).Select(f => f.File).ToList();

    /// <summary>The group as it was set up in the dialog, to save.</summary>
    public StepGroup Result => new()
    {
        Id = Replaced?.Id ?? _group.Id,
        Name = SavedNames.Clean(Name),
        Description = Description.Trim(),
        Steps = IncludedSteps,
    };

    private StepGroup? Replaced => _replaces ? _others.FirstOrDefault(g => SavedNames.Same(g.Name, Name)) : null;

    partial void OnNameChanged(string value) => Update();

    private void SetRows(Func<Step, (bool Included, IReadOnlyList<StepProblem> Notes)> start)
    {
        Steps = _group.Steps.Select(step =>
        {
            var (included, notes) = start(step);
            return new StepGroupStepViewModel(this, step, included, notes);
        }).ToList();
        Update();
    }

    internal void Update()
    {
        if (Steps.Count == 0)
        {
            return;
        }

        var kept = Steps.Where(s => s.IsIncluded).ToList();
        if (_session is { } session && _phase is { } phase)
        {
            var problems = StepGroupCheck.Problems(session.Project, _type, phase.Phase, phase.InsertIndex, kept.Select(s => s.Step).ToList(), IncludedFiles,
                copy => session.Validate(copy, checkGeneratedScript: false));
            foreach (var row in Steps)
            {
                row.SetProblems(kept.IndexOf(row) is var i and >= 0 ? problems[i] : []);
            }

            var blocked = Steps.Count(s => !s.CanInclude);
            Notice = blocked == 0 ? string.Empty : $"{PackageWorkflow.Plural(blocked, "step")} can't be used in this package and will be left out.";
            ConfirmLabel = kept.Count == 0 ? "Add steps" : $"Add {PackageWorkflow.Plural(kept.Count, "step")}";
            CanConfirm = kept.Count > 0;
            return;
        }

        var replaced = Replaced;
        var problem = SavedNames.Problem(Name, replaced is null ? _others.Select(g => g.Name) : [], "step group")
            ?? (kept.Count == 0 ? "Choose at least one step."
                : kept.Count > StepGroup.MaxSteps ? $"Choose {StepGroup.MaxSteps} steps or fewer. {kept.Count} are ticked."
                : null);
        CanConfirm = problem is null;
        ConfirmLabel = !_replaces ? "Add to saved groups" : replaced is null ? "Save steps" : "Replace group";
        Notice = problem is not null
            ? (Name.Trim().Length == 0 ? string.Empty : problem)
            : replaced is null ? string.Empty : $"This replaces your saved group \"{replaced.Name}\". Packages that use its steps stay as they are.";
    }

    // ------------------------------------------------------------------ files the steps need

    internal void WantFile(StepGroupStepViewModel row, MissingFile file, bool folder)
    {
        _wanted = (row, file, folder);
        RequestClose();
    }

    /// <summary>The file someone asked to add, once. Null when the dialog was cancelled instead.</summary>
    internal (StepGroupStepViewModel Row, MissingFile File, bool Folder)? TakeWantedFile()
    {
        var wanted = _wanted;
        _wanted = null;
        return wanted;
    }

    /// <summary>
    /// Adds a file to go into the package with the steps, or points the step at it when it has another name. Returns
    /// what's wrong when it can't be used. The package itself doesn't change until the steps are added.
    /// </summary>
    internal string? UseFile(StepGroupStepViewModel row, MissingFile wanted, string path)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        var sameName = string.Equals(name, wanted.Name, StringComparison.OrdinalIgnoreCase);
        var field = wanted.Field is null ? null : StepCatalog.Find(row.Step.Type)?.Fields.FirstOrDefault(f => f.Name == wanted.Field);
        if (!sameName && field is null)
        {
            return $"This step looks for {wanted.Name}. Choose one with that name, or change the step after you add it.";
        }

        if (!sameName && field!.FileExtensions.Count > 0 && !field.FileExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
        {
            return $"Choose a {string.Join(" or ", field.FileExtensions)} file.";
        }

        var file = new PackageFile { SourcePath = path, Folder = wanted.Folder, SubFolder = sameName ? Path.GetDirectoryName(wanted.Path) ?? string.Empty : string.Empty, IsDirectory = Directory.Exists(path) };
        var project = _session!.Project;
        bool SameTarget(PackageFile f) => f.Folder == file.Folder && string.Equals(f.RelativeTarget, file.RelativeTarget, StringComparison.OrdinalIgnoreCase);
        bool SameSource(PackageFile f) => string.Equals(project.ResolvePath(f.SourcePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);

        // A file chosen for steps that were unticked since then doesn't stand in the way.
        _files.RemoveAll(f => SameTarget(f.File) && !SameSource(f.File) && f.Rows.All(r => !r.IsIncluded));
        if (project.Files.Concat(_files.Select(f => f.File)).FirstOrDefault(SameTarget) is { } existing && !SameSource(existing))
        {
            return $"This package already has another file called {file.RelativeTarget}.";
        }

        if (_files.FirstOrDefault(f => SameTarget(f.File)) is { Rows: { } sharing })
        {
            sharing.Add(row);
        }
        else if (!project.Files.Any(SameTarget))
        {
            _files.Add(([row], file));
        }

        if (!sameName)
        {
            row.Step.Set(field!.Name, name);
            row.OnStepChanged();
        }

        Update();
        return null;
    }

    /// <summary>Rules are found by name on a device, whichever package made them.</summary>
    private static IEnumerable<StepProblem> SharedRule(Step step)
    {
        if (step.Type == "firewall-set")
        {
            yield return new("Packages that use the same rule name change each other's rule. Give it a name of its own in each package.");
        }
    }

    /// <summary>Why a step wouldn't suit another package, or null. These steps start unticked.</summary>
    private static string? OnlySuitsThisApp(PackageProject project, Step step)
    {
        var installers = project.Files.Where(f => f.Analysis is not null).ToList();
        var values = step.Values.Values.Select(v => v.Trim()).ToList();
        if (installers.Any(f => values.Any(v => InstallerSwitches.IsSameFile(v, f))))
        {
            return "Runs this package's own installer.";
        }

        if (installers.Any(f => new[] { f.Analysis!.ProductCode, f.Analysis.PackageIdentityName, f.Analysis.Entry is { WindowsInstaller: true } entry ? entry.Key : string.Empty }.Any(id => !string.IsNullOrWhiteSpace(id) && values.Contains(id, StringComparer.OrdinalIgnoreCase))))
        {
            return "Names this app's product code or package.";
        }

        return step.Type == "remove-leftovers" ? "Lists what this app leaves behind."
            : step.Type == "uninstall-app" && project.App.Name.Trim() is { Length: > 0 } app && step.Get("Name").Contains(app, StringComparison.OrdinalIgnoreCase) ? "Uninstalls this app."
            : null;
    }
}

/// <summary>One step in the group dialog.</summary>
public sealed partial class StepGroupStepViewModel : ObservableObject
{
    private readonly StepGroupReviewViewModel _owner;
    private readonly IReadOnlyList<StepProblem> _notes;

    internal StepGroupStepViewModel(StepGroupReviewViewModel owner, Step step, bool isIncluded, IReadOnlyList<StepProblem> notes)
    {
        _owner = owner;
        _notes = notes;
        Step = step;
        CanInclude = notes.All(n => !n.Blocks);
        SetProblems([]);
        IsIncluded = isIncluded && CanInclude;
    }

    internal Step Step { get; }

    private StepDefinition? Definition => StepCatalog.Find(Step.Type);

    public string Icon => StepIcons.For(Definition);

    public string Summary => Definition?.GetSummary(Step) ?? Step.Type;

    /// <summary>The kind of step, when it runs, and how it deals with failures.</summary>
    public string Details => string.Join(" · ", new[]
    {
        Definition?.Title ?? "Unknown step",
        Step.Condition.Describe(),
        Step.RetryCount > 0 ? $"Retries {PackageWorkflow.Plural(Step.RetryCount, "time")}" : string.Empty,
        Step.ContinueOnError ? "Carries on if it fails" : string.Empty,
        Step.Note.ReplaceLineEndings(" ").Trim(),
    }.Where(t => t.Length > 0));

    public bool IsOff => !Step.Enabled;

    /// <summary>What the step deletes, stops or blocks.</summary>
    public string Effect => StepEffects.Destructive(Step) ?? string.Empty;

    public bool HasEffect => Effect.Length > 0;

    public bool RunsPowerShell => StepEffects.RunsPowerShell(Step);

    public bool HasBadges => HasEffect || RunsPowerShell || IsOff;

    /// <summary>Written only when someone asks to see it.</summary>
    public string Script => ShowsScript ? StepEffects.Script(Step) : string.Empty;

    /// <summary>False when the step can't work in this package.</summary>
    public bool CanInclude { get; }

    [ObservableProperty] public partial bool IsIncluded { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProblems))]
    public partial IReadOnlyList<StepProblemView> Problems { get; private set; } = [];

    public bool HasProblems => Problems.Count > 0;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ScriptLabel), nameof(Script))]
    public partial bool ShowsScript { get; set; }

    public string ScriptLabel => ShowsScript ? "Hide PowerShell" : "Show PowerShell";

    [RelayCommand]
    private void ToggleScript() => ShowsScript = !ShowsScript;

    partial void OnIsIncludedChanged(bool value) => _owner.Update();

    internal void SetProblems(IReadOnlyList<StepProblem> problems) =>
        Problems = _notes.Concat(problems).Select(p => new StepProblemView(p, p.File is null ? null : folder => _owner.WantFile(this, p.File, folder))).ToList();

    internal void OnStepChanged()
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(Script));
    }
}

/// <summary>Something to know about a step, with a button when a file can be added.</summary>
public sealed partial class StepProblemView(StepProblem problem, Action<bool>? addFile)
{
    public string Message => problem.Message;

    public string Tone => problem.Blocks ? "Error" : "Warning";

    public string Icon => problem.Blocks ? "circle-x" : "triangle-alert";

    public bool CanAddFile => addFile is not null && problem.File!.Name.IndexOfAny(['*', '?']) < 0 && problem.File.Name.Length > 0;

    public bool CanAddFolder => CanAddFile && problem.File!.CouldBeFolder;

    public string AddFileLabel => $"Choose the file {problem.File?.Name}";

    public string AddFolderLabel => $"Choose the folder {problem.File?.Name}";

    [RelayCommand]
    private void AddFile() => addFile?.Invoke(false);

    [RelayCommand]
    private void AddFolder() => addFile?.Invoke(true);
}
