namespace Packwright.Core.Catalog;

public enum FieldKind
{
    /// <summary>Single-line text, emitted as a quoted string.</summary>
    Text,

    /// <summary>Multi-line text, emitted as a quoted string with `n line breaks.</summary>
    MultiLine,

    /// <summary>PowerShell code, emitted verbatim (script blocks or whole statements).</summary>
    Code,

    /// <summary>Switch parameter, emitted only when true.</summary>
    Switch,

    /// <summary>Whole number.</summary>
    Integer,

    /// <summary>Decimal number.</summary>
    Number,

    /// <summary>One value from a fixed list.</summary>
    Choice,

    /// <summary>One string per line, emitted as a string array.</summary>
    List,

    /// <summary>Comma separated whole numbers (exit codes).</summary>
    IntList,

    /// <summary>Comma separated values emitted as strings (for example IgnoreExitCodes, which also accepts *).</summary>
    CsvStrings,

    /// <summary>A GUID such as an MSI product code.</summary>
    Guid,

    /// <summary>A file that ships in the package Files folder.</summary>
    PackageFile,

    /// <summary>A path on the target device. Toolkit variables such as $envProgramFiles are allowed.</summary>
    Path,

    /// <summary>A registry key path such as HKLM:\SOFTWARE\Vendor.</summary>
    RegistryPath,

    /// <summary>Number of seconds, emitted as a TimeSpan.</summary>
    Seconds,

    /// <summary>Number of minutes, emitted as a TimeSpan.</summary>
    Minutes,
}

/// <summary>Describes one input of a step. Most fields map one-to-one to a PSADT parameter.</summary>
public sealed class FieldDefinition
{
    public required string Name { get; init; }

    public required string Label { get; init; }

    public FieldKind Kind { get; init; } = FieldKind.Text;

    /// <summary>The PowerShell parameter name. Null means the field is used by a custom emitter only.</summary>
    public string? Parameter { get; init; }

    public bool Required { get; init; }

    /// <summary>Hidden under "More options" until the user expands them.</summary>
    public bool Advanced { get; init; }

    public string Help { get; init; } = string.Empty;

    public string Placeholder { get; init; } = string.Empty;

    public string DefaultValue { get; init; } = string.Empty;

    /// <summary>
    /// For a switch: keep "false" when someone turns it off, instead of no value. A step from an earlier release has no
    /// value, and only that one gets a suggestion to turn it on.
    /// </summary>
    public bool RemembersOff { get; init; }

    public IReadOnlyList<string> Choices { get; init; } = [];

    /// <summary>File extensions offered by the package-file picker (for example ".msi").</summary>
    public IReadOnlyList<string> FileExtensions { get; init; } = [];

    /// <summary>Only show this field when another field has one of the given values.</summary>
    public (string Field, string[] Values)? VisibleWhen { get; init; }

    /// <summary>Minimum PSADT version required for this parameter (for example "4.2"). Null means supported from 4.1.</summary>
    public string? MinToolkitVersion { get; init; }

    public bool IsVisible(Func<string, string> getValue)
    {
        if (VisibleWhen is not { } rule)
        {
            return true;
        }

        var current = getValue(rule.Field);
        return rule.Values.Any(v => string.Equals(v, current, StringComparison.OrdinalIgnoreCase));
    }
}
