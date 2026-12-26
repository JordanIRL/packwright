using System.Text.Json;
using System.Text.Json.Nodes;
using Packwright.Core.Catalog;
using Packwright.Core.Models;

namespace Packwright.Core.Library;

/// <summary>
/// Deployment steps from one phase, kept in order under a name to add to other packages. A package gets copies, so
/// changing them, or the group, never affects the other.
/// </summary>
public sealed class StepGroup : SavedItem
{
    public const int MaxSteps = 200;

    public IReadOnlyList<Step> Steps { get; init; } = [];

    /// <summary>Copies of the steps with IDs of their own, ready to go into a package.</summary>
    public IReadOnlyList<Step> CreateCopies() => Steps.Select(s => s.Clone()).ToList();

    /// <summary>The steps in a few words, for example "Set registry value, Delete folder and 2 more".</summary>
    public string Summary
    {
        get
        {
            var titles = Steps.Select(s => StepCatalog.Find(s.Type)?.Title ?? s.Type).Distinct().ToList();
            return titles.Count <= 3 ? string.Join(", ", titles) : $"{string.Join(", ", titles.Take(2))} and {titles.Count - 2} more";
        }
    }

    protected override IEnumerable<string> SearchText =>
        [.. base.SearchText, .. Steps.Select(s => StepCatalog.Find(s.Type)).OfType<StepDefinition>().SelectMany(d => new[] { d.Title, d.Category, d.Keywords })];
}

/// <summary>Reads and writes step groups as .pwsteps files.</summary>
public sealed class StepGroupFormat : SavedFormat<StepGroup>
{
    public const string FileExtension = ".pwsteps";

    public override string Marker => "packwright-steps";

    public override int CurrentVersion => 1;

    public override string Noun => "step group";

    public override string Extension => FileExtension;

    public override string? Problem(StepGroup item, IReadOnlyList<StepGroup> others) =>
        item.Steps.Count == 0 ? "The step group has no steps."
        : item.Steps.Count > StepGroup.MaxSteps ? $"The step group has more than {StepGroup.MaxSteps} steps."
        : null;

    protected override void WriteBody(StepGroup item, JsonObject root)
    {
        var steps = new JsonArray();
        foreach (var step in item.Steps)
        {
            var values = new JsonObject();
            foreach (var (key, value) in step.Values)
            {
                values[key] = value;
            }

            steps.Add((JsonNode)new JsonObject
            {
                ["type"] = step.Type,
                ["enabled"] = step.Enabled,
                ["note"] = step.Note,
                ["continueOnError"] = step.ContinueOnError,
                ["retryCount"] = step.RetryCount,
                ["retryDelaySeconds"] = step.RetryDelaySeconds,
                ["condition"] = new JsonObject
                {
                    ["kind"] = JsonNamingPolicy.CamelCase.ConvertName(step.Condition.Kind.ToString()),
                    ["value"] = step.Condition.Value,
                    ["value2"] = step.Condition.Value2,
                    ["negate"] = step.Condition.Negate,
                },
                ["values"] = values,
            });
        }

        root["steps"] = steps;
    }

    protected override StepGroup ReadBody(JsonObject root)
    {
        if (root["steps"] is not JsonArray { Count: > 0 } saved)
        {
            throw new FormatException("The step group has no steps.");
        }

        if (saved.Count > StepGroup.MaxSteps)
        {
            throw new FormatException($"The step group has more than {StepGroup.MaxSteps} steps.");
        }

        return new StepGroup { Steps = saved.Select((node, i) => ReadStep(node, i + 1)).ToList() };
    }

    private Step ReadStep(JsonNode? node, int number)
    {
        if (node is not JsonObject saved)
        {
            throw Invalid(number, "isn't a step");
        }

        var type = ReadString(saved, "type").Trim();
        if (type.Length == 0)
        {
            throw Invalid(number, "has no type");
        }

        // A type this version doesn't know is kept, so the group stays whole, but it can't be added to a package.
        var step = new Step(StepCatalog.Find(type)?.Id ?? type)
        {
            Note = ReadString(saved, "note"),
            Enabled = Read(saved, "enabled", true, number),
            ContinueOnError = Read(saved, "continueOnError", false, number),
            RetryCount = Read(saved, "retryCount", 0, number),
            RetryDelaySeconds = Read(saved, "retryDelaySeconds", 15, number),
        };
        if (saved["values"] is { } valuesNode)
        {
            if (valuesNode is not JsonObject values)
            {
                throw Invalid(number, "has settings that aren't valid");
            }

            foreach (var (key, _) in values)
            {
                // Keys are compared without case in a step, so a second spelling would silently win.
                if (step.Values.ContainsKey(key))
                {
                    throw Invalid(number, $"has \"{key}\" twice");
                }

                step.Values[key] = ReadString(values, key);
            }
        }

        if (saved["condition"] is { } conditionNode)
        {
            if (conditionNode is not JsonObject condition)
            {
                throw Invalid(number, "has a condition that isn't valid");
            }

            var kind = ReadString(condition, "kind");
            step.Condition = new StepCondition
            {
                Kind = Enum.GetValues<ConditionKind>()
                    .Where(k => string.Equals(k.ToString(), kind, StringComparison.OrdinalIgnoreCase))
                    .Cast<ConditionKind?>()
                    .FirstOrDefault() ?? throw Invalid(number, $"uses a condition this version of Packwright doesn't know: \"{kind}\""),
                Value = ReadString(condition, "value"),
                Value2 = ReadString(condition, "value2"),
                Negate = Read(condition, "negate", false, number),
            };
        }

        return step;
    }

    private static T Read<T>(JsonObject saved, string key, T missing, int number)
        where T : struct
    {
        if (saved[key] is not { } node)
        {
            return missing;
        }

        return node is JsonValue value && value.TryGetValue<T>(out var read) ? read : throw Invalid(number, $"has a \"{key}\" that isn't valid");
    }

    private static FormatException Invalid(int number, string problem) => new($"Step {number} {problem}.");
}
