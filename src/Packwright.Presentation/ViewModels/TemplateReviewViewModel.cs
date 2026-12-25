using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>What the template dialog is for.</summary>
public enum TemplateReviewMode
{
    /// <summary>Choose what to keep from the open package.</summary>
    Save,

    /// <summary>Look through a template from a file before adding it.</summary>
    Import,

    /// <summary>Change the name and description.</summary>
    Rename,

    /// <summary>See what a template changes.</summary>
    View,
}

/// <summary>What a template preview is compared with.</summary>
/// <param name="Start">A new package before a template is applied.</param>
/// <param name="ToolkitVersion">The toolkit new packages use, or null before one is added.</param>
/// <param name="HasExtension">Says whether an extension is in the shared library.</param>
public sealed record TemplateContext(PackageProject Start, string? ToolkitVersion, Func<string, bool> HasExtension);

/// <summary>Shows exactly what a template holds and changes, before it's saved, imported or used.</summary>
public sealed partial class TemplateReviewViewModel : DialogViewModel
{
    private readonly PackageTemplate _template;
    private readonly IReadOnlyList<PackageTemplate> _others;

    public TemplateReviewViewModel(TemplateReviewMode mode, PackageTemplate template, TemplateContext context, IReadOnlyList<PackageTemplate> saved, PackageProject? source = null)
    {
        Mode = mode;
        _template = template;
        _others = saved.Where(t => t.Id != template.Id).ToList();
        Name = template.Name;
        Description = template.Description;
        Sections = template.Sections.Select(s => new TemplateSectionViewModel(this, template, s, context, source)).ToList();
        Update();
    }

    public TemplateReviewMode Mode { get; }

    public override string Title => Mode switch
    {
        TemplateReviewMode.Save => "Save as template",
        TemplateReviewMode.Import => "Import template",
        TemplateReviewMode.Rename => "Rename template",
        _ => _template.Name,
    };

    public string Intro => Mode switch
    {
        TemplateReviewMode.Save => "Choose what new packages should reuse. The groups you changed in this package are ticked.",
        TemplateReviewMode.Import => "Check what this template changes in a new package before you add it.",
        TemplateReviewMode.Rename => string.Empty,
        _ => string.IsNullOrWhiteSpace(_template.Description) ? "What this template changes in a new package." : _template.Description,
    };

    public bool HasIntro => Intro.Length > 0;

    public bool CanEditDetails => Mode != TemplateReviewMode.View;

    public bool ShowSections => Mode != TemplateReviewMode.Rename;

    public bool CanChooseSections => Mode is TemplateReviewMode.Save or TemplateReviewMode.Import;

    public IReadOnlyList<TemplateSectionViewModel> Sections { get; }

    [ObservableProperty] public partial string Name { get; set; }

    [ObservableProperty] public partial string Description { get; set; }

    /// <summary>What stops the template from being saved, or what saving it replaces.</summary>
    [ObservableProperty] public partial string Notice { get; private set; } = string.Empty;

    [ObservableProperty] public partial bool HasNotice { get; private set; }

    /// <summary>Says which settings in a file weren't recognised.</summary>
    public string UnknownText => _template.Unknown.Count == 0 ? string.Empty
        : $"{PackageWorkflow.Plural(_template.Unknown.Count, "setting")} in this file can't be used and won't be added: {string.Join(", ", _template.Unknown.Take(5))}{(_template.Unknown.Count > 5 ? "…" : string.Empty)}";

    public bool HasUnknown => _template.Unknown.Count > 0;

    /// <summary>The template as it was set up in the dialog.</summary>
    public PackageTemplate Result
    {
        get
        {
            var result = _template.Only(Sections.Where(s => s.IsIncluded).Select(s => s.Section));
            result.Name = SavedNames.Clean(Name);
            result.Description = Description.Trim();
            if (Replaces is { } existing)
            {
                result.Id = existing.Id;
            }

            return result;
        }
    }

    /// <summary>The saved template this one takes the place of. Only saving from a package replaces one.</summary>
    private PackageTemplate? Replaces => Mode == TemplateReviewMode.Save ? _others.FirstOrDefault(t => SavedNames.Same(t.Name, Name)) : null;

    partial void OnNameChanged(string value) => Update();

    internal void Update()
    {
        // Called by the generated Name setter while the constructor is still running.
        if (Sections is null)
        {
            return;
        }

        if (Mode == TemplateReviewMode.View)
        {
            return;
        }

        var replaces = Replaces;
        var problem = SavedNames.Problem(Name, replaces is null ? _others.Select(t => t.Name) : [], "template")
            ?? (Sections.Any(s => s.IsIncluded) ? null : "Choose at least one group of settings.");
        CanConfirm = problem is null;
        ConfirmLabel = Mode switch
        {
            TemplateReviewMode.Import => "Add template",
            TemplateReviewMode.Rename => "Rename",
            _ => replaces is null ? "Save template" : "Replace template",
        };

        // An empty name box says what it needs already.
        Notice = problem is not null
            ? (Name.Trim().Length == 0 ? string.Empty : problem)
            : replaces is null ? string.Empty : $"This replaces your saved template \"{replaces.Name}\". Packages made with it stay as they are.";
        HasNotice = Notice.Length > 0;
    }
}

/// <summary>One group of settings in the template dialog.</summary>
public sealed partial class TemplateSectionViewModel : ObservableObject
{
    private readonly TemplateReviewViewModel _owner;
    private readonly IReadOnlyList<TemplateLineView> _all;
    private readonly IReadOnlyList<TemplateLineView> _changed;

    internal TemplateSectionViewModel(TemplateReviewViewModel owner, PackageTemplate template, TemplateSection section, TemplateContext context, PackageProject? source)
    {
        _owner = owner;
        Section = section;
        var lines = template.Lines(section, context.Start, context.ToolkitVersion);
        _all = lines.Select(l => new TemplateLineView(l, context.ToolkitVersion, marked: l.Changes || l.LeftOut)).ToList();
        _changed = lines.Where(l => l.Changes || l.LeftOut).Select(l => new TemplateLineView(l, context.ToolkitVersion, marked: false)).ToList();
        Summary = section == TemplateSection.InstallAccount ? "Replaces the account each installer suggests"
            : _changed.Count == 0 ? "Same as a new package" : $"{PackageWorkflow.Plural(_changed.Count, "setting")} {(_changed.Count == 1 ? "differs" : "differ")} from a new package";

        var notes = new List<string>();
        if (section == TemplateSection.Extensions)
        {
            var missing = PackageTemplateNames(template).Where(n => !context.HasExtension(n)).ToList();
            if (missing.Count > 0)
            {
                notes.Add($"Not in your extensions library: {string.Join(", ", missing)}. Add {(missing.Count == 1 ? "it" : "them")} under Settings → Extensions & app, or packages that use this template won't build.");
            }
        }

        if (source is not null)
        {
            if (section == TemplateSection.Prompts)
            {
                notes.Add("Message text, the apps to close, the deferral end date and the disk space needed stay with this package.");
            }
            else if (section == TemplateSection.InstallAccount)
            {
                notes.Add("Leave this off to keep the account each installer suggests.");
            }
            else if (section == TemplateSection.Logging && template.Mentioning(source.App.Name) is { Count: > 0 } named)
            {
                notes.Add($"{string.Join(", ", named.Select(s => s.Label))} contains \"{source.App.Name.Trim()}\", so other apps would log there too.");
            }
        }

        Note = string.Join(" ", notes);

        // Offer what was set up on purpose. The install account comes from the installer, so it's never ticked first.
        IsIncluded = !owner.CanChooseSections || owner.Mode == TemplateReviewMode.Import
            || (_changed.Count > 0 && section != TemplateSection.InstallAccount);
    }

    public TemplateSection Section { get; }

    public string Title => PackageTemplate.SectionTitle(Section);

    public string Summary { get; }

    public string Note { get; }

    public bool HasNote => Note.Length > 0;

    public bool CanChoose => _owner.CanChooseSections;

    [ObservableProperty] public partial bool IsIncluded { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Lines), nameof(HasLines), nameof(ToggleLabel))]
    public partial bool ShowsAll { get; set; }

    public IReadOnlyList<TemplateLineView> Lines => ShowsAll ? _all : _changed;

    public bool HasLines => Lines.Count > 0;

    public bool CanToggle => _all.Count > _changed.Count;

    public string ToggleLabel => ShowsAll ? "Show only what differs" : $"Show all {PackageWorkflow.Plural(_all.Count, "setting")}";

    [RelayCommand]
    private void Toggle() => ShowsAll = !ShowsAll;

    partial void OnIsIncludedChanged(bool value) => _owner.Update();

    private static IEnumerable<string> PackageTemplateNames(PackageTemplate template)
    {
        var scratch = new PackageProject();
        template.Only([TemplateSection.Extensions]).ApplyTo(scratch, null);
        return scratch.Toolkit.Extensions;
    }
}

/// <summary>A setting and its value.</summary>
/// <param name="marked">Points the line out in the full list, because it differs from a new package.</param>
public sealed class TemplateLineView(TemplateLine line, string? toolkitVersion, bool marked)
{
    public string Label { get; } = line.Setting.Group.Length == 0 ? line.Setting.Label : $"{line.Setting.Group}: {line.Setting.Label}";

    public string Value { get; } = line.LeftOut ? $"{line.Value} (left out: needs toolkit {line.Setting.MinToolkitVersion}, you use {toolkitVersion})" : line.Value;

    public bool IsMarked { get; } = marked;

    /// <summary>Read out as one phrase.</summary>
    public string Text => IsMarked ? $"{Label}: {Value}, differs from a new package" : $"{Label}: {Value}";
}
