using Packwright.Core.Models;

namespace Packwright.Core.Catalog;

public static class StepCategories
{
    public const string Install = "Install & uninstall";
    public const string Files = "Files & folders";
    public const string Registry = "Registry";
    public const string Shortcuts = "Shortcuts";
    public const string Services = "Services";
    public const string System = "System";
    public const string UserInterface = "User interface";
    public const string Scripting = "Logging & scripting";

    public static readonly string[] Ordered = [Install, Files, Registry, Shortcuts, Services, System, UserInterface, Scripting];
}

/// <summary>A kind of step the user can add to a deployment phase.</summary>
public sealed class StepDefinition
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public required string Category { get; init; }

    public string Icon { get; init; } = "gear";

    public string Description { get; init; } = string.Empty;

    /// <summary>The PSADT function this step calls. Null for steps with a custom emitter only.</summary>
    public string? Command { get; init; }

    public IReadOnlyList<FieldDefinition> Fields { get; init; } = [];

    /// <summary>Short human-readable description of a configured step.</summary>
    public Func<Step, string>? Summarize { get; init; }

    /// <summary>Optional custom code generation. When null the step calls <see cref="Command"/> with its fields.</summary>
    public Func<Step, IReadOnlyList<string>>? Emit { get; init; }

    /// <summary>Lines that follow the call of <see cref="Command"/> in a step without a custom emitter.</summary>
    public Func<Step, IReadOnlyList<string>>? Follow { get; init; }

    /// <summary>Optional custom parameter list builder for steps whose emitted parameters differ from <see cref="StepCatalog.DefaultParameters"/>.</summary>
    public Func<Step, List<(string Name, string Value)>>? BuildParameters { get; init; }

    /// <summary>Extra words that help the "Add step" search find this step.</summary>
    public string Keywords { get; init; } = string.Empty;

    /// <summary>Minimum PSADT version required (for example "4.2"). Null means supported from 4.1.</summary>
    public string? MinToolkitVersion { get; init; }

    public string GetSummary(Step step)
    {
        try
        {
            var text = Summarize?.Invoke(step.WithLineFeeds());
            return string.IsNullOrWhiteSpace(text) ? Title : text.Trim();
        }
        catch
        {
            return Title;
        }
    }

    public bool Matches(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var haystack = $"{Title} {Category} {Description} {Command} {Keywords}";
        return query.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .All(term => haystack.Contains(term, StringComparison.OrdinalIgnoreCase));
    }
}
