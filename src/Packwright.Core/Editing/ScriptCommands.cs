using Packwright.Core.Catalog;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Editing;

/// <summary>The commands a step's PowerShell can use beside PowerShell's own. They're read from files, and nothing is loaded or run.</summary>
/// <param name="Catalog">The commands of the toolkit in use.</param>
/// <param name="Extensions">The commands of the package's toolkit extensions, and the functions that earlier steps define.</param>
/// <param name="HasExtensions">True when the package has extensions, even ones that couldn't be read.</param>
public sealed record ScriptCommands(PsadtCommandCatalog Catalog, IReadOnlySet<string> Extensions, bool HasExtensions)
{
    /// <summary>Reads the commands of a toolkit and of the extensions a project lists. It can take a second the first time.</summary>
    /// <param name="functions">What the steps before this one define, from <see cref="ScriptAnalyzer.FunctionsBefore"/>.</param>
    public static ScriptCommands Load(string? toolkitPath, IReadOnlyList<string> extensions, string? projectDirectory, string? libraryRoot, IEnumerable<string>? functions = null)
    {
        var commands = new HashSet<string>(ExtensionLibrary.ReadCommands(extensions, projectDirectory, libraryRoot), StringComparer.OrdinalIgnoreCase);
        commands.UnionWith(functions ?? []);
        return new(PsadtCommandCatalog.ForToolkit(toolkitPath), commands, extensions.Any(e => !string.IsNullOrWhiteSpace(e)));
    }

    /// <summary>Finds the mistakes in a step's PowerShell, the same way as the checks before a build.</summary>
    public IReadOnlyList<ScriptProblem> Check(string script, CancellationToken ct = default) => ScriptAnalyzer.AnalyzeStep(script, Catalog, Extensions, ct);

    /// <summary>A command an extension could still add is only worth a warning.</summary>
    public bool IsWarning(ScriptProblem problem) => problem.IsWarning || (problem.IsUnknownCommand && HasExtensions);
}
