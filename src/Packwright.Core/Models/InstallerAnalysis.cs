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
    QtInstaller,
    Install4j,
    InstallAnywhere,
    InstallBuilder,
    SmartInstallMaker,
    ActualInstaller,
    ClickteamInstallCreator,
    CitrixSetup,
    IExpress,
    Generic,
}

/// <summary>Where a set of silent switches came from.</summary>
public enum SwitchSource
{
    /// <summary>The switches the installer's framework always accepts.</summary>
    Framework,

    /// <summary>Switches recorded for this specific app.</summary>
    KnownApp,

    /// <summary>Switches many installers accept. Worth trying when nothing else is known.</summary>
    Common,

    /// <summary>Switches confirmed by a test run in Windows Sandbox.</summary>
    Tested,

    /// <summary>Switches listed for the app in the winget community catalogue.</summary>
    Winget,

    /// <summary>Switches the installer's own text mentions, such as its built-in usage message.</summary>
    InstallerText,

    /// <summary>Switches the installer listed when it was run with /?.</summary>
    InstallerHelp,
}

/// <summary>A set of silent install and uninstall switches, with how sure Packwright is about them.</summary>
public sealed class SwitchCandidate
{
    public string Label { get; set; } = string.Empty;
    public string Install { get; set; } = string.Empty;
    public string Uninstall { get; set; } = string.Empty;
    public Confidence Confidence { get; set; }
    public SwitchSource Source { get; set; }

    /// <summary>Why these switches are suggested.</summary>
    public string Reason { get; set; } = string.Empty;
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

    /// <summary>What in the file identified the installer, in plain words.</summary>
    public List<string> Evidence { get; set; } = [];

    /// <summary>Silent switch sets to try, best first. The first one matches <see cref="SilentInstallArgs"/>.</summary>
    public List<SwitchCandidate> SwitchCandidates { get; set; } = [];

    /// <summary>Name of the app in Packwright's list of known installers, when it matched.</summary>
    public string KnownApp { get; set; } = string.Empty;

    /// <summary>EXE or MSI: how the known app is removed. Empty when the app isn't in the list.</summary>
    public string KnownUninstallType { get; set; } = string.Empty;

    /// <summary>True when the executable appears to carry an MSI inside it.</summary>
    public bool ContainsMsi { get; set; }

    /// <summary>Switches the installer's own text mentions, such as /silent in its usage message.</summary>
    public List<string> MentionedSwitches { get; set; } = [];

    /// <summary>What the winget community catalogue says about the app, once it has been checked.</summary>
    public WingetFinding? Winget { get; set; }

    /// <summary>What the installer printed or showed when run with /?, once it has been read.</summary>
    public HelpFinding? Help { get; set; }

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
        InstallerFramework.QtInstaller => "Qt Installer Framework",
        InstallerFramework.Install4j => "install4j",
        InstallerFramework.InstallAnywhere => "InstallAnywhere",
        InstallerFramework.InstallBuilder => "InstallBuilder",
        InstallerFramework.SmartInstallMaker => "Smart Install Maker",
        InstallerFramework.ActualInstaller => "Actual Installer",
        InstallerFramework.ClickteamInstallCreator => "Clickteam Install Creator",
        InstallerFramework.CitrixSetup => "Citrix setup engine (TrolleyExpress)",
        InstallerFramework.IExpress => "IExpress self-extracting package",
        InstallerFramework.Generic => "Executable (framework not recognised)",
        _ => "Not an installer",
    };

    /// <summary>True when the installer needs no switch hunting: MSI, MSP and MSIX are always silent.</summary>
    public bool IsAlwaysSilent => Kind is InstallerKind.Msi or InstallerKind.Msp or InstallerKind.Msix;

    public string ConfidenceText => Confidence switch
    {
        Confidence.High => "Sure",
        Confidence.Medium => "Likely",
        Confidence.Low => "A guess",
        _ => "Unknown",
    };

    public string BestName => FirstNonEmpty(ProductName, FileDescription, Path.GetFileNameWithoutExtension(FileName));

    public string BestVersion => FirstNonEmpty(ProductVersion, FileVersion);

    public string BestPublisher => FirstNonEmpty(Manufacturer, CompanyName, PackagePublisher);

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;
}

/// <summary>The result of looking an app up in the winget community catalogue.</summary>
public sealed class WingetFinding
{
    public DateTime CheckedUtc { get; set; }

    /// <summary>True when the catalogue has the app.</summary>
    public bool Found { get; set; }

    /// <summary>The winget package identifier, such as Citrix.Workspace.</summary>
    public string Id { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    /// <summary>The installer type the manifest gives: exe, inno, nullsoft, burn, wix, msi, msix and so on.</summary>
    public string InstallerType { get; set; } = string.Empty;

    /// <summary>machine or user, when the manifest says.</summary>
    public string Scope { get; set; } = string.Empty;

    /// <summary>The silent switches winget would use, including the ones implied by the installer type.</summary>
    public string Silent { get; set; } = string.Empty;

    /// <summary>True when the manifest spells the switches out rather than leaving them to the installer type.</summary>
    public bool SwitchesListed { get; set; }

    public string ManifestUrl { get; set; } = string.Empty;

    /// <summary>True when the catalogue lists this exact file, matched by its SHA-256 hash.</summary>
    public bool ExactFile { get; set; }

    /// <summary>True when the catalogue entry is for the installer's own version.</summary>
    public bool VersionMatched { get; set; }

    /// <summary>Why the lookup found nothing or failed, in plain words.</summary>
    public string Problem { get; set; } = string.Empty;
}

/// <summary>What an installer showed when it was run with its help switch.</summary>
public sealed class HelpFinding
{
    public DateTime CheckedUtc { get; set; }

    /// <summary>The switch that was passed, such as /?.</summary>
    public string Argument { get; set; } = string.Empty;

    /// <summary>The text the installer printed or showed in its windows.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>The switches the text mentions.</summary>
    public List<string> Switches { get; set; } = [];

    /// <summary>Why the help couldn't be read, in plain words.</summary>
    public string Problem { get; set; } = string.Empty;
}
