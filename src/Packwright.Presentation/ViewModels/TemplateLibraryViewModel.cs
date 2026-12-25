using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.App.ViewModels;

/// <summary>The saved package templates: managed under Settings, and chosen on Start for the next new package.</summary>
public sealed partial class TemplateLibraryViewModel : SavedLibraryViewModel<PackageTemplate>
{
    private static readonly ChoiceItem NoTemplate = new(string.Empty, "No template");

    private HashSet<Guid> _unreadable = [];
    private Guid? _chosen;

    public TemplateLibraryViewModel(MainWindowViewModel main)
        : base(main, "Templates", new TemplateFormat())
    {
        // Refresh drops the choice again when the default template's file is gone.
        _chosen = Guid.TryParse(main.Settings.DefaultTemplateId, out var id) ? id : null;
        Refresh();
    }

    public ObservableCollection<TemplateRowViewModel> Rows { get; } = [];

    public bool HasTemplates => Rows.Count > 0;
    // ------------------------------------------------------------------ the choice on Start

    public IReadOnlyList<ChoiceItem> Choices { get; private set; } = [NoTemplate];

    /// <summary>The template the next new package starts with. It stays chosen until it's changed or deleted.</summary>
    public ChoiceItem SelectedChoice
    {
        get => Choices.FirstOrDefault(c => c.Value == Key(_chosen)) ?? Choices[0];
        set
        {
            // The list reports an empty selection while its items are replaced.
            if (value is null || value.Value == SelectedChoice.Value)
            {
                return;
            }

            _chosen = Guid.TryParse(value.Value, out var id) ? id : null;
            RaiseChoice();
        }
    }

    public bool HasChoice => SelectedChoice != NoTemplate;

    public bool HasChoices => Choices.Count > 1;

    /// <summary>The default template, including one whose file is there but can't be read, so it's never skipped silently.</summary>
    private Guid? DefaultId => Guid.TryParse(Main.Settings.DefaultTemplateId, out var id) && Exists(id) ? id : null;

    private bool Exists(Guid id) => _unreadable.Contains(id) || Rows.Any(r => r.Template.Id == id);

    /// <summary>The version of the toolkit a new package is built with, or null before one is added.</summary>
    internal string? ToolkitVersion => Main.SettingsPage.DefaultToolkit?.Version;

    /// <summary>
    /// The template chosen on Start, read again now. When it can't be used any more, asks whether to carry on without it.
    /// </summary>
    internal async Task<(bool Proceed, PackageTemplate? Template)> ChosenAsync()
    {
        if (_chosen is not { } id)
        {
            return (true, null);
        }

        var name = SelectedChoice.Display;
        string reason;
        try
        {
            if (Library.Find(id) is { } template)
            {
                return (true, template);
            }

            reason = "It isn't in your templates any more.";
        }
        catch (Exception ex) when (SavedLibrary<PackageTemplate>.IsReadError(ex))
        {
            reason = ex.Message;
        }

        var answer = await Main.Dialogs.AskAsync("Start without the template?", $"Packwright can't use \"{name}\". {reason}", "Start without it", "Cancel");
        Refresh();
        return (answer == 0, null);
    }

    private bool CanPreviewChoice() => Rows.Any(r => r.Template.Id == _chosen);

    [RelayCommand(CanExecute = nameof(CanPreviewChoice))]
    private async Task PreviewChoice()
    {
        if (Rows.FirstOrDefault(r => r.Template.Id == _chosen) is { } row)
        {
            await PreviewAsync(row);
        }
    }

    // ------------------------------------------------------------------ the library

    protected override FileType FileType => FileTypes.Templates;

    protected override string DeleteMessage => "Packages you made with this template keep their settings. The template can't be brought back unless you exported it.";

    protected override void OnListed(SavedListing<PackageTemplate> listing)
    {
        Rows.Clear();
        foreach (var template in listing.Items)
        {
            Rows.Add(new TemplateRowViewModel(template, this));
        }


        _unreadable = listing.Unreadable.Select(u => Guid.ParseExact(Path.GetFileNameWithoutExtension(u.Path), "N")).ToHashSet();
        if (_chosen is { } id && !Exists(id))
        {
            _chosen = DefaultId;
        }

        // A chosen template that can't be read stays chosen, so creating a package asks what to do.
        var choices = listing.Items.Select(t => new ChoiceItem(Key(t.Id), t.Name)).Prepend(NoTemplate).ToList();
        if (_chosen is { } broken && _unreadable.Contains(broken))
        {
            const string suffix = " (can't be read)";
            var name = Choices.FirstOrDefault(c => c.Value == Key(broken))?.Display.Replace(suffix, string.Empty, StringComparison.Ordinal) ?? "Default template";
            choices.Add(new ChoiceItem(Key(broken), name + suffix));
        }

        Choices = choices;

        RefreshDefault();
        OnPropertyChanged(nameof(HasTemplates));
        OnPropertyChanged(nameof(Choices));
        OnPropertyChanged(nameof(HasChoices));
        RaiseChoice();
    }

    /// <summary>Saves the settings of the open package that were chosen in the dialog.</summary>
    internal async Task SaveFromAsync(PackageProject project)
    {
        // Compare the package as it is now, so the preview doesn't change while the dialog is open.
        var template = PackageTemplate.Capture(project);
        Refresh();
        var review = new TemplateReviewViewModel(TemplateReviewMode.Save, template, Context(), Items, project);
        if (await Main.Dialogs.ShowAsync(review))
        {
            var result = review.Result;
            if (await TryAsync("Couldn't save the template", () => Library.Save(result)))
            {
                Main.ShowToast($"Saved the template \"{result.Name}\".");
            }
        }
    }

    protected override async Task<PackageTemplate?> ReviewImportAsync(PackageTemplate item)
    {
        var review = new TemplateReviewViewModel(TemplateReviewMode.Import, item, Context(), Items);
        return await Main.Dialogs.ShowAsync(review) ? review.Result : null;
    }

    protected override void OnDeleted(PackageTemplate item)
    {
        if (Main.Settings.DefaultTemplateId == Key(item.Id))
        {
            Main.Settings.DefaultTemplateId = string.Empty;
            Main.Settings.Save();
        }
    }

    internal async Task PreviewAsync(TemplateRowViewModel row) =>
        await Main.Dialogs.ShowAsync(new TemplateReviewViewModel(TemplateReviewMode.View, row.Template, Context(), Items));

    /// <summary>Makes the template the one Start offers first, or goes back to starting without one.</summary>
    internal void SetDefault(TemplateRowViewModel row, bool isDefault)
    {
        // Start follows the default until something else is chosen there.
        var follows = _chosen == DefaultId;
        Main.Settings.DefaultTemplateId = isDefault ? Key(row.Template.Id) : string.Empty;
        Main.Settings.Save();
        _chosen = follows ? DefaultId : _chosen;
        RefreshDefault();
        RaiseChoice();
    }

    private static string Key(Guid? id) => id?.ToString("N") ?? string.Empty;

    /// <summary>A new package as Settings leaves it, to compare templates with.</summary>
    private TemplateContext Context()
    {
        var start = ProjectFactory.CreateEmpty(Main.Settings.Author, Main.Settings.Company);
        ProjectFactory.ApplyNewPackagePreferences(start);
        Main.Settings.ApplyToNewPackage(start);
        return new TemplateContext(start, ToolkitVersion, name => ExtensionLibrary.ResolvePath(name, null, Main.Extensions.Root) is not null);
    }

    private void RefreshDefault()
    {
        var id = DefaultId;
        foreach (var row in Rows)
        {
            row.IsDefault = row.Template.Id == id;
        }
    }

    private void RaiseChoice()
    {
        OnPropertyChanged(nameof(SelectedChoice));
        OnPropertyChanged(nameof(HasChoice));
        PreviewChoiceCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>A template on the Settings page.</summary>
public sealed partial class TemplateRowViewModel(PackageTemplate template, TemplateLibraryViewModel owner) : ObservableObject
{
    public PackageTemplate Template { get; } = template;

    public string Name => Template.Name;

    public string Description => Template.Description;

    public bool HasDescription => Description.Length > 0;

    public string SectionsText => string.Join(" · ", Template.Sections.Select(PackageTemplate.SectionTitle));

    public string ActionsLabel => $"More actions for {Name}";

    public string PreviewLabel => $"Preview {Name}";

    public string MakeDefaultLabel => $"Make {Name} the default";

    public string ClearDefaultLabel => $"Stop using {Name} as the default";

    [ObservableProperty] public partial bool IsDefault { get; set; }

    [RelayCommand]
    private void MakeDefault() => owner.SetDefault(this, isDefault: true);

    [RelayCommand]
    private void ClearDefault() => owner.SetDefault(this, isDefault: false);

    [RelayCommand]
    private Task Preview() => owner.PreviewAsync(this);

    [RelayCommand]
    private Task Rename() => owner.RenameAsync(Template);

    [RelayCommand]
    private Task Duplicate() => owner.DuplicateAsync(Template);

    [RelayCommand]
    private Task Export() => owner.ExportAsync(Template);

    [RelayCommand]
    private Task Delete() => owner.DeleteAsync(Template);
}
