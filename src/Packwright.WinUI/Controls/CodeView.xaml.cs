using System.Globalization;
using Microsoft.UI.System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using TextMateSharp.Grammars;
using TextMateSharp.Registry;
using TextMateSharp.Themes;
using Windows.UI;

namespace Packwright.WinUI.Controls;

/// <summary>Read-only PowerShell with line numbers, coloured like Visual Studio Code's Light+ and Dark+ themes.</summary>
public sealed partial class CodeView : UserControl
{
    private const double LineHeight = 19;

    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(CodeView), new PropertyMetadata(string.Empty, (d, _) =>
        {
            var view = (CodeView)d;
            view._pendingLine = 0;
            view.RenderIfLoaded();
        }));

    private static readonly Highlighter Light = new(ThemeName.LightPlus);
    private static readonly Highlighter Dark = new(ThemeName.DarkPlus);

    private ThemeSettings? _themeSettings;
    private bool _isLoaded;
    private string? _renderedText;
    private ElementTheme _renderedTheme = ElementTheme.Default;
    private bool _renderedHighContrast;
    private int _pendingLine;

    public CodeView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _isLoaded = true;
            ListenForHighContrast();
            RenderIfLoaded();
            if (_pendingLine > 0)
            {
                var line = _pendingLine;
                _pendingLine = 0;
                GoToLine(line);
            }
        };
        Unloaded += (_, _) =>
        {
            _isLoaded = false;
            StopListeningForHighContrast();
        };
        ActualThemeChanged += (_, _) => RenderIfLoaded();
    }

    // The settings object has to be kept for as long as its event is wanted. Windows' own AccessibilitySettings event
    // needs a CoreWindow, which this app's window doesn't have.
    private void ListenForHighContrast()
    {
        StopListeningForHighContrast();
        if (XamlRoot?.ContentIslandEnvironment is { } island)
        {
            _themeSettings = ThemeSettings.CreateForWindowId(island.AppWindowId);
            _themeSettings.Changed += OnThemeSettingsChanged;
        }
    }

    private void StopListeningForHighContrast()
    {
        if (_themeSettings is not null)
        {
            _themeSettings.Changed -= OnThemeSettingsChanged;
            _themeSettings = null;
        }
    }

    private void OnThemeSettingsChanged(ThemeSettings sender, object args) =>
        DispatcherQueue.TryEnqueue(RenderIfLoaded);

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>Scrolls to a line, counted from 1, and highlights it.</summary>
    public void GoToLine(int line)
    {
        if (!_isLoaded)
        {
            _pendingLine = line;
            return;
        }

        _pendingLine = 0;
        RenderIfLoaded();
        var count = string.IsNullOrEmpty(LineNumbers.Text) ? 0 : LineNumbers.Text.Count(c => c == '\n') + 1;
        if (line < 1 || line > count)
        {
            return;
        }

        var top = (line - 1) * LineHeight;
        LineHighlight.Height = LineHeight;
        LineHighlight.Margin = new Thickness(0, top, -20, 0);
        LineHighlight.Visibility = Visibility.Visible;
        Scroller.UpdateLayout();
        Scroller.ChangeView(0, Math.Max(0, top - (Scroller.ViewportHeight / 3)), null);
    }

    private void RenderIfLoaded()
    {
        if (!_isLoaded)
        {
            return;
        }

        var text = Text ?? string.Empty;
        var theme = ActualTheme;
        var highContrast = _themeSettings?.HighContrast == true;
        if (string.Equals(text, _renderedText, StringComparison.Ordinal)
            && theme == _renderedTheme
            && highContrast == _renderedHighContrast)
        {
            return;
        }

        _renderedText = text;
        _renderedTheme = theme;
        _renderedHighContrast = highContrast;
        Render(text, theme, highContrast);
    }

    private void Render(string text, ElementTheme theme, bool highContrast)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        LineNumbers.Text = string.Join('\n', Enumerable.Range(1, lines.Length));
        LineHighlight.Visibility = Visibility.Collapsed;

        var paragraph = new Paragraph();
        if (highContrast)
        {
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    paragraph.Inlines.Add(new LineBreak());
                }

                if (lines[i].Length > 0)
                {
                    paragraph.Inlines.Add(new Run { Text = lines[i] });
                }
            }
        }
        else
        {
            var highlighter = theme == ElementTheme.Dark ? Dark : Light;
            IStateStack? state = null;
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    paragraph.Inlines.Add(new LineBreak());
                }

                state = highlighter.AddLine(paragraph, lines[i], state);
            }
        }

        Code.Blocks.Clear();
        Code.Blocks.Add(paragraph);
    }

    /// <summary>A TextMate grammar and theme, shared by every code view.</summary>
    private sealed class Highlighter
    {
        private readonly IGrammar _grammar;
        private readonly Theme _theme;
        private readonly Dictionary<int, Brush> _brushes = [];

        public Highlighter(ThemeName themeName)
        {
            var options = new RegistryOptions(themeName);
            var registry = new Registry(options);
            _grammar = registry.LoadGrammar(options.GetScopeByExtension(".ps1"));
            _theme = registry.GetTheme();
        }

        /// <summary>Adds one line as runs of the same colour and returns the tokenizer state for the next line.</summary>
        public IStateStack AddLine(Paragraph paragraph, string line, IStateStack? state)
        {
            var result = _grammar.TokenizeLine(line, state, TimeSpan.MaxValue);
            var runStart = -1;
            var runEnd = -1;
            var lastStyle = (Foreground: 0, Italic: false);

            void Flush()
            {
                if (runStart < 0 || runEnd <= runStart)
                {
                    return;
                }

                var run = new Run { Text = line[runStart..runEnd] };
                if (lastStyle.Foreground > 0)
                {
                    run.Foreground = BrushFor(lastStyle.Foreground);
                }

                if (lastStyle.Italic)
                {
                    run.FontStyle = Windows.UI.Text.FontStyle.Italic;
                }

                paragraph.Inlines.Add(run);
            }

            foreach (var token in result.Tokens)
            {
                var start = Math.Clamp(token.StartIndex, 0, line.Length);
                var end = Math.Clamp(token.EndIndex, 0, line.Length);
                if (end <= start)
                {
                    continue;
                }

                var style = StyleOf(token.Scopes);
                if (runStart >= 0 && start == runEnd && style == lastStyle)
                {
                    runEnd = end;
                    continue;
                }

                Flush();
                runStart = start;
                runEnd = end;
                lastStyle = style;
            }

            Flush();
            return result.RuleStack;
        }

        private (int Foreground, bool Italic) StyleOf(List<string> scopes)
        {
            var foreground = 0;
            var fontStyle = TextMateSharp.Themes.FontStyle.NotSet;
            foreach (var rule in _theme.Match(scopes))
            {
                if (foreground == 0 && rule.foreground > 0)
                {
                    foreground = rule.foreground;
                }

                if (fontStyle == TextMateSharp.Themes.FontStyle.NotSet && rule.fontStyle > 0)
                {
                    fontStyle = rule.fontStyle;
                }
            }

            return (foreground, fontStyle > 0 && fontStyle.HasFlag(TextMateSharp.Themes.FontStyle.Italic));
        }

        private Brush BrushFor(int colorId)
        {
            if (!_brushes.TryGetValue(colorId, out var brush))
            {
                brush = new SolidColorBrush(Parse(_theme.GetColor(colorId)));
                _brushes[colorId] = brush;
            }

            return brush;
        }

        /// <summary>Theme colours are #RGB, #RGBA, #RRGGBB, or #RRGGBBAA.</summary>
        private static Color Parse(string hex)
        {
            var digits = hex.TrimStart('#');
            if (digits.Length is 3 or 4)
            {
                digits = string.Concat(digits.Select(c => $"{c}{c}"));
            }

            var value = uint.Parse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return digits.Length == 8
                ? Color.FromArgb((byte)value, (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8))
                : Color.FromArgb(0xFF, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
        }
    }
}
