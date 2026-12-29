using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Packwright.App.ViewModels;
using Packwright.Core.Library;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Packwright.WinUI.Controls;

/// <summary>The text box for a step's own PowerShell, with a list of suggestions at the caret and the mistakes below.</summary>
public sealed partial class ScriptEditor : UserControl
{
    public static readonly DependencyProperty FieldProperty =
        DependencyProperty.Register(nameof(Field), typeof(FieldViewModel), typeof(ScriptEditor), new PropertyMetadata(null, (d, _) => ((ScriptEditor)d).OnFieldChanged()));

    private ScriptEditorViewModel? _editor;
    private ScrollViewer? _scroller;
    private int _editVersion;

    public ScriptEditor()
    {
        InitializeComponent();
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    /// <summary>The field that holds the script. It has an editor.</summary>
    public FieldViewModel Field
    {
        get => (FieldViewModel)GetValue(FieldProperty);
        set => SetValue(FieldProperty, value);
    }

    private void OnFieldChanged()
    {
        if (IsLoaded)
        {
            Detach();
            Attach();
        }
    }

    private void Attach()
    {
        if (_editor is not null || Field is not { Editor: { } editor } field)
        {
            return;
        }

        _editVersion++;
        _editor = editor;
        editor.PropertyChanged += OnEditorChanged;
        editor.Start(field.Value);

        // The list belongs to the caret, so it moves along when the script scrolls.
        _scroller ??= FindScroller(Box);
        if (_scroller is not null)
        {
            _scroller.ViewChanged += OnScriptScrolled;
        }
    }

    private void Detach()
    {
        _editVersion++;
        if (_scroller is not null)
        {
            _scroller.ViewChanged -= OnScriptScrolled;
        }

        if (_editor is not null)
        {
            _editor.Stop();
            _editor.PropertyChanged -= OnEditorChanged;
            _editor = null;
        }

        SuggestionPopup.IsOpen = false;
    }

    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_editor is not { } editor)
        {
            return;
        }

        if (e.PropertyName == nameof(ScriptEditorViewModel.IsOpen))
        {
            SuggestionPopup.IsOpen = editor.IsOpen;
            Place();
            if (editor.IsOpen)
            {
                Announce(editor.Announcement);
            }
        }
        else if (e.PropertyName == nameof(ScriptEditorViewModel.Suggestions))
        {
            SuggestionRows.SelectedItem = editor.Selected;
            if (editor.IsOpen)
            {
                Place();
                if (editor.Selected is null)
                {
                    Announce(editor.Announcement);
                }
            }
        }
        else if (e.PropertyName == nameof(ScriptEditorViewModel.Anchor))
        {
            if (editor.IsOpen)
            {
                Place();
            }
        }
        else if (e.PropertyName == nameof(ScriptEditorViewModel.Selected))
        {
            SuggestionRows.SelectedItem = editor.Selected;
            if (editor.Selected is { } selected)
            {
                SuggestionRows.ScrollIntoView(selected);
                if (editor.IsOpen)
                {
                    Announce(editor.Announcement);
                }
            }
        }
    }

    private void OnSuggest(object sender, RoutedEventArgs e)
    {
        if (_editor is not { } editor)
        {
            return;
        }

        if (editor.IsOpen)
        {
            editor.Close();
            return;
        }

        Box.Focus(FocusState.Programmatic);
        _ = editor.SuggestAsync(Box.Text, Box.SelectionStart, Box.SelectionLength);
    }

    /// <summary>
    /// Follows each key as it's typed. TextChanged and SelectionChanged come some frames later, sometimes after the next keys.
    /// Nothing on screen may change during this event, so the list waits until it's over.
    /// </summary>
    private void OnTextChanging(TextBox sender, TextBoxTextChangingEventArgs e)
    {
        var editor = _editor;
        if (editor is null)
        {
            return;
        }

        var (text, caret, version) = (Box.Text, Box.SelectionStart, _editVersion);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_editor, editor) && _editVersion == version && Box.FocusState != FocusState.Unfocused)
            {
                _ = editor.FollowAsync(text, caret);
            }
        });
    }

    private void OnSelectionChanged(object sender, RoutedEventArgs e) => _editor?.MoveCaret(Box.Text, Box.SelectionStart, Box.SelectionLength);

    private void OnLostFocus(object sender, RoutedEventArgs e) => _editor?.Close();

    /// <summary>While the list is open, these keys are for the list. All others, and these at any other time, are the text box's.</summary>
    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_editor is not { IsOpen: true } editor || IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu))
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Down when editor.Suggestions.Count > 0:
                editor.Move(1);
                break;
            case VirtualKey.Up when editor.Suggestions.Count > 0:
                editor.Move(-1);
                break;
            case VirtualKey.PageDown when editor.Suggestions.Count > 0:
                editor.Move(8);
                break;
            case VirtualKey.PageUp when editor.Suggestions.Count > 0:
                editor.Move(-8);
                break;
            case VirtualKey.Escape:
                editor.Close();
                break;
            case VirtualKey.Enter or VirtualKey.Tab:
                if (editor.Accept(Box.Text, Box.SelectionStart, Box.SelectionLength) is not { } edit)
                {
                    return;
                }

                Apply(edit);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private static bool IsDown(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void OnSuggestionClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SuggestionViewModel suggestion && _editor?.Accept(Box.Text, Box.SelectionStart, Box.SelectionLength, suggestion) is { } edit)
        {
            Apply(edit);
        }
    }

    private async void OnInsertSnippet(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = Box.Text;
            if (_editor is { } editor
                && await editor.PickSnippetAsync(text, Box.SelectionStart, Box.SelectionLength) is { } edit
                && ReferenceEquals(_editor, editor)
                && Box.IsLoaded
                && Box.Text == text)
            {
                Apply(edit);
            }
        }
        catch (Exception)
        {
            // Guard async void against unexpected dialog failures.
        }
    }

    private async void OnSaveSnippet(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_editor is { } editor)
            {
                await editor.SaveSnippetAsync(Box.Text, Box.SelectionStart, Box.SelectionLength);
            }
        }
        catch (Exception)
        {
            // Guard async void against unexpected dialog failures.
        }
    }

    private void OnShowMistake(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScriptMistakeViewModel mistake })
        {
            // The script may have become shorter since it was checked.
            var start = Math.Clamp(mistake.Start, 0, Box.Text.Length);
            Box.Focus(FocusState.Programmatic);
            Box.Select(start, Math.Clamp(mistake.Length, 0, Box.Text.Length - start));
        }
    }

    /// <summary>Replaces only the part that changes, rather than the whole text, which keeps Undo.</summary>
    private void Apply(SnippetEdit edit)
    {
        _editVersion++;
        var start = Math.Clamp(edit.Start, 0, Box.Text.Length);
        var length = Math.Clamp(edit.Length, 0, Box.Text.Length - start);
        Box.Focus(FocusState.Programmatic);
        Box.Select(start, length);
        Box.SelectedText = edit.Text;
        Box.Select(Math.Clamp(edit.Caret, 0, Box.Text.Length), 0);
    }

    private void OnScriptScrolled(object? sender, ScrollViewerViewChangedEventArgs e) => Place();

    private void OnViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args) => Place();

    private void OnSuggestionsSized(object sender, SizeChangedEventArgs e) => Place();

    /// <summary>Puts the list under the word at the caret, or above it when there's more room there.</summary>
    private void Place()
    {
        if (!IsLoaded || !Box.IsLoaded || _editor is not { IsOpen: true } editor || XamlRoot is not { } root)
        {
            return;
        }

        Point origin;
        try
        {
            origin = Box.TransformToVisual(null).TransformPoint(new Point(0, 0));
        }
        catch (ArgumentException)
        {
            return;
        }

        if (origin.Y + Box.ActualHeight < 0 || origin.Y > root.Size.Height)
        {
            editor.Close();
            return;
        }

        // The word can be out of sight: the box grows and scrolls after a key, and people scroll. The list then stays at the
        // edge of the part of the script that shows.
        const double gap = 4;
        var word = CharacterRect(editor.Anchor);
        var top = Math.Max(0, -origin.Y);
        word.Y = Math.Clamp(word.Y, top, Math.Max(top, Math.Min(Box.ActualHeight, root.Size.Height - origin.Y) - word.Height));
        var height = SuggestionCard.ActualHeight > 0 ? SuggestionCard.ActualHeight : SuggestionCard.MaxHeight;
        var below = root.Size.Height - (origin.Y + word.Bottom + gap);
        var above = origin.Y + word.Top - gap;
        var vertical = below >= height || below >= above ? word.Bottom + gap : word.Top - gap - height;
        var horizontal = Math.Max(-origin.X, Math.Min(word.Left - 8, root.Size.Width - origin.X - SuggestionCard.Width - 8));
        if (double.IsFinite(vertical) && double.IsFinite(horizontal))
        {
            SuggestionPopup.VerticalOffset = vertical;
            SuggestionPopup.HorizontalOffset = horizontal;
        }
    }

    private Rect CharacterRect(int index)
    {
        var text = Box.Text;
        index = Math.Clamp(index, 0, text.Length);

        try
        {
            // There's no character at the very end to ask about, except after a line break, where the next line starts.
            var rect = index < text.Length || index == 0 || text[index - 1] is '\r' or '\n'
                ? Box.GetRectFromCharacterIndex(index, false)
                : Box.GetRectFromCharacterIndex(index - 1, true);
            return !rect.IsEmpty && double.IsFinite(rect.X) && double.IsFinite(rect.Y) && double.IsFinite(rect.Width) && double.IsFinite(rect.Height)
                ? rect
                : new Rect(0, 0, 0, 0);
        }
        catch (Exception)
        {
            return new Rect(0, 0, 0, 0);
        }
    }

    /// <summary>The keyboard stays in the script, so a screen reader is told what the list shows.</summary>
    private void Announce(string text) => FrameworkElementAutomationPeer.CreatePeerForElement(Box)?
        .RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, text, "PackwrightSuggestion");

    private static ScrollViewer? FindScroller(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as ScrollViewer ?? FindScroller(child)) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
