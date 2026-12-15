using System.Globalization;

namespace Packwright.App.Services;

/// <summary>Reads colours typed as #RGB, #RRGGBB, #AARRGGBB (with or without the #) or as a colour name.</summary>
public static class ColorText
{
    public static bool TryParse(string? text, out byte a, out byte r, out byte g, out byte b)
    {
        a = r = g = b = 0;
        text = (text ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return false;
        }

        var hex = text.StartsWith('#') ? text[1..] : text;
        if (hex.All(Uri.IsHexDigit) && (text.StartsWith('#') ? hex.Length is 3 or 4 or 6 or 8 : hex.Length is 6 or 8))
        {
            if (hex.Length is 3 or 4)
            {
                hex = string.Concat(hex.Select(c => new string(c, 2)));
            }

            var value = uint.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            a = hex.Length == 8 ? (byte)(value >> 24) : (byte)0xFF;
            r = (byte)(value >> 16);
            g = (byte)(value >> 8);
            b = (byte)value;
            return true;
        }

        var named = System.Drawing.Color.FromName(text);
        if (!named.IsKnownColor || named.IsSystemColor)
        {
            return false;
        }

        (a, r, g, b) = (named.A, named.R, named.G, named.B);
        return true;
    }

    /// <summary>The colour as #RRGGBB, or the fallback when the text isn't a colour.</summary>
    public static string ToRgbHex(string? text, string fallback) =>
        TryParse(text, out _, out var r, out var g, out var b) ? $"#{r:X2}{g:X2}{b:X2}" : fallback;
}
