using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core.Editing;
using Packwright.Core.Library;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>
/// Helps with the PowerShell in a Custom PowerShell step: what can go in at the caret, and mistakes while someone types.
/// Scripts are read in the background, and results for text that has changed since are dropped. Nothing is ever run.
/// </summary>
public sealed partial class ScriptEditorViewModel : ObservableObject
{
    /// <summary>More mistakes than this only say that there are more. One missing bracket can cause a lot of them.</summary>
    internal const int MaxProblems = 20;

    /// <summary>How long typing has to pause before the script is checked again.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(300);

    private readonly FlowPageViewModel _page;
    private readonly FieldViewModel _field;
    private CancellationTokenSource? _suggesting;
    private CancellationTokenSource? _checking;
    private CommandSource? _source;
    private Task<ScriptCommands>? _commands;
    private SuggestionList? _list;
    private bool _wasAsked;
    private bool _isActive;
    private string _script = string.Empty;
    private (int Start, int Length) _selection;
    private string _checked = string.Empty;

    internal ScriptEditorViewModel(FlowPageViewModel page, FieldViewModel field)
    {
        _page = page;
        _field = field;
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Announcement))]
    public partial IReadOnlyList<SuggestionViewModel> Suggestions { get; private set; } = [];

    /// <summary>The suggestion that Enter or Tab puts in, or null.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Announcement))]
    public partial SuggestionViewModel? Selected { get; private set; }

    [ObservableProperty] public partial bool IsOpen { get; private set; }

    /// <summary>Why the list someone asked for is empty.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMessage), nameof(Announcement))]
    public partial string Message { get; private set; } = string.Empty;

    public bool HasMessage => Message.Length > 0;

    /// <summary>What a screen reader says about the list, because the keyboard stays in the script.</summary>
    public string Announcement => HasMessage ? Message
        : Selected is { } selected ? selected.Name
        : Suggestions.Count == 1 ? $"1 suggestion: {Suggestions[0].Name}"
        : $"{Suggestions.Count} suggestions";

    /// <summary>Where the word at the caret starts, for placing the list.</summary>
    public int Anchor => _list?.Start ?? _selection.Start;

    /// <summary>Mistakes in the script, the first <see cref="MaxProblems"/> of them.</summary>
    public ObservableCollection<ScriptMistakeViewModel> Problems { get; } = [];

    public bool HasProblems => Problems.Count > 0;

    /// <summary>Says that the script was checked and with which commands, or how many more mistakes there are.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string Status { get; private set; } = string.Empty;

    public bool HasStatus => Status.Length > 0;

    /// <summary>Finishes when the check that's on its way has.</summary>
    internal Task Checking { get; private set; } = Task.CompletedTask;

    /// <summary>Checks a script in tests that need to see or hold up what happens.</summary>
    internal Func<ScriptCommands, string, CancellationToken, IReadOnlyList<ScriptProblem>> Check { get; set; } = (commands, script, ct) => commands.Check(script, ct);

    /// <summary>The editor is on screen with this text.</summary>
    public void Start(string script)
    {
        script ??= string.Empty;
        _isActive = true;
        _script = script;
        StartCheck(script, TimeSpan.Zero, reload: true);
    }

    /// <summary>The editor is gone.</summary>
    public void Stop()
    {
        _isActive = false;
        Close();
        Cancel(ref _checking);
    }

    /// <summary>Lists everything that can go in at the caret or in place of the selection.</summary>
    public Task SuggestAsync(string script, int start, int length)
    {
        script ??= string.Empty;
        start = Math.Clamp(start, 0, script.Length);
        length = Math.Clamp(length, 0, script.Length - start);
        _page.Main.Snippets.Refresh();
        return SuggestAsync(script, start, length, wasAsked: true);
    }

    /// <summary>Follows what's typed. An open list gets narrower, and one opens for the start of a toolkit command, parameter or snippet prefix.</summary>
    public Task FollowAsync(string script, int caret)
    {
        script ??= string.Empty;
        caret = Math.Clamp(caret, 0, script.Length);
        var before = _script;
        if (script == before)
        {
            return Task.CompletedTask;
        }

        _script = script;
        if (_list?.Follow(script, caret) is { } next)
        {
            Show(next, (caret, 0));
            return Task.CompletedTask;
        }

        // Someone who asked and types on in the same word still wants the list. Anywhere else, it would only get in the way.
        var isTyped = WasTyped(before, script, caret, out var typed);
        var isStillAsked = _suggesting is not null && _wasAsked && isTyped && typed.All(ScriptSuggestions.IsWordCharacter);
        Close();
        return isStillAsked ? SuggestAsync(script, caret, 0, wasAsked: true)
            : isTyped && ScriptSuggestions.MayStartHere(script, caret) ? SuggestAsync(script, caret, 0, wasAsked: false)
            : Task.CompletedTask;
    }

    /// <summary>Closes the list when the caret moves away. A caret that moves because of typing is followed instead.</summary>
    public void MoveCaret(string script, int start, int length)
    {
        script ??= string.Empty;
        start = Math.Clamp(start, 0, script.Length);
        length = Math.Clamp(length, 0, script.Length - start);
        if ((IsOpen || _suggesting is not null) && script == _script && (start, length) != _selection)
        {
            Close();
        }
    }

    /// <summary>Selects another suggestion, some places further down or up the list.</summary>
    public void Move(int by)
    {
        if (Suggestions.Count > 0)
        {
            var index = Selected is null ? (by > 0 ? 0 : Suggestions.Count - 1) : Suggestions.ToList().IndexOf(Selected) + by;
            Selected = Suggestions[Math.Clamp(index, 0, Suggestions.Count - 1)];
        }
    }

    /// <summary>
    /// The change that puts in a suggestion, the selected one unless another is given. The editor makes the change, so Undo
    /// works. Returns null when nothing is selected or the script has changed too much.
    /// </summary>
    public SnippetEdit? Accept(string script, int start, int length, SuggestionViewModel? suggestion = null)
    {
        script ??= string.Empty;
        start = Math.Clamp(start, 0, script.Length);
        length = Math.Clamp(length, 0, script.Length - start);

        // Something typed just before Enter may not have been followed yet.
        if (_list is not null && (script != _script || (start, length) != _selection))
        {
            _script = script;
            if (length == 0 && _list.Follow(script, start) is { } next)
            {
                Show(next, (start, length));
            }
            else
            {
                Close();
            }
        }

        var chosen = suggestion ?? Selected;
        var edit = chosen is null || _list?.Matches.Contains(chosen.Suggestion) != true ? null : _list.Edit(chosen.Suggestion, newLine: "\r");
        Close();
        _script = edit?.ApplyTo(script) ?? script;
        return edit;
    }

    public void Close()
    {
        var previousAnchor = Anchor;
        Cancel(ref _suggesting);
        _list = null;
        IsOpen = false;
        Selected = null;
        Suggestions = [];
        Message = string.Empty;
        if (Anchor != previousAnchor)
        {
            OnPropertyChanged(nameof(Anchor));
        }
    }

    /// <summary>Lets someone choose from all snippets. Returns the change to make, or null when cancelled.</summary>
    public Task<SnippetEdit?> PickSnippetAsync(string script, int start, int length)
    {
        script ??= string.Empty;
        start = Math.Clamp(start, 0, script.Length);
        length = Math.Clamp(length, 0, script.Length - start);
        Close();
        return _page.PickSnippetAsync(script, start, length);
    }

    public Task SaveSnippetAsync(string script, int start, int length)
    {
        script ??= string.Empty;
        start = Math.Clamp(start, 0, script.Length);
        length = Math.Clamp(length, 0, script.Length - start);
        Close();
        return _page.SaveSnippetAsync(script, start, length);
    }

    /// <summary>The script changed, in the editor or somewhere else.</summary>
    internal void OnScriptChanged()
    {
        if (_isActive && _field.Value != _checked)
        {
            StartCheck(_field.Value, Pause, reload: false);
        }
    }

    /// <summary>The project or a setting changed. Another toolkit or extension means other commands.</summary>
    internal void Refresh()
    {
        if (_isActive && _source is not null && _source != Source())
        {
            Close();
            StartCheck(_field.Value, TimeSpan.Zero, reload: false);
        }
    }

    private async Task SuggestAsync(string script, int start, int length, bool wasAsked)
    {
        Close();
        var previousAnchor = Anchor;
        var stop = _suggesting = new CancellationTokenSource();
        _wasAsked = wasAsked;
        _script = script;
        _selection = (start, length);
        if (Anchor != previousAnchor)
        {
            OnPropertyChanged(nameof(Anchor));
        }

        var snippets = _page.Main.Snippets.ToSuggestions();
        var commands = LoadCommands(reload: false);
        try
        {
            var list = await Task.Run(async () => ScriptSuggestions.At(script, start, length, await commands, snippets, whileTyping: !wasAsked, stop.Token), stop.Token);
            if (stop.IsCancellationRequested || _suggesting != stop)
            {
                return;
            }

            if (list is { Matches.Count: > 0 })
            {
                Show(list, (start, length));
            }
            else if (wasAsked)
            {
                Message = list is null ? "Nothing to suggest here. Put the caret where a command or a parameter goes." : $"Nothing matches \"{list.Typed}\".";
                IsOpen = true;
            }
        }
        catch (OperationCanceledException)
        {
            // Something else was typed or asked for in the meantime.
        }
        catch (Exception)
        {
            // Suggestion loading is best-effort and must not fault fire-and-forget callers.
        }
        finally
        {
            if (_suggesting == stop)
            {
                _suggesting = null;
            }

            stop.Dispose();
        }
    }

    private void Show(SuggestionList list, (int Start, int Length) selection)
    {
        var previousAnchor = Anchor;
        _list = list;
        _selection = selection;
        if (Anchor != previousAnchor)
        {
            OnPropertyChanged(nameof(Anchor));
        }

        Suggestions = [.. list.Matches.Select(s => new SuggestionViewModel(s))];
        Selected = list.Best is { } best ? Suggestions.First(s => s.Suggestion == best) : null;
        IsOpen = true;
    }

    private void StartCheck(string script, TimeSpan pause, bool reload)
    {
        Cancel(ref _checking);
        var stop = _checking = new CancellationTokenSource();
        Checking = CheckAsync(script, pause, LoadCommands(reload), stop);
    }

    private async Task CheckAsync(string script, TimeSpan pause, Task<ScriptCommands> loading, CancellationTokenSource stop)
    {
        // A text box has one character between lines, so positions have to be counted that way too.
        _checked = script;
        var text = script.Replace("\r\n", "\r", StringComparison.Ordinal);
        try
        {
            await Task.Delay(pause, stop.Token);
            var commands = await loading;
            var found = await Task.Run(() => Check(commands, text, stop.Token), stop.Token);
            if (!_isActive || stop.IsCancellationRequested || _checking != stop)
            {
                return;
            }

            ShowProblems([.. found.Take(MaxProblems)], commands, text);
            Status = found.Count > MaxProblems ? $"And {found.Count - MaxProblems} more."
                : found.Count > 0 || string.IsNullOrWhiteSpace(text) ? string.Empty
                : $"No mistakes found. Checked with the commands of PSAppDeployToolkit {commands.Catalog.ToolkitVersion}.";
        }
        catch (OperationCanceledException)
        {
            // Newer text is on its way.
        }
        catch (Exception ex)
        {
            if (!_isActive || stop.IsCancellationRequested || _checking != stop)
            {
                return;
            }

            // What was found in older text would be wrong now.
            ShowProblems([], null, text);
            Status = $"The script couldn't be checked: {ex.Message}";
        }
        finally
        {
            if (_checking == stop)
            {
                _checking = null;
            }

            stop.Dispose();
        }
    }

    /// <summary>Changes the rows that are there rather than replacing them, so the one with the keyboard focus keeps it.</summary>
    private void ShowProblems(IReadOnlyList<ScriptProblem> found, ScriptCommands? commands, string script)
    {
        while (Problems.Count > found.Count)
        {
            Problems.RemoveAt(Problems.Count - 1);
        }

        for (var i = 0; i < found.Count; i++)
        {
            if (i == Problems.Count)
            {
                Problems.Add(new ScriptMistakeViewModel());
            }

            Problems[i].Show(found[i], commands?.IsWarning(found[i]) == true, script);
        }

        OnPropertyChanged(nameof(HasProblems));
    }

    private CommandSource Source() =>
        _page.Session.CommandSource with { Functions = string.Join('\n', ScriptAnalyzer.FunctionsBefore(_page.Session.Project, _field.Step).Order(StringComparer.OrdinalIgnoreCase)) };

    /// <summary>Reads the commands once for each toolkit and set of extensions, and again when the editor opens.</summary>
    private Task<ScriptCommands> LoadCommands(bool reload)
    {
        var source = Source();
        if (reload || _commands is not { IsFaulted: false } || source != _source)
        {
            _source = source;
            _commands = Task.Run(source.Load);
        }

        return _commands;
    }

    /// <summary>True when the script only grew by the character or two before the caret, unlike after Undo or a paste.</summary>
    private static bool WasTyped(string before, string after, int caret, out string typed)
    {
        // WinUI multiline TextBox converts \r\n and \n to \r, while a freshly loaded or converted script may still hold \n.
        if (before.Contains('\n') && !after.Contains('\n') && after.Contains('\r'))
        {
            before = before.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r');
        }

        var added = after.Length - before.Length;
        typed = added > 0 && caret >= added && caret <= after.Length ? after[(caret - added)..caret] : string.Empty;
        return typed.Length is 1 or 2
            && after.AsSpan(0, caret - added).SequenceEqual(before.AsSpan(0, caret - added))
            && after.AsSpan(caret).SequenceEqual(before.AsSpan(caret - added));
    }

    private static void Cancel(ref CancellationTokenSource? running)
    {
        var cts = running;
        running = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}

/// <summary>A row in the list of suggestions.</summary>
public sealed class SuggestionViewModel(Suggestion suggestion)
{
    public Suggestion Suggestion { get; } = suggestion;

    public string Label => Suggestion.Label;

    public string Detail => Suggestion.Detail;

    public bool IsCode => Suggestion.Kind != SuggestionKind.Snippet;

    public string Icon => Suggestion.Kind switch
    {
        SuggestionKind.Snippet => "scroll-text",
        SuggestionKind.Command => "code",
        SuggestionKind.Parameter => "sliders-horizontal",
        _ => "list-checks",
    };

    /// <summary>Read out for the row.</summary>
    public string Name => Detail.Length == 0 ? Label : $"{Label}, {Detail}";

    public override string ToString() => Name;
}

/// <summary>A row for a mistake in the script of a step, and what to select to show it.</summary>
public sealed partial class ScriptMistakeViewModel : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Name))]
    public partial string Text { get; private set; } = string.Empty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Name), nameof(Icon), nameof(Tone))]
    public partial bool IsWarning { get; private set; }

    public int Start { get; private set; }

    /// <summary>Nothing is selected when it covers several lines, because the next key would replace them all.</summary>
    public int Length { get; private set; }

    public string Icon => IsWarning ? "triangle-alert" : "circle-x";

    public string Tone => IsWarning ? "Warning" : "Error";

    /// <summary>Read out for the button that goes to it.</summary>
    public string Name => $"{(IsWarning ? "Warning" : "Mistake")}, {Text}";

    internal void Show(ScriptProblem problem, bool isWarning, string script)
    {
        Text = $"Line {problem.Line}: {problem.Message}";
        IsWarning = isWarning;
        var start = Math.Clamp(problem.Start, 0, script.Length);
        var length = Math.Clamp(problem.Length, 0, script.Length - start);
        Start = start;
        Length = script.AsSpan(start, length).IndexOfAny('\r', '\n') < 0 ? length : 0;
    }
}
/// <summary>Where the commands come from that a step's PowerShell can use. Two that are equal have the same commands.</summary>
internal sealed record CommandSource(string? ToolkitPath, string Extensions, string? ProjectDirectory, string? LibraryRoot)
{
    /// <summary>The functions that the steps before this one define.</summary>
    public string Functions { get; init; } = string.Empty;

    /// <summary>Which extension folders currently resolve on disk, so adding or removing a shared extension refreshes cached commands.</summary>
    public string ResolvedExtensions { get; init; } = string.Empty;

    public ScriptCommands Load() =>
        ScriptCommands.Load(ToolkitPath, Extensions.Split('\n'), ProjectDirectory, LibraryRoot, Functions.Split('\n', StringSplitOptions.RemoveEmptyEntries));
}
