namespace Packwright.Core.Models;

public enum InstallerKind
{
    Unknown,
    Msi,
    Msp,
    Mst,
    Exe,
    Msix,
    Script,
    Archive,
}

public enum InstallerFramework
{
    None,
    WindowsInstaller,
    InnoSetup,
    Nsis,
    InstallShield,
    InstallShieldMsi,
    WixBurn,
    AdvancedInstaller,
    Squirrel,
    WiseInstaller,
    SetupFactory,
    InstallAware,
    SevenZipSfx,
    WinRarSfx,
    ElectronNsis,
    Msix,
    Generic,
}

public enum Confidence
{
    None,
    Low,
    Medium,
    High,
}

/// <summary>Metadata extracted from an installer file.</summary>
public sealed class InstallerAnalysis
{
    public InstallerKind Kind { get; set; }
    public InstallerFramework Framework { get; set; }
    public Confidence Confidence { get; set; }

    public string FileName { get; set; } = string.Empty;
    public long FileSize { get; set; }

    public string ProductName { get; set; } = string.Empty;
    public string ProductVersion { get; set; } = string.Empty;
    public string Manufacturer { get; set; } = string.Empty;
    public string Architecture { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;

    // MSI
    public string ProductCode { get; set; } = string.Empty;
    public string UpgradeCode { get; set; } = string.Empty;
    public string PackageCode { get; set; } = string.Empty;
    public string AllUsers { get; set; } = string.Empty;

    // EXE
    public string FileDescription { get; set; } = string.Empty;
    public string FileVersion { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;

    // MSIX
    public string PackageIdentityName { get; set; } = string.Empty;
    public string PackagePublisher { get; set; } = string.Empty;

    /// <summary>Suggested silent install arguments.</summary>
    public string SilentInstallArgs { get; set; } = string.Empty;

    /// <summary>Suggested silent uninstall arguments (passed to the app's own uninstaller).</summary>
    public string SilentUninstallArgs { get; set; } = string.Empty;

    public List<string> Notes { get; set; } = [];

    /// <summary>Selected MSI Property table values (ALLUSERS, ARPSYSTEMCOMPONENT, ...).</summary>
    public Dictionary<string, string> Properties { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string FrameworkDisplayName => Framework switch
    {
        InstallerFramework.WindowsInstaller => "Windows Installer (MSI)",
        InstallerFramework.InnoSetup => "Inno Setup",
        InstallerFramework.Nsis => "NSIS (Nullsoft)",
        InstallerFramework.InstallShield => "InstallShield",
        InstallerFramework.InstallShieldMsi => "InstallShield (Basic MSI)",
        InstallerFramework.WixBurn => "WiX Burn bundle",
        InstallerFramework.AdvancedInstaller => "Advanced Installer",
        InstallerFramework.Squirrel => "Squirrel",
        InstallerFramework.WiseInstaller => "Wise Installation System",
        InstallerFramework.SetupFactory => "Setup Factory",
        InstallerFramework.InstallAware => "InstallAware",
        InstallerFramework.SevenZipSfx => "7-Zip self-extracting archive",
        InstallerFramework.WinRarSfx => "WinRAR self-extracting archive",
        InstallerFramework.ElectronNsis => "Electron app (NSIS)",
        InstallerFramework.Msix => "MSIX / App Installer package",
        InstallerFramework.Generic => "Executable (framework not recognised)",
        _ => "Not an installer",
    };

    public string BestName => FirstNonEmpty(ProductName, FileDescription, Path.GetFileNameWithoutExtension(FileName));

    public string BestVersion => FirstNonEmpty(ProductVersion, FileVersion);

    public string BestPublisher => FirstNonEmpty(Manufacturer, CompanyName, PackagePublisher);

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;
}
