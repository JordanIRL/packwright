using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Packwright.Core.Models;

/// <summary>
/// One action in a deployment phase. The <see cref="Type"/> refers to a step definition in the
/// step catalog; <see cref="Values"/> holds the user's input for each of the definition's fields.
/// </summary>
public partial class Step : ObservableObject
{
    public Step()
    {
        Condition.PropertyChanged += OnConditionPropertyChanged;
    }

    public Step(string type, IDictionary<string, string>? values = null)
        : this()
    {
        Type = type;
        if (values is not null)
        {
            foreach (var kv in values)
            {
                Values[kv.Key] = kv.Value ?? string.Empty;
            }
        }
    }

    public Guid Id { get; set; } = Guid.NewGuid();

    [ObservableProperty] public partial string Type { get; set; } = string.Empty;
    [ObservableProperty] public partial bool Enabled { get; set; } = true;

    /// <summary>Free text shown as a comment above the generated code.</summary>
    [ObservableProperty] public partial string Note { get; set; } = string.Empty;

    /// <summary>When true, a failure is logged as a warning and the deployment continues.</summary>
    [ObservableProperty] public partial bool ContinueOnError { get; set; }

    /// <summary>Optional automatic retry count when this step throws an error (0 = no retries).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [ObservableProperty] public partial int RetryCount { get; set; }

    /// <summary>Seconds to wait between automatic retries when <see cref="RetryCount"/> is greater than zero.</summary>
    [ObservableProperty] public partial int RetryDelaySeconds { get; set; } = 15;

    [ObservableProperty] public partial StepCondition Condition { get; set; } = new();

    private Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Values
    {
        get => _values;
        set
        {
            var next = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (value is not null)
            {
                foreach (var (k, v) in value)
                {
                    next[k] = v ?? string.Empty;
                }
            }

            _values = next;
        }
    }

    public string Get(string key) => Values.TryGetValue(key, out var v) && v is not null ? v : string.Empty;

    public bool GetBool(string key) => bool.TryParse(Get(key), out var b) && b;

    public bool Has(string key) => !string.IsNullOrWhiteSpace(Get(key));

    public void Set(string key, string? value)
    {
        var normalized = value ?? string.Empty;
        if (Values.TryGetValue(key, out var existing) && existing == normalized)
        {
            return;
        }

        if (normalized.Length == 0)
        {
            Values.Remove(key);
        }
        else
        {
            Values[key] = normalized;
        }

        OnPropertyChanged(nameof(Values));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised whenever any field value changes.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// The step with plain line feeds in its values. The app's text boxes put a lone carriage return between lines,
    /// which code that splits lines or quotes text would otherwise miss. Returns this step when there are none.
    /// </summary>
    public Step WithLineFeeds()
    {
        if (!Values.Values.Any(v => v.Contains('\r')) && !Condition.Value.Contains('\r') && !Condition.Value2.Contains('\r'))
        {
            return this;
        }

        var copy = Clone();
        copy.Id = Id;
        foreach (var (key, value) in Values)
        {
            copy.Values[key] = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        }

        copy.Condition.Value = copy.Condition.Value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        copy.Condition.Value2 = copy.Condition.Value2.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return copy;
    }

    public Step Clone()
    {
        var copy = new Step(Type, Values)
        {
            Enabled = Enabled,
            Note = Note,
            ContinueOnError = ContinueOnError,
            RetryCount = RetryCount,
            RetryDelaySeconds = RetryDelaySeconds,
            Condition = Condition.Clone(),
        };
        return copy;
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not nameof(Values))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnConditionChanged(StepCondition oldValue, StepCondition newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnConditionPropertyChanged;
        }

        if (newValue is null)
        {
            Condition = new StepCondition();
            return;
        }

        newValue.PropertyChanged += OnConditionPropertyChanged;
    }

    private void OnConditionPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        => Changed?.Invoke(this, EventArgs.Empty);
}

public enum ConditionKind
{
    Always,
    ApplicationInstalled,
    FileExists,
    FolderExists,
    RegistryKeyExists,
    RegistryValueExists,
    ProcessRunning,
    OperatingSystem64Bit,
    UserLoggedOn,
    Expression,
    ServiceExists,
    PendingRestart,
    OnAcPower,
    NetworkConnected,
    UserIsBusy,
    AutopilotEspActive,
    OobeCompleted,
    PowerPointRunning,
    MicrophoneInUse,
    UserInFocusMode,
    CallerIsAdmin,
}

/// <summary>An optional guard that decides whether a step runs.</summary>
public partial class StepCondition : ObservableObject
{
    [ObservableProperty] public partial ConditionKind Kind { get; set; } = ConditionKind.Always;
    [ObservableProperty] public partial string Value { get; set; } = string.Empty;
    [ObservableProperty] public partial string Value2 { get; set; } = string.Empty;
    [ObservableProperty] public partial bool Negate { get; set; }

    [JsonIgnore]
    public bool IsActive => Kind != ConditionKind.Always;

    public static bool RequiresValue(ConditionKind kind) => kind is not (
        ConditionKind.Always
        or ConditionKind.OperatingSystem64Bit
        or ConditionKind.UserLoggedOn
        or ConditionKind.PendingRestart
        or ConditionKind.OnAcPower
        or ConditionKind.NetworkConnected
        or ConditionKind.UserIsBusy
        or ConditionKind.AutopilotEspActive
        or ConditionKind.OobeCompleted
        or ConditionKind.PowerPointRunning
        or ConditionKind.MicrophoneInUse
        or ConditionKind.UserInFocusMode
        or ConditionKind.CallerIsAdmin);

    /// <summary>Minimum PSADT version required by this condition, or null if supported from 4.1.</summary>
    public static string? MinToolkitVersion(ConditionKind kind) => kind == ConditionKind.UserInFocusMode ? "4.2" : null;

    partial void OnKindChanged(ConditionKind value) => OnPropertyChanged(nameof(IsActive));

    public StepCondition Clone() => new() { Kind = Kind, Value = Value, Value2 = Value2, Negate = Negate };

    /// <summary>The condition in plain words, for example "Only if Contoso Agent is installed".</summary>
    public string Describe()
    {
        if (!IsActive)
        {
            return string.Empty;
        }

        var text = Kind switch
        {
            ConditionKind.ApplicationInstalled => $"{Value} is installed",
            ConditionKind.RegistryValueExists => $"{Value}\\{Value2} exists",
            ConditionKind.ProcessRunning => $"{Value} is running",
            ConditionKind.ServiceExists => $"{Value} service exists",
            ConditionKind.OperatingSystem64Bit => "Windows is 64-bit",
            ConditionKind.UserLoggedOn => "someone is signed in",
            ConditionKind.PendingRestart => "a restart is pending",
            ConditionKind.OnAcPower => "the device is plugged in",
            ConditionKind.NetworkConnected => "the device has a network connection",
            ConditionKind.UserIsBusy => "the user is busy",
            ConditionKind.AutopilotEspActive => "Autopilot setup (ESP) is running",
            ConditionKind.OobeCompleted => "Windows setup (OOBE) has finished",
            ConditionKind.PowerPointRunning => "a PowerPoint presentation is running",
            ConditionKind.MicrophoneInUse => "the microphone is in use",
            ConditionKind.UserInFocusMode => "Focus mode / Do Not Disturb is on",
            ConditionKind.CallerIsAdmin => "running as administrator",
            ConditionKind.Expression => Value,
            _ => $"{Value} exists",
        };
        return (Negate ? "Unless " : "Only if ") + text;
    }
}
