using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

public static class StepIcons
{
    private static readonly Dictionary<string, string> Map = new()
    {
        ["block"] = "ban",
        ["chat"] = "message-square",
        ["document"] = "file-text",
        ["folder-add"] = "folder-plus",
        ["folder-remove"] = "folder-minus",
        ["gear"] = "cog",
        ["note"] = "scroll-text",
        ["people"] = "users",
        ["person"] = "user",
        ["progress"] = "loader-circle",
        ["question"] = "message-square-text",
        ["refresh"] = "refresh-cw",
        ["registry"] = "list-tree",
        ["restart"] = "rotate-ccw",
        ["stop"] = "power",
        ["variable"] = "braces",
    };

    public static string For(StepDefinition? definition) =>
        definition is null ? "code" : Map.TryGetValue(definition.Icon, out var icon) ? icon : definition.Icon;
}

/// <summary>One input on the step form.</summary>
public sealed partial class FieldViewModel : ObservableObject
{
    private readonly StepViewModel _owner;
    private readonly ObservableCollection<ChoiceItem> _choices;
    private ChoiceItem? _customChoice;

    public FieldViewModel(StepViewModel owner, FieldDefinition definition)
    {
        _owner = owner;
        Definition = definition;
        _choices = new ObservableCollection<ChoiceItem>(definition.Choices.Select(c => new ChoiceItem(c, c.Length == 0 ? "Toolkit default" : c)));
        EnsureChoice(owner.Step.Get(definition.Name));
        Editor = TakesSnippets && owner.Page is { } page ? new ScriptEditorViewModel(page, this) : null;
    }

    public FieldDefinition Definition { get; }

    internal Step Step => _owner.Step;

    public string Label => Definition.Label;

    public string Help => Definition.Help;

    public bool HasHelp => !string.IsNullOrWhiteSpace(Definition.Help);

    public string Placeholder => Definition.Kind switch
    {
        FieldKind.Seconds when string.IsNullOrEmpty(Definition.Placeholder) || Definition.Placeholder == "seconds" => "Seconds",
        FieldKind.List or FieldKind.IntList or FieldKind.CsvStrings when string.IsNullOrEmpty(Definition.Placeholder) => "One per line",
        _ => Definition.Placeholder,
    };

    public string RequiredMark => Definition.Required ? " *" : string.Empty;

    public bool IsAdvanced => Definition.Advanced;

    /// <summary>The toolkit parameter this field sets, shown to help people who know the toolkit.</summary>
    public string ParameterHint => Definition.Parameter is null ? string.Empty : "-" + Definition.Parameter;

    public bool HasParameterHint => ParameterHint.Length > 0;

    /// <summary>True for the field that holds a whole script, where snippets can go.</summary>
    public bool TakesSnippets => _owner.IsCustom && Definition.Kind == FieldKind.Code;

    /// <summary>Suggestions and mistakes for the field that holds a whole script.</summary>
    public ScriptEditorViewModel? Editor { get; }

    public string TemplateKey => Editor is not null ? "Script" : Definition.Kind switch
    {
        FieldKind.Switch => "Switch",
        FieldKind.Choice => "Choice",
        FieldKind.MultiLine or FieldKind.List or FieldKind.IntList or FieldKind.CsvStrings => "MultiLine",
        FieldKind.Code => "Code",
        FieldKind.PackageFile => "PackageFile",
        FieldKind.Integer or FieldKind.Number or FieldKind.Seconds => "Number",
        FieldKind.Path or FieldKind.RegistryPath or FieldKind.Guid => "Path",
        _ => "Text",
    };

    public string Unit => Definition.Kind switch
    {
        FieldKind.Seconds => "seconds",
        _ => string.Empty,
    };

    public string Value
    {
        get => _owner.Step.Get(Definition.Name);
        set
        {
            if (_owner.Step.Get(Definition.Name) == (value ?? string.Empty))
            {
                return;
            }

            _owner.Step.Set(Definition.Name, value);
            OnPropertyChanged();
            _owner.OnValuesChanged(this);
            Editor?.OnScriptChanged();
            if (_owner.IsCustom)
            {
                _owner.Page?.RefreshEditors(except: Editor);
            }
        }
    }

    public bool IsOn
    {
        get => _owner.Step.GetBool(Definition.Name);
        set
        {
            if (value == IsOn)
            {
                return;
            }

            Value = value ? "true" : Definition.RemembersOff ? "false" : string.Empty;
        }
    }

    public IReadOnlyList<ChoiceItem> Choices => _choices;

    public ChoiceItem? SelectedChoice
    {
        get
        {
            var current = Value;
            return Choices.FirstOrDefault(c => c.Value.Equals(current, StringComparison.OrdinalIgnoreCase))
                ?? (current.Length > 0 ? CachedCustomChoice(current) : Choices.FirstOrDefault());
        }
        set
        {
            if (value is null || string.Equals(Value, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Value = value.Value;
        }
    }

    private ChoiceItem CachedCustomChoice(string value)
    {
        if (_customChoice is null || !string.Equals(_customChoice.Value, value, StringComparison.Ordinal))
        {
            _customChoice = new ChoiceItem(value, value);
        }

        return _customChoice;
    }

    /// <summary>Files in the package that suit this field.</summary>
    public IEnumerable<string> FileSuggestions => _owner.Session.Project.Files
        .Where(f => !f.IsDirectory && f.Folder == PackageFolder.Files)
        .Where(f => Definition.FileExtensions.Count == 0 || Definition.FileExtensions.Any(e => f.FileName.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
        .Select(f => f.RelativeTarget.Replace('\\', '/'))
        .ToList();

    [ObservableProperty] public partial bool IsVisible { get; set; } = true;

    private void EnsureChoice(string value)
    {
        if (Definition.Kind != FieldKind.Choice)
        {
            return;
        }

        if (value.Length == 0 || _choices.Any(c => !ReferenceEquals(c, _customChoice) && c.Value.Equals(value, StringComparison.OrdinalIgnoreCase)))
        {
            if (_customChoice is not null)
            {
                _choices.Remove(_customChoice);
                _customChoice = null;
            }

            return;
        }

        if (_customChoice is not null && string.Equals(_customChoice.Value, value, StringComparison.Ordinal))
        {
            return;
        }

        if (_customChoice is not null)
        {
            _choices.Remove(_customChoice);
        }

        _customChoice = new ChoiceItem(value, value);
        _choices.Add(_customChoice);
    }

    internal void Refresh(bool showAdvanced, bool notifyValue = true)
    {
        EnsureChoice(Value);
        var hasValue = _owner.Step.Has(Definition.Name);
        var toolkitSupports = _owner.Session.SupportsVersion(Definition.MinToolkitVersion);
        IsVisible = Definition.IsVisible(_owner.Step.Get)
            && (toolkitSupports || hasValue)
            && (showAdvanced || !Definition.Advanced || hasValue || Definition.Required);
        if (notifyValue)
        {
            OnPropertyChanged(nameof(Value));
        }

        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(SelectedChoice));
        if (notifyValue)
        {
            Editor?.OnScriptChanged();
        }
    }
}

public sealed record ChoiceItem(string Value, string Display)
{
    public override string ToString() => Display;
}

public sealed record ConditionOption(ConditionKind Kind, string Display, string ValueLabel, string Value2Label, string ValuePlaceholder, string Value2Placeholder)
{
    public bool HasValue => ValueLabel.Length > 0;

    public bool HasValue2 => Value2Label.Length > 0;

    public override string ToString() => Display;

    public static readonly IReadOnlyList<ConditionOption> All =
    [
        new(ConditionKind.Always, "Always run", "", "", "", ""),
        new(ConditionKind.ApplicationInstalled, "An application is installed", "Application name", "Match (optional)", "Contoso Agent", "Contains, Exact, Wildcard or Regex"),
        new(ConditionKind.FileExists, "A file exists", "File", "", "$envProgramFiles\\Contoso\\agent.exe", ""),
        new(ConditionKind.FolderExists, "A folder exists", "Folder", "", "$envProgramData\\Contoso", ""),
        new(ConditionKind.RegistryKeyExists, "A registry key exists", "Key", "", "HKLM\\SOFTWARE\\Contoso", ""),
        new(ConditionKind.RegistryValueExists, "A registry value exists", "Key", "Value name", "HKLM\\SOFTWARE\\Contoso", "Version"),
        new(ConditionKind.ProcessRunning, "A process is running", "Process name", "", "contosoagent", ""),
        new(ConditionKind.ServiceExists, "A Windows service exists", "Service name", "", "Spooler", ""),
        new(ConditionKind.OperatingSystem64Bit, "Windows is 64-bit", "", "", "", ""),
        new(ConditionKind.UserLoggedOn, "Someone is signed in", "", "", "", ""),
        new(ConditionKind.PendingRestart, "A restart is pending", "", "", "", ""),
        new(ConditionKind.OnAcPower, "Device is plugged in (AC power)", "", "", "", ""),
        new(ConditionKind.NetworkConnected, "Device has a network connection", "", "", "", ""),
        new(ConditionKind.UserIsBusy, "User is busy (presenting or in Focus mode)", "", "", "", ""),
        new(ConditionKind.AutopilotEspActive, "Autopilot Enrollment Status Page is active", "", "", "", ""),
        new(ConditionKind.OobeCompleted, "Windows setup (OOBE) has completed", "", "", "", ""),
        new(ConditionKind.PowerPointRunning, "PowerPoint slideshow is running", "", "", "", ""),
        new(ConditionKind.MicrophoneInUse, "Microphone is currently in use", "", "", "", ""),
        new(ConditionKind.UserInFocusMode, "User is in Focus / Do Not Disturb mode", "", "", "", ""),
        new(ConditionKind.CallerIsAdmin, "Script is running as administrator", "", "", "", ""),
        new(ConditionKind.Expression, "A PowerShell condition is true", "Condition", "", "$envOSVersionMajor -ge 10", ""),
    ];
}

/// <summary>A step in a deployment phase, with its form.</summary>
public sealed partial class StepViewModel : ObservableObject
{
    private bool _refreshing;
    private StepCondition _watchedCondition;

    public StepViewModel(ProjectSession session, Step step, Phase phase, FlowPageViewModel? page = null)
    {
        Session = session;
        Page = page;
        Step = step;
        Phase = phase;
        Definition = StepCatalog.Find(step.Type);
        NeedsReview = session.StepsToReview.Contains(step.Id);
        Fields = new ObservableCollection<FieldViewModel>((Definition?.Fields ?? []).Select(f => new FieldViewModel(this, f)));
        ShowAdvanced = false;
        RefreshFields();
        IsConditionExpanded = HasCondition;
        IsFailureExpanded = HasFailureCustomization;
        _watchedCondition = step.Condition;
        _watchedCondition.PropertyChanged += OnConditionPropertyChanged;
        step.PropertyChanged += OnStepPropertyChanged;
    }

    internal void Detach()
    {
        Step.PropertyChanged -= OnStepPropertyChanged;
        _watchedCondition.PropertyChanged -= OnConditionPropertyChanged;
        Editor?.Stop();
    }

    private void OnStepPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Step.Condition):
                if (!ReferenceEquals(_watchedCondition, Step.Condition))
                {
                    _watchedCondition.PropertyChanged -= OnConditionPropertyChanged;
                    _watchedCondition = Step.Condition;
                    _watchedCondition.PropertyChanged += OnConditionPropertyChanged;
                }

                OnConditionChanged();
                break;
            case nameof(Step.Enabled):
                OnPropertyChanged(nameof(Enabled));
                OnPropertyChanged(nameof(IsDisabled));
                RaisePreview();
                Page?.RefreshToolkitActions();
                Page?.RefreshEditors();
                break;
            case nameof(Step.Note):
                OnPropertyChanged(nameof(Note));
                RaisePreview();
                break;
            case nameof(Step.ContinueOnError):
                OnPropertyChanged(nameof(ContinueOnError));
                OnPropertyChanged(nameof(HasFailureCustomization));
                OnPropertyChanged(nameof(FailureHeaderSummary));
                RaisePreview();
                break;
            case nameof(Step.RetryCount):
                OnPropertyChanged(nameof(RetryEnabled));
                OnPropertyChanged(nameof(RetryCount));
                OnPropertyChanged(nameof(HasFailureCustomization));
                OnPropertyChanged(nameof(FailureHeaderSummary));
                RaisePreview();
                break;
            case nameof(Step.RetryDelaySeconds):
                OnPropertyChanged(nameof(RetryDelaySeconds));
                OnPropertyChanged(nameof(FailureHeaderSummary));
                RaisePreview();
                break;
        }
    }

    private void OnConditionPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => OnConditionChanged();

    public ProjectSession Session { get; }

    internal FlowPageViewModel? Page { get; }

    /// <summary>The editor of a Custom PowerShell step.</summary>
    internal ScriptEditorViewModel? Editor => Fields.FirstOrDefault(f => f.Editor is not null)?.Editor;

    public Step Step { get; }

    public StepDefinition? Definition { get; }

    [ObservableProperty] public partial Phase Phase { get; set; }

    public ObservableCollection<FieldViewModel> Fields { get; }

    public string Title => Definition?.Title ?? Step.Type;

    public string Description => Definition?.Description ?? string.Empty;

    public string Icon => StepIcons.For(Definition);

    public string Summary => Definition?.GetSummary(Step) ?? Step.Type;

    public bool HasAdvancedFields => Fields.Any(f => f.IsAdvanced && (Session.SupportsVersion(f.Definition.MinToolkitVersion) || Step.Has(f.Definition.Name)));

    /// <summary>Tells the user how many extra options exist and previews the first couple before they expand.</summary>
    public string MoreOptionsLabel
    {
        get
        {
            var hidden = Fields
                .Where(f => f.IsAdvanced && !f.IsVisible && f.Definition.IsVisible(Step.Get)
                    && (Session.SupportsVersion(f.Definition.MinToolkitVersion) || Step.Has(f.Definition.Name)))
                .Select(f => f.Label)
                .ToList();
            if (hidden.Count == 0)
            {
                return "Show more options";
            }

            var preview = string.Join(", ", hidden.Take(2));
            var suffix = hidden.Count > 2 ? "…" : string.Empty;
            return $"More options ({hidden.Count}): {preview}{suffix}";
        }
    }

    /// <summary>What the button that shows or hides advanced options says now.</summary>
    public string AdvancedToggleLabel => ShowAdvanced ? "Show fewer options" : MoreOptionsLabel;

    public string ConditionHeaderSummary => HasCondition ? ConditionSummary : "Always runs";

    [ObservableProperty] public partial bool IsConditionExpanded { get; set; }

    public bool HasFailureCustomization => ContinueOnError || RetryEnabled;

    [ObservableProperty] public partial bool IsFailureExpanded { get; set; }

    public string FailureHeaderSummary
    {
        get
        {
            if (RetryEnabled)
            {
                var attempts = Step.RetryCount == 1 ? "1 time" : $"{Step.RetryCount} times";
                var after = ContinueOnError ? "then carries on" : "then stops";
                return $"Retries up to {attempts} ({Step.RetryDelaySeconds}s apart), {after}";
            }

            return ContinueOnError ? "Logs a warning and carries on" : "Stops deployment if this step fails";
        }
    }

    public bool IsCustom => Step.Type == "custom";

    [ObservableProperty] public partial bool ShowAdvanced { get; set; }

    [ObservableProperty] public partial bool IsSelected { get; set; }

    public bool IsDisabled => !Step.Enabled;

    public bool HasWarningsOnly => HasProblems && !HasErrors;

    [ObservableProperty] public partial bool NeedsReview { get; set; }

    [ObservableProperty] public partial IReadOnlyList<ValidationIssue> Problems { get; set; } = [];

    public bool HasProblems => Problems.Count > 0;

    public bool HasErrors => Problems.Any(p => p.Severity == IssueSeverity.Error);

    /// <summary>What to show above the form. The script editor points out mistakes in the script itself, with their place.</summary>
    private IEnumerable<ValidationIssue> FormProblems => Problems.Where(p => Editor is null || !p.IsInScript);

    public bool HasFormProblems => FormProblems.Any();

    public bool HasFormErrors => FormProblems.Any(p => p.Severity == IssueSeverity.Error);

    public string FormProblemText => string.Join("\n", FormProblems.Select(p => p.Message));

    public string ProblemText => string.Join("\n", Problems.Select(p => p.Message));

    /// <summary>The first problem above the form that Packwright can solve itself.</summary>
    internal ValidationIssue? Fixable => FormProblems.FirstOrDefault(p => p.Fix is not null);

    public bool HasFix => Fixable is not null;

    public string FixLabel => Fixable?.Fix?.Label ?? string.Empty;

    public bool Enabled
    {
        get => Step.Enabled;
        set
        {
            if (Step.Enabled == value)
            {
                return;
            }

            Step.Enabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsDisabled));
            RaisePreview();
        }
    }

    public bool ContinueOnError
    {
        get => Step.ContinueOnError;
        set
        {
            if (Step.ContinueOnError == value)
            {
                return;
            }

            Step.ContinueOnError = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasFailureCustomization));
            OnPropertyChanged(nameof(FailureHeaderSummary));
            RaisePreview();
        }
    }

    public bool RetryEnabled
    {
        get => Step.RetryCount > 0;
        set
        {
            var next = value ? (Step.RetryCount > 0 ? Step.RetryCount : 2) : 0;
            if (Step.RetryCount == next)
            {
                return;
            }

            Step.RetryCount = next;
            if (value && Step.RetryDelaySeconds <= 0)
            {
                Step.RetryDelaySeconds = 15;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(RetryCount));
            OnPropertyChanged(nameof(RetryDelaySeconds));
            OnPropertyChanged(nameof(HasFailureCustomization));
            OnPropertyChanged(nameof(FailureHeaderSummary));
            RaisePreview();
        }
    }

    public double RetryCount
    {
        get => Step.RetryCount > 0 ? Step.RetryCount : 2;
        set
        {
            if (double.IsNaN(value))
            {
                OnPropertyChanged();
                return;
            }

            var clamped = Math.Clamp((int)Math.Round(value), 1, 20);
            if (Step.RetryCount == clamped)
            {
                OnPropertyChanged();
                return;
            }

            Step.RetryCount = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RetryEnabled));
            OnPropertyChanged(nameof(HasFailureCustomization));
            OnPropertyChanged(nameof(FailureHeaderSummary));
            RaisePreview();
        }
    }

    public double RetryDelaySeconds
    {
        get => Step.RetryDelaySeconds > 0 ? Step.RetryDelaySeconds : 15;
        set
        {
            if (double.IsNaN(value))
            {
                OnPropertyChanged();
                return;
            }

            var clamped = Math.Clamp((int)Math.Round(value), 1, 3600);
            if (Step.RetryDelaySeconds == clamped)
            {
                OnPropertyChanged();
                return;
            }

            Step.RetryDelaySeconds = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FailureHeaderSummary));
            RaisePreview();
        }
    }

    public string Note
    {
        get => Step.Note;
        set
        {
            var normalized = value ?? string.Empty;
            if (Step.Note == normalized)
            {
                return;
            }

            Step.Note = normalized;
            OnPropertyChanged();
            RaisePreview();
        }
    }

    private IReadOnlyList<ConditionOption> _conditionOptions = [];

    /// <summary>The same list for as long as it holds the same conditions. A box that gets a new one loses its selection.</summary>
    public IReadOnlyList<ConditionOption> ConditionOptions
    {
        get
        {
            var options = ConditionOption.All
                .Where(o => Session.SupportsVersion(StepCondition.MinToolkitVersion(o.Kind)) || o.Kind == Step.Condition.Kind)
                .ToList();
            if (!options.SequenceEqual(_conditionOptions))
            {
                _conditionOptions = options;
            }

            return _conditionOptions;
        }
    }

    public ConditionOption SelectedCondition
    {
        get => ConditionOption.All.FirstOrDefault(o => o.Kind == Step.Condition.Kind) ?? ConditionOption.All[0];
        set
        {
            if (value is not null && value.Kind != Step.Condition.Kind)
            {
                Step.Condition.Kind = value.Kind;
            }
        }
    }

    public string ConditionValue
    {
        get => Step.Condition.Value;
        set => Step.Condition.Value = value ?? string.Empty;
    }

    public string ConditionValue2
    {
        get => Step.Condition.Value2;
        set => Step.Condition.Value2 = value ?? string.Empty;
    }

    public bool ConditionNegate
    {
        get => Step.Condition.Negate;
        set => Step.Condition.Negate = value;
    }

    public bool HasCondition => Step.Condition.IsActive;

    public string ConditionSummary => Step.Condition.Describe();

    public string Preview => string.Join(Environment.NewLine, StepEmitter.Emit(Step));

    /// <summary>Writing out a long script takes longer than a key press, so it waits until someone looks at the result.</summary>
    internal void RaisePreview()
    {
        if (Page is not { IsPreviewOpen: false })
        {
            OnPropertyChanged(nameof(Preview));
        }
    }

    internal void OnValuesChanged(FieldViewModel? source = null)
    {
        if (_refreshing)
        {
            return;
        }

        RefreshFields(source);
        Page?.RefreshToolkitActions();
        OnPropertyChanged(nameof(ConditionOptions));
        OnPropertyChanged(nameof(SelectedCondition));
        OnPropertyChanged(nameof(HasAdvancedFields));
        OnPropertyChanged(nameof(MoreOptionsLabel));
        OnPropertyChanged(nameof(AdvancedToggleLabel));
        OnPropertyChanged(nameof(Summary));
        RaisePreview();
    }

    private void OnConditionChanged()
    {
        OnPropertyChanged(nameof(SelectedCondition));
        OnPropertyChanged(nameof(ConditionValue));
        OnPropertyChanged(nameof(ConditionValue2));
        OnPropertyChanged(nameof(ConditionNegate));
        OnPropertyChanged(nameof(HasCondition));
        OnPropertyChanged(nameof(ConditionSummary));
        OnPropertyChanged(nameof(ConditionHeaderSummary));
        RaisePreview();
    }

    partial void OnShowAdvancedChanged(bool value)
    {
        RefreshFields();
        OnPropertyChanged(nameof(MoreOptionsLabel));
        OnPropertyChanged(nameof(AdvancedToggleLabel));
    }

    partial void OnProblemsChanged(IReadOnlyList<ValidationIssue> value)
    {
        OnPropertyChanged(nameof(HasProblems));
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(HasWarningsOnly));
        OnPropertyChanged(nameof(HasFormProblems));
        OnPropertyChanged(nameof(HasFormErrors));
        OnPropertyChanged(nameof(FormProblemText));
        OnPropertyChanged(nameof(ProblemText));
        OnPropertyChanged(nameof(HasFix));
        OnPropertyChanged(nameof(FixLabel));
    }

    private void RefreshFields(FieldViewModel? source = null)
    {
        _refreshing = true;
        try
        {
            foreach (var field in Fields)
            {
                field.Refresh(ShowAdvanced, notifyValue: !ReferenceEquals(field, source));
            }
        }
        finally
        {
            _refreshing = false;
        }
    }
}
