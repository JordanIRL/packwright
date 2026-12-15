using Microsoft.UI.Xaml.Controls;

namespace Packwright.WinUI.Services;

/// <summary>Segoe Fluent Icons in place of the Lucide icon names the view models use.</summary>
public static class Icons
{
    private static readonly Dictionary<string, int> Codes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["house"] = 0xE80F,
        ["package"] = 0xE7B8,
        ["scan-search"] = 0xE8E5,
        ["sliders-horizontal"] = 0xE9E9,
        ["folder"] = 0xE8B7,
        ["folder-open"] = 0xE838,
        ["download"] = 0xE896,
        ["trash"] = 0xE74D,
        ["wrench"] = 0xE90F,
        ["app-window"] = 0xE737,
        ["search"] = 0xE721,
        ["cloud-upload"] = 0xE753,
        ["hammer"] = 0xEC7A,
        ["file-code"] = 0xE943,
        ["settings"] = 0xE713,
        ["save"] = 0xE74E,
        ["x"] = 0xE711,
        ["copy"] = 0xE8C8,
        ["file-plus"] = 0xE8E5,
        ["file-input"] = 0xE8B5,
        ["circle-check"] = 0xE930,
        ["circle-alert"] = 0xE783,
    };

    /// <summary>The glyph for an icon name, or a page for names without one.</summary>
    public static string Glyph(string name) => ((char)(Codes.TryGetValue(name, out var code) ? code : 0xE8A5)).ToString();

    public static FontIcon Create(string name, double size = 16) => new() { Glyph = Glyph(name), FontSize = size };
}
