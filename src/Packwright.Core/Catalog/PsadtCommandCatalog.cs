using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Packwright.Core.Catalog;

/// <summary>
/// The public PSAppDeployToolkit commands with their parameters and parameter sets, extracted from the
/// toolkit's own source. Used to validate the parameters each step will pass before the package is built.
/// </summary>
public sealed class PsadtCommandCatalog
{
    private const string AllSets = "__AllParameterSets";

    private static readonly Lazy<PsadtCommandCatalog> DefaultInstance = new(LoadEmbedded);

    /// <summary>Common parameters every advanced function accepts.</summary>
    public static readonly IReadOnlySet<string> CommonParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Verbose", "Debug", "ErrorAction", "WarningAction", "InformationAction", "ProgressAction", "ErrorVariable",
        "WarningVariable", "InformationVariable", "OutVariable", "OutBuffer", "PipelineVariable", "WhatIf", "Confirm",
    };

    private readonly Dictionary<string, CommandInfo> _commands;

    private PsadtCommandCatalog(string toolkitVersion, Dictionary<string, CommandInfo> commands)
    {
        ToolkitVersion = toolkitVersion;
        _commands = new Dictionary<string, CommandInfo>(commands, StringComparer.OrdinalIgnoreCase);
    }

    public static PsadtCommandCatalog Default => DefaultInstance.Value;

    public string ToolkitVersion { get; }

    public IEnumerable<string> CommandNames => _commands.Keys.Order(StringComparer.OrdinalIgnoreCase);

    public bool Contains(string command) => _commands.ContainsKey(command);

    public CommandInfo? Get(string command) => _commands.TryGetValue(command, out var c) ? c : null;

    /// <summary>
    /// Checks that the given parameter names exist and that at least one parameter set accepts them together
    /// with all of that set's mandatory parameters.
    /// </summary>
    public ParameterCheck Check(string command, IEnumerable<string> parameterNames)
    {
        if (!_commands.TryGetValue(command, out var info))
        {
            return ParameterCheck.Fail($"{command} is not a PSAppDeployToolkit {ToolkitVersion} command.");
        }

        var names = parameterNames.Where(n => !CommonParameters.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var resolved = new List<ParameterInfo>();
        foreach (var name in names)
        {
            var p = info.Find(name);
            if (p is null)
            {
                return ParameterCheck.Fail($"{command} has no parameter -{name}.");
            }

            resolved.Add(p);
        }

        var setNames = info.Parameters.SelectMany(p => p.Sets.Keys).Where(s => s != AllSets).Distinct().ToList();

        // A default set can exist without parameters of its own (for example 'None'); it then holds only the shared parameters.
        if (info.DefaultParameterSet is { Length: > 0 } defaultSet && !setNames.Contains(defaultSet))
        {
            setNames.Insert(0, defaultSet);
        }

        if (setNames.Count == 0)
        {
            setNames.Add(AllSets);
        }

        string? lastProblem = null;
        foreach (var set in setNames)
        {
            var allInSet = resolved.All(p => p.Sets.ContainsKey(set) || p.Sets.ContainsKey(AllSets));
            if (!allInSet)
            {
                continue;
            }

            var missing = info.Parameters
                .Where(p => (p.Sets.TryGetValue(set, out var m) && m) || (p.Sets.TryGetValue(AllSets, out var am) && am))
                .Where(p => !resolved.Contains(p))
                .Select(p => p.Name)
                .ToList();
            if (missing.Count == 0)
            {
                return ParameterCheck.Ok(set);
            }

            lastProblem ??= $"{command} also needs -{string.Join(", -", missing)} with these options.";
        }

        return ParameterCheck.Fail(lastProblem ?? $"These options can't be used together in {command}: -{string.Join(", -", names)}.");
    }

    private static PsadtCommandCatalog LoadEmbedded()
    {
        var asm = typeof(PsadtCommandCatalog).Assembly;
        var name = asm.GetManifestResourceNames().Single(n => n.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && n.Contains("psadt-commands", StringComparison.OrdinalIgnoreCase));
        using var stream = asm.GetManifestResourceStream(name)!;
        var raw = JsonSerializer.Deserialize<RawCatalog>(stream) ?? throw new InvalidOperationException("Command catalog is empty.");
        var commands = raw.Commands.ToDictionary(
            kv => kv.Key,
            kv => new CommandInfo(kv.Key, kv.Value.Default, kv.Value.Params.Select(p => new ParameterInfo(p.Name, p.Type, p.Sets, p.ValidValues ?? [], p.Aliases ?? [])).ToList()));
        return new PsadtCommandCatalog(raw.ToolkitVersion, commands);
    }

    private sealed class RawCatalog
    {
        [JsonPropertyName("toolkitVersion")] public string ToolkitVersion { get; set; } = string.Empty;
        [JsonPropertyName("commands")] public Dictionary<string, RawCommand> Commands { get; set; } = [];
    }

    private sealed class RawCommand
    {
        [JsonPropertyName("default")] public string? Default { get; set; }
        [JsonPropertyName("params")] public List<RawParam> Params { get; set; } = [];
    }

    private sealed class RawParam
    {
        [JsonPropertyName("n")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("t")] public string Type { get; set; } = string.Empty;
        [JsonPropertyName("s")] public Dictionary<string, bool> Sets { get; set; } = [];
        [JsonPropertyName("v")] public string[]? ValidValues { get; set; }
        [JsonPropertyName("a")] public string[]? Aliases { get; set; }
    }
}

public sealed record CommandInfo(string Name, string? DefaultParameterSet, IReadOnlyList<ParameterInfo> Parameters)
{
    public ParameterInfo? Find(string name) =>
        Parameters.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? Parameters.FirstOrDefault(p => p.Aliases.Contains(name, StringComparer.OrdinalIgnoreCase));
}

public sealed record ParameterInfo(string Name, string Type, IReadOnlyDictionary<string, bool> Sets, IReadOnlyList<string> ValidValues, IReadOnlyList<string> Aliases)
{
    public bool IsSwitch => Type == "switch";
}

public readonly record struct ParameterCheck(bool IsValid, string? Message, string? ParameterSet)
{
    public static ParameterCheck Ok(string set) => new(true, null, set);

    public static ParameterCheck Fail(string message) => new(false, message, null);
}
