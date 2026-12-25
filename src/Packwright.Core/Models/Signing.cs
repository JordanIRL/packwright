using CommunityToolkit.Mvvm.ComponentModel;

namespace Packwright.Core.Models;

/// <summary>
/// Whether a build signs the PowerShell files it writes, and which certificate in Windows it uses. The certificate, its
/// private key and any password stay in Windows: a project only holds the thumbprint, which is public.
/// </summary>
public partial class SigningSettings : ObservableObject
{
    [ObservableProperty] public partial bool Enabled { get; set; }

    /// <summary>The thumbprint of a code-signing certificate in a personal certificate store on this PC.</summary>
    [ObservableProperty] public partial string Thumbprint { get; set; } = string.Empty;

    /// <summary>The address of a timestamp service. Empty signs without a timestamp.</summary>
    [ObservableProperty] public partial string TimestampServer { get; set; } = string.Empty;

    /// <summary>Extension modules without a signature, which PowerShell loads together with the deployment script.</summary>
    [ObservableProperty] public partial bool Extensions { get; set; } = true;

    /// <summary>The toolkit's config.psd1 and strings.psd1 files.</summary>
    [ObservableProperty] public partial bool SettingsFiles { get; set; }

    /// <summary>The detection script that Intune runs.</summary>
    [ObservableProperty] public partial bool DetectionScript { get; set; } = true;

    /// <summary>Detect.ps1 and Remediate.ps1 of the removal remediation.</summary>
    [ObservableProperty] public partial bool Remediation { get; set; }

    /// <summary>The scripts an administrator runs to add the package and the remediation to Intune.</summary>
    [ObservableProperty] public partial bool PublishScripts { get; set; }

    /// <summary>Certificate Manager copies thumbprints with spaces and invisible marks.</summary>
    public static string CleanThumbprint(string? value) =>
        string.Concat((value ?? string.Empty).Where(char.IsAsciiHexDigit)).ToUpperInvariant();

    public static bool IsThumbprint(string? value) => value is { Length: 40 } && value.All(char.IsAsciiHexDigit);

    /// <summary>Windows PowerShell only accepts timestamp services with a full http:// address.</summary>
    public static bool IsTimestampServer(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp
        && uri.Host.Length > 0 && uri.UserInfo.Length == 0;

    partial void OnThumbprintChanged(string value)
    {
        var clean = CleanThumbprint(value);
        if (!string.Equals(value, clean, StringComparison.Ordinal))
        {
            Thumbprint = clean;
        }
    }

    partial void OnTimestampServerChanged(string value)
    {
        // An address can hold a name and password. Projects and templates are shared, so they never keep one.
        var clean = value?.Trim() ?? string.Empty;
        if (Uri.TryCreate(clean, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0)
        {
            clean = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri.AbsoluteUri;
        }

        if (!string.Equals(value, clean, StringComparison.Ordinal))
        {
            TimestampServer = clean;
        }
    }
}