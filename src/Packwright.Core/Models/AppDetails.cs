using System.Text.RegularExpressions;

namespace Packwright.Core.Models;

/// <summary>What Company Portal shows about an app besides its name: a short text and two links. Each can be empty.</summary>
public sealed partial record AppDetails
{
    private const int MaxDescription = 1000;
    private const int MaxLink = 1000;

    /// <summary>Takes only what can be shown as it is, as the texts come from files and lists anyone can write.</summary>
    public AppDetails(string? description = null, string? informationUrl = null, string? privacyUrl = null)
    {
        Description = Paragraph(description);
        InformationUrl = Link(informationUrl);
        PrivacyUrl = Link(privacyUrl);
    }

    public string Description { get; }

    public string InformationUrl { get; }

    public string PrivacyUrl { get; }

    public bool IsEmpty => Description.Length == 0 && InformationUrl.Length == 0 && PrivacyUrl.Length == 0;

    /// <summary>These details, with the gaps filled from others.</summary>
    public AppDetails Or(AppDetails other) => new(
        Description.Length > 0 ? Description : other.Description,
        InformationUrl.Length > 0 ? InformationUrl : other.InformationUrl,
        PrivacyUrl.Length > 0 ? PrivacyUrl : other.PrivacyUrl);

    [GeneratedRegex(@"[\s\p{C}]+")]
    private static partial Regex Gaps();

    /// <summary>One paragraph of plain text, cut after a word when it's very long.</summary>
    private static string Paragraph(string? text)
    {
        var plain = Gaps().Replace(text ?? string.Empty, " ").Trim();
        if (plain.Length <= MaxDescription)
        {
            return plain;
        }

        var end = plain.LastIndexOf(' ', MaxDescription - 1);
        return plain[..(end > 0 ? end : MaxDescription - 1)].TrimEnd(' ', ',', ';', '.') + "…";
    }

    /// <summary>A full web address, or nothing.</summary>
    private static string Link(string? text)
    {
        var link = text?.Trim() ?? string.Empty;
        return link.Length is > 0 and <= MaxLink && !link.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            && Uri.TryCreate(link, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && uri.Host.Contains('.') && uri.UserInfo.Length == 0
            ? link
            : string.Empty;
    }
}
