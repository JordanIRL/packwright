using System.Text.RegularExpressions;

namespace Packwright.Core.Tests;

/// <summary>Reads the XAML of the views, as they have no UI tests.</summary>
public sealed partial class ViewBindingTests
{
    /// <summary>
    /// XAML converts a fallback from text while the app runs. It can do that for Visibility, but not for the enums of WinUI's
    /// controls, such as InfoBarSeverity. There it throws, which closes the app as soon as the binding has no value.
    /// </summary>
    [Fact]
    public void FallbacksOfBindingsAreValuesThatXamlCanConvert()
    {
        var views = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Xaml"), "*.xaml", SearchOption.AllDirectories);
        var fallbacks = (
            from view in views
            from match in Fallback().Matches(File.ReadAllText(view))
            select (View: Path.GetFileName(view), Text: match.Value, Value: match.Groups["value"].Value.Trim())).ToList();

        Assert.Contains(fallbacks, f => f.View == "FlowPage.xaml");
        Assert.Empty(fallbacks.Where(f => !Convertible().IsMatch(f.Value)).Select(f => $"{f.View}: {f.Text}"));
    }

    [GeneratedRegex("""(?:FallbackValue|TargetNullValue)=(?<value>'[^']*'|\{x:Null\}|[^,}"]*)""")]
    private static partial Regex Fallback();

    /// <summary>Quoted text, nothing, a number, true or false, or a Visibility.</summary>
    [GeneratedRegex(@"^('.*'|\{x:Null\}|-?\d+(\.\d+)?|True|False|Visible|Collapsed)$")]
    private static partial Regex Convertible();
}
