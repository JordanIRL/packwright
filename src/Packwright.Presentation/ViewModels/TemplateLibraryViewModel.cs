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
public sealed partial class TemplateLibraryViewModel : ObservableObject
{
    private static readonly ChoiceItem NoTemplate = new(string.Empty, "No template");

    private readonly MainWindowViewModel _main;
    private HashSet<Guid> _unreadable = [];
    private Guid? _chosen;

    public TemplateLibraryViewModel(MainWindowViewModel main)
    {
        _main = main;
        Library = new SavedLibrary<PackageTemplate>(Path.Combine(main.Settings.StorageFolder, "Templates"), new TemplateFormat());

        // Refresh drops the choice again when the default template's file is gone.
        _chosen = Guid.TryParse(main.Settings.DefaultTemplateId, out var id) ? id : null;
        Refresh();
    }

    internal SavedLibrary<PackageTemplate> Library { get; }

    public ObservableCollection<TemplateRowViewModel> Rows { get; } = [];

    public bool HasTemplates => Rows.Count > 0;

    /// <summary>Says which saved files couldn't be read.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMessage))]
    public partial string Message { get; private set; } = string.Empty;

    public bool HasMessage => Message.Length > 0;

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
    private Guid? DefaultId => Guid.TryParse(_main.Settings.DefaultTemplateId, out var id) && Exists(id) ? id : null;

    private bool Exists(Guid id) => _unreadable.Contains(id) || Rows.Any(r => r.Template.Id == id);

    /// <summary>The version of the toolkit a new package is built with, or null before one is added.</summary>
    internal string? ToolkitVersion => _main.SettingsPage.DefaultToolkit?.Version;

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

        var answer = await _main.Dialogs.AskAsync("Start without the template?", $"Packwright can't use \"{name}\". {reason}", "Start without it", "Cancel");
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

    /// <summary>Reads the templates again. Files that can't be read stay in the folder and are named in <see cref="Message"/>.</summary>
    public void Refresh()
    {
        SavedListing<PackageTemplate> listing;
        try
        {
            listing = Library.List();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = $"Couldn't read the templates folder: {ex.Message}";
            return;
        }

        Rows.Clear();
        foreach (var template in listing.Items)
        {
            Rows.Add(new TemplateRowViewModel(template, this));
        }

        Message = listing.Unreadable.Count == 0 ? string.Empty
            : string.Join("\n", listing.Unreadable.Select(u => $"{Path.GetFileName(u.Path)} can't be used: {u.Reason}"));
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
        var review = new TemplateReviewViewModel(TemplateReviewMode.Save, template, Context(), Saved, project);
        if (await _main.Dialogs.ShowAsync(review))
        {
            var result = review.Result;
            if (await TryAsync("Couldn't save the template", () => Library.Save(result)))
            {
                _main.ShowToast($"Saved the template \"{result.Name}\".");
            }
        }
    }

    [RelayCommand]
    private async Task Import()
    {
        if (await _main.Dialogs.OpenFileAsync("Choose a template", FileTypes.Templates) is { } path)
        {
            await ImportAsync(path);
        }
    }

    /// <summary>Shows a template from a file and adds it once it's confirmed. A file that can't be read changes nothing.</summary>
    internal async Task ImportAsync(string path)
    {
        PackageTemplate? template = null;
        if (!await TryAsync("Couldn't import the template", () => template = Library.ReadExported(path), Path.GetFileName(path)))
        {
            return;
        }

        var review = new TemplateReviewViewModel(TemplateReviewMode.Import, template!, Context(), Saved);
        if (await _main.Dialogs.ShowAsync(review))
        {
            var result = review.Result;
            if (await TryAsync("Couldn't import the template", () => Library.Save(result)))
            {
                _main.ShowToast($"Added the template \"{result.Name}\".");
            }
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(Library.Root);
            Shell.OpenFolder(Library.Root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _main.ShowToast($"Couldn't open the templates folder: {ex.Message}");
        }
    }

    internal async Task PreviewAsync(TemplateRowViewModel row) =>
        await _main.Dialogs.ShowAsync(new TemplateReviewViewModel(TemplateReviewMode.View, row.Template, Context(), Saved));

    internal async Task RenameAsync(TemplateRowViewModel row)
    {
        var review = new TemplateReviewViewModel(TemplateReviewMode.Rename, row.Template, Context(), Saved);
        if (await _main.Dialogs.ShowAsync(review))
        {
            await TryAsync("Couldn't rename the template", () => Library.Rename(row.Template.Id, review.Name, review.Description));
        }
    }

    internal async Task DuplicateAsync(TemplateRowViewModel row)
    {
        PackageTemplate? copy = null;
        if (await TryAsync("Couldn't duplicate the template", () => copy = Library.Duplicate(row.Template.Id)))
        {
            _main.ShowToast($"Added \"{copy!.Name}\".");
        }
    }

    internal async Task ExportAsync(TemplateRowViewModel row)
    {
        var path = await _main.Dialogs.SaveFileAsync(
            "Export template",
            PackageBuilder.SafeFileName(row.Name) + TemplateFormat.FileExtension,
            TemplateFormat.FileExtension.TrimStart('.'),
            FileTypes.Templates);
        if (path is not null && await TryAsync("Couldn't export the template", () => Library.Export(row.Template, path)))
        {
            _main.ShowToast($"Exported \"{row.Name}\".");
        }
    }

    internal async Task DeleteAsync(TemplateRowViewModel row)
    {
        var answer = await _main.Dialogs.AskAsync($"Delete \"{row.Name}\"?", "Packages you made with this template keep their settings. The template can't be brought back unless you exported it.", "Delete", "Cancel");
        if (answer != 0 || !await TryAsync("Couldn't delete the template", () => Library.Delete(row.Template.Id)))
        {
            return;
        }

        if (_main.Settings.DefaultTemplateId == Key(row.Template.Id))
        {
            _main.Settings.DefaultTemplateId = string.Empty;
            _main.Settings.Save();
        }

        _main.ShowToast($"Deleted \"{row.Name}\".");
    }

    /// <summary>Makes the template the one Start offers first, or goes back to starting without one.</summary>
    internal void SetDefault(TemplateRowViewModel row, bool isDefault)
    {
        // Start follows the default until something else is chosen there.
        var follows = _chosen == DefaultId;
        _main.Settings.DefaultTemplateId = isDefault ? Key(row.Template.Id) : string.Empty;
        _main.Settings.Save();
        _chosen = follows ? DefaultId : _chosen;
        RefreshDefault();
        RaiseChoice();
    }

    private IReadOnlyList<PackageTemplate> Saved => Rows.Select(r => r.Template).ToList();

    private static string Key(Guid? id) => id?.ToString("N") ?? string.Empty;

    /// <summary>A new package as Settings leaves it, to compare templates with.</summary>
    private TemplateContext Context()
    {
        var start = ProjectFactory.CreateEmpty(_main.Settings.Author, _main.Settings.Company);
        ProjectFactory.ApplyNewPackagePreferences(start);
        _main.Settings.ApplyToNewPackage(start);
        return new TemplateContext(start, ToolkitVersion, name => ExtensionLibrary.ResolvePath(name, null, _main.Extensions.Root) is not null);
    }

    /// <summary>Runs a change to the library, says why when it fails, and shows the templates as they are now.</summary>
    private async Task<bool> TryAsync(string title, Action action, string? file = null)
    {
        string error;
        try
        {
            action();
            Refresh();
            return true;
        }
        catch (Exception ex) when (SavedLibrary<PackageTemplate>.IsReadError(ex) || ex is InvalidOperationException or ArgumentException)
        {
            error = file is null ? ex.Message : $"{file}: {ex.Message}";
        }

        Refresh();
        await _main.Dialogs.AskAsync(title, error, "OK");
        return false;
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
    private Task Rename() => owner.RenameAsync(this);

    [RelayCommand]
    private Task Duplicate() => owner.DuplicateAsync(this);

    [RelayCommand]
    private Task Export() => owner.ExportAsync(this);

    [RelayCommand]
    private Task Delete() => owner.DeleteAsync(this);
}
