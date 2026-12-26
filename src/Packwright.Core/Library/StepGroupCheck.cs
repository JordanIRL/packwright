using System.Text.RegularExpressions;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Library;

/// <summary>A file a step needs that isn't in the package.</summary>
/// <param name="Path">Where the step expects it, relative to the folder.</param>
/// <param name="Field">The step's field when it can name another file instead, otherwise null.</param>
public sealed record MissingFile(PackageFolder Folder, string Path, string? Field)
{
    public string Name => System.IO.Path.GetFileName(Path);

    /// <summary>A name without an extension is usually a folder, such as Drivers, but can be a file, such as hosts.</summary>
    public bool CouldBeFolder => Field is null && System.IO.Path.GetExtension(Path).Length == 0;
}

/// <summary>Something to know or fix before a step goes into a package.</summary>
/// <param name="Blocks">The step can't work in this package, whatever is changed in it.</param>
public sealed record StepProblem(string Message, bool Blocks = false, MissingFile? File = null);

/// <summary>
/// Compares steps with the package they're about to go into. It works on a copy of the project and reads the steps as
/// data, so checking changes nothing and runs nothing.
/// </summary>
public static partial class StepGroupCheck
{
    /// <summary>Why a step can't go into this package at all, or null.</summary>
    public static StepProblem? Blocker(PackageProject project, DeploymentType type, Step step, string? toolkitVersion)
    {
        if (StepCatalog.Find(step.Type) is not { } definition)
        {
            return new($"This version of Packwright doesn't know the step \"{step.Type}\".", Blocks: true);
        }

        if (project.RemediationOnly)
        {
            return type == DeploymentType.Uninstall && StepEffects.WorksInRemediation(step) ? null
                : new("A removal remediation can only uninstall apps and clean up leftovers.", Blocks: true);
        }

        if (!ToolkitLibrary.MeetsMinimumVersion(toolkitVersion, definition.MinToolkitVersion))
        {
            return new($"Needs PSAppDeployToolkit {definition.MinToolkitVersion} or later. You use {toolkitVersion}.", Blocks: true);
        }

        return step.Type is "firewall-set" or "firewall-remove" && InstallsAsUser(project)
            ? new("Windows Firewall steps need a System installation. This package installs as the signed-in user.", Blocks: true)
            : null;
    }

    /// <summary>
    /// The problems <paramref name="steps"/> would have in the package, in the same order. <paramref name="files"/> are
    /// about to be added with them.
    /// </summary>
    /// <param name="validate">Checks a project with the toolkit and extensions in use.</param>
    public static IReadOnlyList<IReadOnlyList<StepProblem>> Problems(
        PackageProject project,
        DeploymentType type,
        Phase phase,
        int index,
        IReadOnlyList<Step> steps,
        IReadOnlyList<PackageFile> files,
        Func<PackageProject, IEnumerable<ValidationIssue>> validate)
    {
        var copy = ProjectSerializer.Snapshot(project);
        foreach (var file in files)
        {
            copy.Files.Add(new PackageFile { SourcePath = file.SourcePath, Folder = file.Folder, SubFolder = file.SubFolder, IsDirectory = file.IsDirectory });
        }

        var target = copy.GetFlow(type).Get(phase);
        var added = steps.Select(s => s.Clone()).ToList();
        for (var i = 0; i < added.Count; i++)
        {
            target.Insert(Math.Clamp(index + i, 0, target.Count), added[i]);
        }

        var issues = validate(copy).Where(i => i.Step is not null).ToLookup(i => i.Step!);
        return added.Select(step => (IReadOnlyList<StepProblem>)
        [
            .. Files(copy, step, target.Concat(copy.GetFlow(type).Pre).Concat(copy.GetFlow(type).Main)),
            .. Account(copy, step),
            .. ReplacedRule(copy, type, step),
            .. issues[step]
                .Where(i => !i.Message.Contains("isn't in Package files", StringComparison.Ordinal))
                .Select(i => new StepProblem(Capitalise(Place().Replace(i.Message, string.Empty, 1))))
                .DefaultIfEmpty(Syntax(step))
                .OfType<StepProblem>(),
        ]).ToList();
    }

    /// <summary>The project's own check names the later of two steps with one rule. A step going in first needs to know too.</summary>
    private static IEnumerable<StepProblem> ReplacedRule(PackageProject project, DeploymentType type, Step step)
    {
        static bool Sets(Step s) => s.Enabled && s.Type == "firewall-set" && s.Has("RuleName") && !s.Condition.IsActive;
        var flow = project.GetFlow(type);
        var name = step.Get("RuleName").Trim();
        if (Sets(step) && flow.Pre.Concat(flow.Main).Concat(flow.Post).SkipWhile(s => s != step).Skip(1)
            .Any(s => Sets(s) && string.Equals(s.Get("RuleName").Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            yield return new($"The firewall rule \"{name}\" is set by a later step too, which replaces this one. Give it another name to keep both.");
        }
    }

    private static StepProblem? Syntax(Step step) =>
        ScriptAnalyzer.SyntaxErrors(StepEffects.Script(step)).FirstOrDefault() is { } error ? new($"The generated PowerShell has a mistake: {error.Message}") : null;

    /// <summary>Files the step names that the package doesn't have.</summary>
    /// <param name="alongside">Steps that may create what this one uses, such as a mounted image.</param>
    public static IEnumerable<StepProblem> Files(PackageProject project, Step step, IEnumerable<Step>? alongside = null)
    {
        var definition = StepCatalog.Find(step.Type);
        if (definition is null || project.RemediationOnly)
        {
            yield break;
        }

        var made = (alongside ?? []).Append(step).SelectMany(Outputs).Select(o => Reference(o)).OfType<(PackageFolder Folder, string Path)>().ToList();
        var seen = new HashSet<(PackageFolder, string)>();
        foreach (var (folder, path, field) in Wanted(project, definition, step))
        {
            var isMade = made.Any(m => m.Folder == folder && (path.Equals(m.Path, StringComparison.OrdinalIgnoreCase) || Starts(path, m.Path + "\\")));
            if (path.Length > 0 && !isMade && !Has(project, folder, path) && seen.Add((folder, path.ToUpperInvariant())))
            {
                yield return Missing(new(folder, path, field));
            }
        }
    }

    private static IEnumerable<(PackageFolder Folder, string Path, string? Field)> Wanted(PackageProject project, StepDefinition definition, Step step)
    {
        var fields = definition.Fields.Where(f => f.IsVisible(step.Get) && step.Has(f.Name)).ToList();
        foreach (var field in fields.Where(f => !OutputFields.Contains((step.Type, f.Name))))
        {
            var value = step.Get(field.Name);
            if (field.Kind is not (FieldKind.PackageFile or FieldKind.Path or FieldKind.List))
            {
                foreach (var (folder, path) in InText(project, value))
                {
                    yield return (folder, path, null);
                }

                continue;
            }

            // The whole value is a path here, so nothing in it ends the name.
            foreach (var line in field.Kind == FieldKind.List ? Generation.Ps.SplitList(value) : [value])
            {
                var name = line.Trim();
                if (Reference(name) is { } reference)
                {
                    yield return (reference.Folder, reference.Path, null);
                }
                else if (IsBareName(name) && (field.Kind == FieldKind.PackageFile || field.Name is "Transforms" or "Patches" or "Dependencies"))
                {
                    yield return (PackageFolder.Files, field.Name is "Transforms" or "Patches" ? BesideInstaller(project, step, name) : Normal(name), field.Kind == FieldKind.PackageFile ? field.Name : null);
                }
            }
        }

        foreach (var (folder, path) in new[] { step.Condition.Value, step.Condition.Value2 }.SelectMany(t => InText(project, t)))
        {
            yield return (folder, path, null);
        }
    }

    /// <summary>Transforms and patches are looked up next to the MSI first, then in Files.</summary>
    private static string BesideInstaller(PackageProject project, Step step, string name)
    {
        var installer = step.Get("FilePath").Trim();
        var folder = IsBareName(installer) ? Path.GetDirectoryName(Normal(installer)) ?? string.Empty : string.Empty;
        return Has(project, PackageFolder.Files, Normal(name)) ? Normal(name) : Path.Combine(folder, Normal(name));
    }

    /// <summary>Paths into the package inside arguments, scripts and other text, where something else can follow the name.</summary>
    private static IEnumerable<(PackageFolder Folder, string Path)> InText(PackageProject project, string text)
    {
        foreach (Match match in FolderPath().Matches(text))
        {
            var folder = FolderOf(match);
            var rest = Normal(match.Groups["path"].Value);
            if (rest.Length == 0 || rest[0] == '$')
            {
                continue;
            }

            // A quote before the path also ends it. Otherwise it ends after the extension, or at the first space.
            var quote = match.Index > 0 && text[match.Index - 1] is '"' or '\'' ? rest.IndexOf(text[match.Index - 1]) : -1;
            if (quote < 0 && Has(project, folder, rest, isStart: true))
            {
                continue;
            }

            var name = (quote >= 0 ? rest[..quote] : FileName().Match(rest) is { Success: true } file ? file.Value : EndOfName().Split(rest)[0])
                .TrimEnd('\\', ' ');
            if (name.Length > 0 && !name.Contains('$') && !Has(project, folder, name))
            {
                yield return (folder, name);
            }
        }
    }

    /// <summary>What a step makes for later ones. These are places to write to, not files to look for.</summary>
    private static readonly HashSet<(string Type, string Field)> OutputFields =
    [
        ("mount-wim", "Path"), ("dismount-wim", "Path"), ("new-mst", "NewTransformPath"), ("new-folder", "LiteralPath"), ("copy-file", "Destination"), ("zip-files", "DestinationPath"),
    ];

    private static IEnumerable<string> Outputs(Step step) =>
        step.Enabled ? OutputFields.Where(o => o.Type == step.Type && o.Type != "dismount-wim").Select(o => step.Get(o.Field)) : [];

    /// <summary>A value that is a path into the package as a whole, such as $($adtSession.DirFiles)\Drivers.</summary>
    private static (PackageFolder Folder, string Path)? Reference(string value)
    {
        var text = value.Trim().Trim('"');
        return FolderPath().Match(text) is { Success: true, Index: 0 } match && !match.Groups["path"].Value.Contains('$')
            ? (FolderOf(match), Normal(match.Groups["path"].Value).TrimEnd('\\'))
            : null;
    }

    private static PackageFolder FolderOf(Match match) =>
        match.Groups["folder"].Value.Equals("DirFiles", StringComparison.OrdinalIgnoreCase) ? PackageFolder.Files : PackageFolder.SupportFiles;

    private static bool IsBareName(string name) => name.Length > 0 && !name.Contains('$') && !name.Contains('%') && !Path.IsPathRooted(name);

    private static string Normal(string path) => path.Trim().Replace('/', '\\');

    private static StepProblem Missing(MissingFile file) =>
        new($"Needs {file.Path}, which isn't in this package's {(file.Folder == PackageFolder.Files ? "Files" : "SupportFiles")} folder.", File: file);

    private static IEnumerable<StepProblem> Account(PackageProject project, Step step)
    {
        if (project.RemediationOnly)
        {
            yield break;
        }

        if (InstallsAsUser(project) && step.Type is not ("firewall-set" or "firewall-remove") && StepEffects.NeedsAdministrator(step))
        {
            yield return new("Needs administrator rights. This package installs as the signed-in user, who may not have them.");
        }
        else if (!InstallsAsUser(project) && StepEffects.UsesCurrentUser(step))
        {
            yield return new("Writes to HKEY_CURRENT_USER. This package installs as System, so the value goes to the SYSTEM account and not to people.");
        }
    }

    private static bool InstallsAsUser(PackageProject project) => string.Equals(project.Intune.InstallExperience?.Trim(), "user", StringComparison.OrdinalIgnoreCase);

    /// <param name="isStart">The text goes on after the path, as in arguments, so a file's name only has to start it.</param>
    private static bool Has(PackageProject project, PackageFolder folder, string path, bool isStart = false)
    {
        if (path.Contains('*') || path.Contains('?'))
        {
            var parent = path[..(path.LastIndexOf('\\') + 1)];
            return project.Files.Any(f => f.Folder == folder && (parent.Length == 0 || Starts(f.RelativeTarget + "\\", parent) || Starts(parent, f.RelativeTarget + "\\")));
        }

        return project.Files.Any(f =>
        {
            var target = f.RelativeTarget;
            if (f.Folder != folder)
            {
                return false;
            }

            if (path.Equals(target, StringComparison.OrdinalIgnoreCase)
                || Starts(target, path.TrimEnd('\\') + "\\")
                || (isStart && Starts(path, target) && !IsNameCharacter(path[target.Length]) && path[target.Length] != '\\'))
            {
                return true;
            }

            if (isStart || !f.IsDirectory || !Starts(path, target + "\\"))
            {
                return false;
            }

            // Look inside an added folder when it can be read. A folder on a drive that's away gets the benefit of the doubt.
            var source = project.ResolvePath(f.SourcePath);
            var subPath = path[(target.Length + 1)..];
            return HasValidRelativeSegments(subPath)
                && (!Directory.Exists(source) || ExistsInsideDirectory(source, subPath));
        });
    }

    private static bool HasValidRelativeSegments(string relativePath)
    {
        if (relativePath.Contains(':'))
        {
            return false;
        }

        var invalid = Path.GetInvalidFileNameChars();
        foreach (var part in relativePath.Split('\\'))
        {
            if (part.Length == 0 || part.Trim() is "." or ".." || part.IndexOfAny(invalid) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool ExistsInsideDirectory(string rootDir, string relativePath)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDir)) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(rootDir, relativePath));
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && (File.Exists(full) || Directory.Exists(full));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool Starts(string text, string start) => text.StartsWith(start, StringComparison.OrdinalIgnoreCase);

    private static bool IsNameCharacter(char c) => char.IsLetterOrDigit(c) || c is '.' or '_' or '-';

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>The "Install › Before: " in front of a problem, which the dialog already shows.</summary>
    [GeneratedRegex(@"\A\w+ › \w+: ")]
    private static partial Regex Place();

    [GeneratedRegex(@"\$(?:\(\$adtSession\.(?<folder>DirFiles|DirSupportFiles)\)|adtSession\.(?<folder>DirFiles|DirSupportFiles))[\\/](?<path>[^\r\n]*)", RegexOptions.IgnoreCase)]
    private static partial Regex FolderPath();

    [GeneratedRegex(@"\A[^""'`;|<>]*?\.\w{1,6}(?=[\s""'`;|<>),]|\z)")]
    private static partial Regex FileName();

    [GeneratedRegex(@"[\s""'`;|<>),]")]
    private static partial Regex EndOfName();
}
