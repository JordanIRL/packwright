using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Catalog;
using Packwright.Core.Editing;
using Packwright.Core.Library;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>PowerShell saved to put into Custom PowerShell steps, with examples to start from.</summary>
public sealed class SnippetLibraryViewModel : SavedLibraryViewModel<Snippet>
{
    public SnippetLibraryViewModel(MainWindowViewModel main)
        : base(main, "Snippets", new SnippetFormat()) => Refresh();

    protected override FileType FileType => FileTypes.Snippets;

    protected override string DeleteMessage => "Steps that already use this PowerShell keep it. The snippet can't be brought back unless you exported it.";

    /// <summary>People's own snippets and the examples, for the list in the script editor.</summary>
    internal IReadOnlyList<Suggestion> ToSuggestions() =>
        [.. Items.Select(s => Suggestion.ForSnippet(s, isExample: false)), .. SnippetExamples.All.Select(s => Suggestion.ForSnippet(s, isExample: true))];

    /// <summary>True when the word is the whole prefix of a snippet or example.</summary>
    internal bool IsPrefix(string word)
    {
        if (word.Length == 0)
        {
            return false;
        }

        Refresh();
        return Items.Concat(SnippetExamples.All).Any(s => string.Equals(s.Prefix, word, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Lets someone find, look at and choose a snippet, and tidy up their own on the way. Returns null when cancelled.
    /// </summary>
    /// <param name="search">What to search for first.</param>
    internal async Task<Snippet?> PickAsync(string confirmLabel, string search = "")
    {
        Refresh();
        var picker = new SnippetPickerViewModel(this, confirmLabel, search);
        while (!await Main.Dialogs.ShowAsync(picker))
        {
            // Another dialog can't open over this one, so it closes for the action and comes back afterwards.
            if (picker.TakeAction() is not { } action)
            {
                return null;
            }

            await action();
            picker.Refresh();
        }

        return picker.Selected?.Snippet;
    }

    /// <summary>Saves PowerShell as a new snippet. Returns it, or null when cancelled.</summary>
    internal async Task<Snippet?> CreateAsync(string script = "")
    {
        Refresh();
        return await EditAsync("Save as snippet", new Snippet { Script = script });
    }

    internal Task<Snippet?> ChangeAsync(Snippet snippet) => EditAsync("Edit snippet", snippet);

    /// <summary>Makes an example one of the person's own, to change as they like. The example stays as it was.</summary>
    internal async Task<Snippet?> CopyExampleAsync(Snippet example) => await EditAsync("Copy example", new Snippet
    {
        Name = SavedNames.Unique(example.Name, Items.Select(i => i.Name)),
        Description = example.Description,
        Tags = example.Tags,
        Prefix = Snippet.PrefixProblem(example.Prefix, Items) is null ? example.Prefix : string.Empty,
        Script = example.Script,
    });

    protected override async Task<Snippet?> ReviewImportAsync(Snippet item)
    {
        // The prefix may be in use here. Leave it out rather than refuse the file.
        if (Snippet.PrefixProblem(item.Prefix, Items) is not null)
        {
            item.Prefix = string.Empty;
        }

        var editor = new SnippetEditorViewModel("Import snippet", "Add snippet", item, Items, CreateDiagnosis());
        return await Main.Dialogs.ShowAsync(editor) ? editor.Result : null;
    }

    /// <summary>
    /// Finds mistakes in PowerShell by reading it with the commands of the toolkit in use, and those of extensions in the
    /// open package and the shared library. Nothing is run.
    /// </summary>
    internal Func<string, IReadOnlyList<string>> CreateDiagnosis()
    {
        var catalog = PsadtCommandCatalog.ForToolkit(Main.SettingsPage.DefaultToolkit?.Path);
        var project = Main.Session?.Project;
        var folders = (project?.Toolkit.Extensions ?? []).Select(e => ExtensionLibrary.ResolvePath(e, project?.ProjectDirectory, Main.Extensions.Root))
            .Concat(Main.SettingsPage.Extensions.Select(e => e.Extension.Path));
        var commands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                commands.UnionWith(ExtensionLibrary.GetExportedFunctions(folder));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An extension that can't be read only means its commands may be pointed out.
            }
        }

        return script => ScriptAnalyzer.AnalyzeStep(script.ReplaceLineEndings("\n"), catalog, commands).Select(p => $"Line {p.Line}: {p.Message}").Distinct().ToList();
    }

    private async Task<Snippet?> EditAsync(string title, Snippet snippet)
    {
        var editor = new SnippetEditorViewModel(title, "Save snippet", snippet, Items, CreateDiagnosis());
        if (!await Main.Dialogs.ShowAsync(editor))
        {
            return null;
        }

        var result = editor.Result;
        if (!await TryAsync("Couldn't save the snippet", () => Library.Save(result)))
        {
            return null;
        }

        Main.ShowToast($"Saved the snippet \"{result.Name}\".");
        return result;
    }
}

/// <summary>A searchable list of snippets with a preview.</summary>
public sealed partial class SnippetPickerViewModel : DialogViewModel
{
    private readonly SnippetLibraryViewModel _library;
    private Func<Task>? _action;

    internal SnippetPickerViewModel(SnippetLibraryViewModel library, string confirmLabel, string search)
    {
        _library = library;
        ConfirmLabel = confirmLabel;
        SearchText = search;
        Refresh();
    }

    public override string Title => "PowerShell snippets";

    [ObservableProperty] public partial string SearchText { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial IReadOnlyList<SnippetRowViewModel> Rows { get; private set; } = [];

    public bool IsEmpty => Rows.Count == 0;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelection), nameof(IsOwn), nameof(IsExample), nameof(Script), nameof(Details), nameof(HasDetails))]
    [NotifyCanExecuteChangedFor(nameof(EditCommand), nameof(CopyExampleCommand), nameof(DuplicateCommand), nameof(ExportCommand), nameof(DeleteCommand))]
    public partial SnippetRowViewModel? Selected { get; set; }

    public bool HasSelection => Selected is not null;

    public bool IsOwn => Selected is { IsExample: false };

    public bool IsExample => Selected is { IsExample: true };

    public string Script => Selected?.Snippet.Script ?? string.Empty;

    public string Details => Selected?.Snippet is not { } s ? string.Empty
        : string.Join("\n", new[] { s.Description, s.Tags.Count == 0 ? string.Empty : $"Tags: {string.Join(", ", s.Tags)}" }.Where(t => t.Length > 0));

    public bool HasDetails => Details.Length > 0;

    public string Message => _library.Message;

    public bool HasMessage => _library.HasMessage;

    partial void OnSearchTextChanged(string value)
    {
        // Insert puts in the best match for what was typed, not what was selected before.
        Selected = null;
        Refresh();
    }

    partial void OnSelectedChanged(SnippetRowViewModel? value) => CanConfirm = value is not null;

    /// <summary>Lists what matches the search: people's own snippets, then examples, with an exact prefix first.</summary>
    internal void Refresh()
    {
        var selected = Selected?.Snippet.Id;
        var query = SearchText.Trim();
        Rows = _library.Items.Select(s => new SnippetRowViewModel(s, isExample: false))
            .Concat(SnippetExamples.All.Select(s => new SnippetRowViewModel(s, isExample: true)))
            .Where(r => r.Snippet.Matches(query))
            .OrderByDescending(r => query.Length > 0 && string.Equals(r.Snippet.Prefix, query, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Selected = Rows.FirstOrDefault(r => r.Snippet.Id == selected) ?? Rows.FirstOrDefault();
        CanConfirm = Selected is not null;
        OnPropertyChanged(nameof(Message));
        OnPropertyChanged(nameof(HasMessage));
    }

    /// <summary>What was asked for when the dialog closed, once. Null when it was cancelled.</summary>
    internal Func<Task>? TakeAction()
    {
        var action = _action;
        _action = null;
        return action;
    }

    [RelayCommand]
    private void New() => CloseFor(async () => Show(await _library.CreateAsync()));

    [RelayCommand]
    private void Import() => CloseFor(() => _library.ImportCommand.ExecuteAsync(null));

    [RelayCommand(CanExecute = nameof(IsOwn))]
    private void Edit() => WithSelected(async s => Show(await _library.ChangeAsync(s)));

    [RelayCommand(CanExecute = nameof(IsExample))]
    private void CopyExample() => WithSelected(async s => Show(await _library.CopyExampleAsync(s)));

    [RelayCommand(CanExecute = nameof(IsOwn))]
    private void Duplicate() => WithSelected(_library.DuplicateAsync);

    [RelayCommand(CanExecute = nameof(IsOwn))]
    private void Export() => WithSelected(_library.ExportAsync);

    [RelayCommand(CanExecute = nameof(IsOwn))]
    private void Delete() => WithSelected(_library.DeleteAsync);

    private void WithSelected(Func<Snippet, Task> action)
    {
        if (Selected?.Snippet is { } snippet)
        {
            CloseFor(() => action(snippet));
        }
    }

    private void CloseFor(Func<Task> action)
    {
        _action = action;
        RequestClose();
    }

    /// <summary>Selects a snippet that was just saved, clearing a search that would hide it.</summary>
    private void Show(Snippet? saved)
    {
        if (saved is null)
        {
            return;
        }

        if (!saved.Matches(SearchText))
        {
            SearchText = string.Empty;
        }

        Refresh();
        Selected = Rows.FirstOrDefault(r => r.Snippet.Id == saved.Id) ?? Selected;
    }
}

public sealed class SnippetRowViewModel(Snippet snippet, bool isExample)
{
    public Snippet Snippet { get; } = snippet;

    public bool IsExample { get; } = isExample;

    public string Name => Snippet.Name;

    public string Prefix => Snippet.Prefix;

    public bool HasPrefix => Prefix.Length > 0;

    /// <summary>Read out for the row.</summary>
    public string Label => $"{Name}{(HasPrefix ? $", prefix {Prefix}" : string.Empty)}{(IsExample ? ", example" : string.Empty)}";

    public override string ToString() => Label;
}

/// <summary>Sets up a snippet, and points out mistakes in its PowerShell while it's typed.</summary>
public sealed partial class SnippetEditorViewModel : DialogViewModel
{
    private readonly Snippet _snippet;
    private readonly IReadOnlyList<Snippet> _others;
    private readonly Func<string, IReadOnlyList<string>> _diagnose;
    private readonly bool _ready;

    internal SnippetEditorViewModel(string title, string confirmLabel, Snippet snippet, IReadOnlyList<Snippet> saved, Func<string, IReadOnlyList<string>> diagnose)
    {
        Title = title;
        ConfirmLabel = confirmLabel;
        _snippet = snippet;
        _others = saved.Where(s => s.Id != snippet.Id).ToList();
        _diagnose = diagnose;
        Name = snippet.Name;
        Description = snippet.Description;
        Tags = string.Join(", ", snippet.Tags);
        Prefix = snippet.Prefix;
        Script = snippet.Script;
        _ready = true;
        CheckDetails();
        CheckScript();
    }

    public override string Title { get; }

    [ObservableProperty] public partial string Name { get; set; }

    [ObservableProperty] public partial string Description { get; set; }

    [ObservableProperty] public partial string Tags { get; set; }

    [ObservableProperty] public partial string Prefix { get; set; }

    [ObservableProperty] public partial string Script { get; set; }

    /// <summary>What stops the snippet from being saved.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProblem))]
    public partial string Problem { get; private set; } = string.Empty;

    public bool HasProblem => Problem.Length > 0;

    /// <summary>Mistakes in the PowerShell. A snippet can be part of a script, so they don't stop it from being saved.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDiagnostics))]
    public partial string Diagnostics { get; private set; } = string.Empty;

    public bool HasDiagnostics => Diagnostics.Length > 0;

    public Snippet Result => new()
    {
        Id = _snippet.Id,
        Name = SavedNames.Clean(Name),
        Description = Description.Trim(),
        Tags = Snippet.ParseTags(Tags),
        Prefix = Prefix.Trim(),
        Script = SnippetText.Outdent(Script),
    };

    partial void OnNameChanged(string value) => CheckDetails();

    partial void OnPrefixChanged(string value) => CheckDetails();

    partial void OnScriptChanged(string value)
    {
        CheckDetails();
        CheckScript();
    }

    private void CheckDetails()
    {
        if (!_ready)
        {
            return;
        }

        var name = SavedNames.Problem(Name, _others.Select(s => s.Name), "snippet");
        var rest = new SnippetFormat().Problem(Result, _others);
        CanConfirm = name is null && rest is null;

        // Empty boxes say what they need already.
        Problem = (Name.Trim().Length == 0 ? null : name) ?? (Script.Trim().Length == 0 ? null : rest) ?? string.Empty;
    }

    private void CheckScript()
    {
        if (_ready)
        {
            var found = Script.Trim().Length == 0 ? [] : _diagnose(Script);
            Diagnostics = string.Join("\n", found.Take(5)) + (found.Count > 5 ? $"\nand {found.Count - 5} more" : string.Empty);
        }
    }
}
