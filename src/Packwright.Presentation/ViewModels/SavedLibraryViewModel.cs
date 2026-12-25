using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Library;
using Packwright.Core.Packaging;

namespace Packwright.App.ViewModels;

/// <summary>What templates, step groups and snippets share: a folder of named items to import, export and tidy up.</summary>
public abstract partial class SavedLibraryViewModel<T> : ObservableObject
    where T : SavedItem
{
    protected SavedLibraryViewModel(MainWindowViewModel main, string folder, SavedFormat<T> format)
    {
        Main = main;
        Library = new SavedLibrary<T>(Path.Combine(main.Settings.StorageFolder, folder), format);
    }

    protected MainWindowViewModel Main { get; }

    internal SavedLibrary<T> Library { get; }

    public IReadOnlyList<T> Items { get; private set; } = [];

    /// <summary>Says which saved files couldn't be read.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMessage))]
    public partial string Message { get; private set; } = string.Empty;

    public bool HasMessage => Message.Length > 0;

    private string Noun => Library.Format.Noun;

    protected abstract FileType FileType { get; }

    /// <summary>What deleting an item means for the packages it was used in.</summary>
    protected abstract string DeleteMessage { get; }

    /// <summary>Shows an item from a file before it's added. Returns it as it should be saved, or null when cancelled.</summary>
    protected abstract Task<T?> ReviewImportAsync(T item);

    protected virtual void OnListed(SavedListing<T> listing)
    {
    }

    protected virtual void OnDeleted(T item)
    {
    }

    /// <summary>Reads the items again. Files that can't be read stay in the folder and are named in <see cref="Message"/>.</summary>
    public void Refresh()
    {
        SavedListing<T> listing;
        try
        {
            listing = Library.List();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = $"Couldn't read the {Noun}s folder: {ex.Message}";
            return;
        }

        Items = listing.Items;
        Message = string.Join("\n", listing.Unreadable.Select(u => $"{Path.GetFileName(u.Path)} can't be used: {u.Reason}"));
        OnListed(listing);
        OnPropertyChanged(nameof(Items));
    }

    [RelayCommand]
    private async Task Import()
    {
        if (await Main.Dialogs.OpenFileAsync($"Choose a {Noun}", FileType) is { } path)
        {
            await ImportAsync(path);
        }
    }

    /// <summary>Shows an item from a file and adds it once it's confirmed. A file that can't be read changes nothing.</summary>
    internal async Task ImportAsync(string path)
    {
        T? item = null;
        if (await TryAsync($"Couldn't import the {Noun}", () => item = Library.ReadExported(path), Path.GetFileName(path))
            && await ReviewImportAsync(item!) is { } reviewed
            && await TryAsync($"Couldn't import the {Noun}", () => Library.Save(reviewed)))
        {
            Main.ShowToast($"Added the {Noun} \"{reviewed.Name}\".");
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
            Main.ShowToast($"Couldn't open the {Noun}s folder: {ex.Message}");
        }
    }

    internal async Task RenameAsync(T item)
    {
        var details = new DetailsDialogViewModel($"Rename {Noun}", Noun, item.Name, item.Description, Items.Where(i => i.Id != item.Id).Select(i => i.Name).ToList());
        if (await Main.Dialogs.ShowAsync(details))
        {
            await TryAsync($"Couldn't rename the {Noun}", () => Library.Rename(item.Id, details.Name, details.Description));
        }
    }

    internal async Task DuplicateAsync(T item)
    {
        T? copy = null;
        if (await TryAsync($"Couldn't duplicate the {Noun}", () => copy = Library.Duplicate(item.Id)))
        {
            Main.ShowToast($"Added \"{copy!.Name}\".");
        }
    }

    internal async Task ExportAsync(T item)
    {
        var extension = Library.Format.Extension;
        var path = await Main.Dialogs.SaveFileAsync($"Export {Noun}", PackageBuilder.SafeFileName(item.Name) + extension, extension.TrimStart('.'), FileType);
        if (path is not null && await TryAsync($"Couldn't export the {Noun}", () => Library.Export(item, path)))
        {
            Main.ShowToast($"Exported \"{item.Name}\".");
        }
    }

    internal async Task DeleteAsync(T item)
    {
        var answer = await Main.Dialogs.AskAsync($"Delete \"{item.Name}\"?", DeleteMessage, "Delete", "Cancel");
        if (answer == 0 && await TryAsync($"Couldn't delete the {Noun}", () =>
        {
            Library.Delete(item.Id);
            OnDeleted(item);
        }))
        {
            Main.ShowToast($"Deleted \"{item.Name}\".");
        }
    }

    /// <summary>Runs a change to the library, says why when it fails, and shows the items as they are now.</summary>
    protected async Task<bool> TryAsync(string title, Action action, string? file = null)
    {
        string error;
        try
        {
            action();
            Refresh();
            return true;
        }
        catch (Exception ex) when (SavedLibrary<T>.IsReadError(ex) || ex is InvalidOperationException or ArgumentException)
        {
            error = file is null ? ex.Message : $"{file}: {ex.Message}";
        }

        Refresh();
        await Main.Dialogs.AskAsync(title, error, "OK");
        return false;
    }
}

/// <summary>The name and description of a saved item.</summary>
public sealed partial class DetailsDialogViewModel : DialogViewModel
{
    private readonly string _noun;
    private readonly IReadOnlyList<string> _taken;

    public DetailsDialogViewModel(string title, string noun, string name, string description, IReadOnlyList<string> taken)
    {
        Title = title;
        _noun = noun;
        _taken = taken;
        ConfirmLabel = "Rename";
        Name = name;
        Description = description;
    }

    public override string Title { get; }

    [ObservableProperty] public partial string Name { get; set; }

    [ObservableProperty] public partial string Description { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProblem))]
    public partial string Problem { get; private set; } = string.Empty;

    public bool HasProblem => Problem.Length > 0;

    partial void OnNameChanged(string value)
    {
        Problem = SavedNames.Problem(value, _taken, _noun) ?? string.Empty;
        CanConfirm = !HasProblem;
    }
}
