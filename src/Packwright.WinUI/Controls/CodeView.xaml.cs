using System.Globalization;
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
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(CodeView), new PropertyMetadata(string.Empty, (d, _) => ((CodeView)d).Render()));

    private static readonly Highlighter Light = new(ThemeName.LightPlus);
    private static readonly Highlighter Dark = new(ThemeName.DarkPlus);

    public CodeView()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => Render();
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>Scrolls to a line, counted from 1, and highlights it.</summary>
    public void GoToLine(int line)
    {
        var count = LineNumbers.Text.Count(c => c == '\n') + 1;
        if (line < 1 || line > count)
        {
            return;
        }

        var top = (line - 1) * LineHeight;
        LineHighlight.Height = LineHeight;
        LineHighlight.Margin = new Thickness(0, top, -20, 0);
        LineHighlight.Visibility = Visibility.Visible;
        Scroller.ChangeView(0, Math.Max(0, top - (Scroller.ViewportHeight / 3)), null);
    }

    private void Render()
    {
        var lines = (Text ?? string.Empty).Split('\n');
        LineNumbers.Text = string.Join('\n', Enumerable.Range(1, lines.Length));
        LineHighlight.Visibility = Visibility.Collapsed;

        var highlighter = ActualTheme == ElementTheme.Dark ? Dark : Light;
        var paragraph = new Paragraph();
        IStateStack? state = null;
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                paragraph.Inlines.Add(new LineBreak());
            }

            state = highlighter.AddLine(paragraph, lines[i], state);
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
            Run? last = null;
            var lastStyle = (Foreground: 0, Italic: false);
            foreach (var token in result.Tokens)
            {
                var start = Math.Min(token.StartIndex, line.Length);
                var end = Math.Min(token.EndIndex, line.Length);
                if (end <= start)
                {
                    continue;
                }

                var style = StyleOf(token.Scopes);
                if (last is not null && style == lastStyle)
                {
                    last.Text += line[start..end];
                    continue;
                }

                last = new Run { Text = line[start..end] };
                if (style.Foreground > 0)
                {
                    last.Foreground = BrushFor(style.Foreground);
                }

                if (style.Italic)
                {
                    last.FontStyle = Windows.UI.Text.FontStyle.Italic;
                }

                paragraph.Inlines.Add(last);
                lastStyle = style;
            }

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

        /// <summary>Theme colours are #RRGGBB or #RRGGBBAA.</summary>
        private static Color Parse(string hex)
        {
            var value = uint.Parse(hex.TrimStart('#'), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return hex.Length == 9
                ? Color.FromArgb((byte)value, (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8))
                : Color.FromArgb(0xFF, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
        }
    }
}
