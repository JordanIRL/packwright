namespace Packwright.Core.Analysis;

/// <summary>Tells whether two publisher names are the same company, which can have changed its name since an earlier release.</summary>
internal static class KnownCompanies
{
    /// <summary>The company's name without its legal form, then its other names in Packwright's list of known installers.</summary>
    public static IReadOnlyList<string> NamesOf(string? company)
    {
        var name = ProjectFactory.CleanVendor(company);
        if (name.Length == 0)
        {
            return [];
        }

        var names = new List<string> { name };
        foreach (var known in KnownInstallers.All)
        {
            var publishers = known.Publishers.Select(ProjectFactory.CleanVendor).ToList();
            if (publishers.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                names.AddRange(publishers.Where(p => !names.Contains(p, StringComparer.OrdinalIgnoreCase)));
            }
        }

        return names;
    }

    /// <summary>True when both are named and are one company. A plug-in's publisher in the list never makes two companies one.</summary>
    public static bool Same(string? a, string? b) =>
        ProjectFactory.CleanVendor(b) is { Length: > 0 } other && NamesOf(a).Contains(other, StringComparer.OrdinalIgnoreCase);
}
