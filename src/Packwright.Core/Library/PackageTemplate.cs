using System.Text.Json.Nodes;
using Packwright.Core.Models;
using Packwright.Core.Serialization;

namespace Packwright.Core.Library;

/// <summary>One setting of a template as shown to people.</summary>
/// <param name="Changes">Applying the template gives a new package a different value than it would start with. Always true for the install account, which depends on the installer.</param>
/// <param name="LeftOut">The setting would change something, but the toolkit in use is too old for it.</param>
public sealed record TemplateLine(TemplateSetting Setting, string Value, bool Changes, bool LeftOut);

/// <summary>
/// Settings from one package, kept under a name to start other packages with. A template holds copies of the values
/// listed in <see cref="TemplateSetting.All"/> and nothing else, and a package keeps no link to the one it started from.
/// </summary>
public sealed class PackageTemplate : SavedItem
{
    private readonly SortedDictionary<int, object?> _values = [];

    /// <summary>Settings in the file that this version doesn't know, so it left them out.</summary>
    public IReadOnlyList<string> Unknown { get; private init; } = [];

    public IReadOnlyList<TemplateSection> Sections =>
        _values.Keys.Select(i => TemplateSetting.All[i].Section).Distinct().Order().ToList();

    public static string SectionTitle(TemplateSection section) => section switch
    {
        TemplateSection.Prompts => "Prompts and progress",
        TemplateSection.Restart => "Restarts",
        TemplateSection.Branding => "Branding",
        TemplateSection.Language => "Dialog language",
        TemplateSection.Logging => "Logging",
        TemplateSection.FileCopy => "File copy",
        TemplateSection.Extensions => "PowerShell extensions",
        TemplateSection.Signing => "Script signing",
        _ => "Install account",
    };

    /// <summary>Copies the reusable settings of <paramref name="project"/>, or only those in <paramref name="sections"/>.</summary>
    public static PackageTemplate Capture(PackageProject project, IEnumerable<TemplateSection>? sections = null)
    {
        var template = new PackageTemplate();
        var wanted = sections?.ToHashSet();
        for (var i = 0; i < TemplateSetting.All.Count; i++)
        {
            var setting = TemplateSetting.All[i];
            if (wanted?.Contains(setting.Section) != false && setting.TryCapture(project, out var value))
            {
                template._values[i] = value;
            }
        }

        return template;
    }

    /// <summary>A copy with the same ID, name and description that holds only <paramref name="sections"/>.</summary>
    public PackageTemplate Only(IEnumerable<TemplateSection> sections)
    {
        var wanted = sections.ToHashSet();
        var copy = new PackageTemplate { Id = Id, Name = Name, Description = Description };
        foreach (var (i, value) in _values.Where(v => wanted.Contains(TemplateSetting.All[v.Key].Section)))
        {
            copy._values[i] = value;
        }

        return copy;
    }

    /// <summary>
    /// Copies the template's values into a project. Settings the toolkit is too old for would stop the package from
    /// building, so they stay as they are and are returned when they'd have made a difference.
    /// </summary>
    public IReadOnlyList<TemplateSetting> ApplyTo(PackageProject project, string? toolkitVersion)
    {
        var skipped = new List<TemplateSetting>();
        foreach (var (i, value) in _values)
        {
            var setting = TemplateSetting.All[i];
            if (setting.IsSupported(toolkitVersion))
            {
                setting.Apply(project, value);
            }
            else if (!setting.TryCapture(project, out var current) || setting.Describe(current) != setting.Describe(value))
            {
                skipped.Add(setting);
            }
        }

        return skipped;
    }

    /// <summary>
    /// Everything the template holds in a section, compared with <paramref name="start"/>: a new package before the
    /// template is applied.
    /// </summary>
    public IReadOnlyList<TemplateLine> Lines(TemplateSection section, PackageProject start, string? toolkitVersion)
    {
        var applied = ProjectSerializer.Snapshot(start);
        var leftOut = ApplyTo(applied, toolkitVersion);
        return _values
            .Select(v => (Setting: TemplateSetting.All[v.Key], v.Value))
            .Where(v => v.Setting.Section == section)
            .Select(v => new TemplateLine(
                v.Setting,
                v.Setting.Describe(v.Value),
                section == TemplateSection.InstallAccount || v.Setting.Fingerprint(start) != v.Setting.Fingerprint(applied),
                leftOut.Contains(v.Setting)))
            .ToList();
    }

    /// <summary>Folders in the template that hold <paramref name="appName"/>, which other apps would then use too.</summary>
    public IReadOnlyList<TemplateSetting> Mentioning(string? appName)
    {
        var name = (appName ?? string.Empty).Trim();
        return name.Length < 3 ? [] : _values
            .Where(v => TemplateSetting.All[v.Key].Section == TemplateSection.Logging && v.Value is string text
                && text.Contains(name, StringComparison.OrdinalIgnoreCase))
            .Select(v => TemplateSetting.All[v.Key])
            .ToList();
    }

    protected override IEnumerable<string> SearchText => [.. base.SearchText, .. Sections.Select(SectionTitle)];

    internal void Write(JsonObject root)
    {
        var settings = new JsonObject();
        foreach (var section in _values.GroupBy(v => TemplateSetting.All[v.Key].Section))
        {
            var values = new JsonObject();
            foreach (var (i, value) in section)
            {
                values[TemplateSetting.All[i].Key] = TemplateSetting.All[i].ToJson(value);
            }

            settings[SectionKey(section.Key)] = values;
        }

        root["settings"] = settings;
    }

    internal static PackageTemplate Read(JsonObject root)
    {
        if (root["settings"] is not JsonObject settings)
        {
            throw new FormatException("The template has no settings.");
        }

        var unknown = new List<string>();
        var template = new PackageTemplate { Unknown = unknown };
        foreach (var (sectionKey, node) in settings)
        {
            if (Enum.GetValues<TemplateSection>().Where(s => SectionKey(s) == sectionKey).Cast<TemplateSection?>().FirstOrDefault() is not { } section)
            {
                unknown.Add(sectionKey);
                continue;
            }

            if (node is not JsonObject values)
            {
                throw new FormatException($"The template's \"{sectionKey}\" settings aren't valid.");
            }

            foreach (var (key, value) in values)
            {
                var index = Enumerable.Range(0, TemplateSetting.All.Count)
                    .FirstOrDefault(i => TemplateSetting.All[i].Section == section && TemplateSetting.All[i].Key == key, -1);
                if (index < 0)
                {
                    unknown.Add($"{sectionKey}.{key}");
                }
                else
                {
                    template._values[index] = TemplateSetting.All[index].FromJson(value);
                }
            }
        }

        return template._values.Count > 0 ? template : throw new FormatException("The template has no settings Packwright can use.");
    }

    private static string SectionKey(TemplateSection section) => char.ToLowerInvariant(section.ToString()[0]) + section.ToString()[1..];
}

/// <summary>Reads and writes templates as .pwtemplate files.</summary>
public sealed class TemplateFormat : SavedFormat<PackageTemplate>
{
    public const string FileExtension = ".pwtemplate";

    public override string Marker => "packwright-template";

    public override int CurrentVersion => 1;

    public override string Noun => "template";

    public override string Extension => FileExtension;

    protected override void WriteBody(PackageTemplate item, JsonObject root) => item.Write(root);

    protected override PackageTemplate ReadBody(JsonObject root) => PackageTemplate.Read(root);
}
