using Avalonia.Controls;
using Avalonia.Styling;
using AvaloniaEdit.TextMate;
using Packwright.App.ViewModels;
using TextMateSharp.Grammars;

namespace Packwright.App.Views;

public sealed partial class ScriptView : UserControl
{
    private readonly RegistryOptions _registry;
    private readonly TextMate.Installation _textMate;
    private ScriptPageViewModel? _vm;

    public ScriptView()
    {
        InitializeComponent();
        _registry = new RegistryOptions(ThemeName.LightPlus);
        _textMate = Editor.InstallTextMate(_registry);
        _textMate.SetGrammar(_registry.GetScopeByLanguageId(_registry.GetLanguageByExtension(".ps1").Id));
        ApplyTheme();
        ActualThemeVariantChanged += (_, _) => ApplyTheme();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null)
            {
                _vm.LineRequested -= OnLineRequested;
            }

            _vm = DataContext as ScriptPageViewModel;
            if (_vm is not null)
            {
                _vm.LineRequested += OnLineRequested;
            }
        };
    }

    private void ApplyTheme()
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        _textMate.SetTheme(_registry.LoadTheme(dark ? ThemeName.DarkPlus : ThemeName.LightPlus));
        Editor.Background = Avalonia.Media.Brushes.Transparent;
    }

    private void OnLineRequested(object? sender, int line)
    {
        if (line < 1 || line > Editor.Document.LineCount)
        {
            return;
        }

        Editor.ScrollTo(line, 1);
        var docLine = Editor.Document.GetLineByNumber(line);
        Editor.Select(docLine.Offset, docLine.Length);
    }
}
