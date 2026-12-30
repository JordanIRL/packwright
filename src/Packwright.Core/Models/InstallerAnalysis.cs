using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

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
    AdobeSelfExtractor,
    DellUpdatePackage,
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

    /// <summary>Switches listed in usage text packed inside the installer, such as a strings file its setup program shows for /?.</summary>
    PackedHelp,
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
public sealed partial class InstallerAnalysis
{
    public InstallerKind Kind { get; set; }
    public InstallerFramework Framework { get; set; }
    public Confidence Confidence { get; set; }

    public string FileName { get; set; } = string.Empty;
    public long FileSize { get; set; }

    /// <summary>
    /// Goes up when Packwright reads names, versions or publishers differently, so what two releases read isn't compared.
    /// </summary>
    public const int CurrentReader = 3;

    /// <summary>The <see cref="CurrentReader"/> of the release that read the file. 0 for projects from before there was one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Reader { get; set; }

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

    /// <summary>MSP: the product codes the patch can update. <see cref="ProductVersion"/> is the version it brings them to.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? PatchTargets { get; set; }

    // EXE
    public string FileDescription { get; set; } = string.Empty;
    public string FileVersion { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;

    // MSIX
    public string PackageIdentityName { get; set; } = string.Empty;
    public string PackagePublisher { get; set; } = string.Empty;

    /// <summary>
    /// The version of a bundle, which can be a date such as 2026.1204.1957.0 when the app inside it is 7.7.1.0. Windows
    /// reports this one for a provisioned bundle, so detection needs it. Empty when the file isn't a bundle.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BundleVersion { get; set; }

    /// <summary>The version Windows reports once the package is provisioned.</summary>
    [JsonIgnore]
    public string ProvisionedVersion => string.IsNullOrWhiteSpace(BundleVersion) ? ProductVersion : BundleVersion;

    /// <summary>Suggested silent install arguments.</summary>
    public string SilentInstallArgs { get; set; } = string.Empty;

    /// <summary>Suggested silent uninstall arguments (passed to the app's own uninstaller).</summary>
    public string SilentUninstallArgs { get; set; } = string.Empty;

    /// <summary>An installer update keeps the existing step arguments. New suggestions are still shown for review.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeepSwitches { get; set; }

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

    /// <summary>The app's package identifier in the catalogue, once a check for a newer version has settled which one it is.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WingetId { get; set; }

    /// <summary>What the catalogue calls this installer's version, when that isn't <see cref="BestVersion"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WingetVersion { get; set; }

    /// <summary>What the installer printed or showed when run with /?, once it has been read.</summary>
    public HelpFinding? Help { get; set; }

    /// <summary>The options the installer accepts besides its silent switches, once Packwright has looked inside it.</summary>
    public OptionFinding? Options { get; set; }

    /// <summary>The app's entry in Installed apps, as a Windows Sandbox check saw it after installing.</summary>
    public InstalledAppRecord? InstalledApp { get; set; }

    /// <summary>The entry in Installed apps the installer says it adds, read from the file without running it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeclaredEntry? Entry { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ShortcutPrograms { get; set; }

    /// <summary>
    /// The app's icon as a PNG, when the file has one. A project keeps the one it uses in <see cref="AppInfo.InstallerIcon"/>.
    /// </summary>
    [JsonIgnore]
    public byte[]? Icon { get; set; }

    /// <summary>What the file says about the app itself. A project keeps the texts it uses.</summary>
    [JsonIgnore]
    public AppDetails Details { get; set; } = new();

    /// <summary>
    /// True until Packwright has looked up the description and links of an app that was just added. It isn't saved, so opening
    /// a project never changes them.
    /// </summary>
    [JsonIgnore]
    public bool WantsDetails { get; set; }

    /// <summary>
    /// True until Packwright has looked inside an EXE without an icon that was just added or updated, as an MSI in it can have
    /// one. It isn't saved, so opening a project never changes its icon.
    /// </summary>
    [JsonIgnore]
    public bool WantsIcon { get; set; }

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
        InstallerFramework.AdobeSelfExtractor => "Adobe self-extractor",
        InstallerFramework.DellUpdatePackage => "Dell Update Package",
        InstallerFramework.Generic => "Executable (framework not recognised)",
        _ => "Not an installer",
    };

    /// <summary>True when the installer needs no switch hunting: MSI, MSP and MSIX are always silent.</summary>
    public bool IsAlwaysSilent => Kind is InstallerKind.Msi or InstallerKind.Msp or InstallerKind.Msix;

    public string BestName => FirstNonEmpty(ProductName, FileDescription, KnownApp, DisplayNameFromFile(FileName));

    public string BestVersion => FirstNonEmpty(ProductVersion, FileVersion, WingetDownload().Match(Path.GetFileNameWithoutExtension(FileName ?? string.Empty)).Groups["version"].Value);

    /// <summary>The name earlier releases gave the app, for the rules they filled in.</summary>
    internal string EarlierName => FirstNonEmpty(ProductName, FileDescription, KnownApp, DisplayNameFromFile(FileName, knowsWinget: false));

    internal string EarlierVersion => FirstNonEmpty(ProductVersion, FileVersion);

    /// <summary>The name the app should have in Installed apps, which can differ from the name the installer gives itself.</summary>
    [JsonIgnore]
    public string EntryName => FirstNonEmpty(Entry?.DisplayName ?? string.Empty, BestName);

    /// <summary>
    /// True when the installer can only install for the person who runs it. As System, which Intune uses for whole-device
    /// installs, the app would end up in the System account's own profile.
    /// </summary>
    [JsonIgnore]
    public bool InstallsForOneUser => Kind == InstallerKind.Exe && (Framework == InstallerFramework.Squirrel || Entry?.Scope == DeclaredEntry.User);

    /// <summary>
    /// True when both describe the same installer. Packwright gets better at reading names and versions, so what an older
    /// release made of the file isn't compared with what this one does.
    /// </summary>
    public bool IsSameFileAs(InstallerAnalysis earlier)
    {
        static bool Same(string? a, string? b) => string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        return (FileSize == 0 || earlier.FileSize == 0 || FileSize == earlier.FileSize) && Kind == earlier.Kind
            && Same(ProductCode, earlier.ProductCode) && Same(PackageCode, earlier.PackageCode) && Same(PackageIdentityName, earlier.PackageIdentityName)
            && Same(FileDescription, earlier.FileDescription) && Same(CompanyName, earlier.CompanyName)
            && (Reader != earlier.Reader || (Same(BestName, earlier.BestName) && Same(BestVersion, earlier.BestVersion)));
    }

    public string BestPublisher => FirstNonEmpty(Manufacturer, CompanyName, PackagePublisher);

    internal static string FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;

    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", RegexOptions.CultureInvariant)]
    private static partial Regex CamelBoundary();

    [GeneratedRegex(@"[\s\-]*\(?(?<![a-zA-Z0-9])(?:x64|x86|64-bit|32-bit|amd64|arm64|win64|win32)(?![a-zA-Z0-9])\)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileArchitecture();

    [GeneratedRegex(@"[\s\-]+v?\d+(?:\.\d+)+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingFileVersion();

    [GeneratedRegex(@"(?:[\s\-]+(?:Full|Offline|Web|Online))?[\s\-]+(?:Setup|Installer|Install|Bootstrapper)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingInstallerWord();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpace();

    /// <summary>The names winget download gives files: HandBrake_1.12.0_Machine_X64_nullsoft_en-US.</summary>
    [GeneratedRegex(@"^(?<name>.+?)_(?<version>v?\d[^_]*)_(?:(?:Machine|User)_)?(?:X64|X86|Arm64|Arm|Neutral)_(?:exe|msi|wix|inno|nullsoft|burn|msix|appx|zip|portable|msstore)(?:_[a-z]{2,3}(?:-[A-Za-z0-9]+)*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WingetDownload();

    /// <summary>Turns a filename fallback like CitrixWorkspaceFullInstaller_x64.exe into a readable name.</summary>
    internal static string DisplayNameFromFile(string fileName, bool knowsWinget = true)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName ?? string.Empty).Trim();
        if (stem.Length == 0)
        {
            return string.Empty;
        }

        if (knowsWinget && WingetDownload().Match(stem) is { Success: true } download)
        {
            return download.Groups["name"].Value.Replace(" _ ", " | ", StringComparison.Ordinal).Trim();
        }

        var n = stem.Replace('_', ' ');
        n = CamelBoundary().Replace(n, " ");
        n = FileArchitecture().Replace(n, " ");

        string prev;
        do
        {
            prev = n;
            n = MultiSpace().Replace(n, " ").Trim(' ', '-', '(', ')');
            n = TrailingFileVersion().Replace(n, string.Empty);
            n = TrailingInstallerWord().Replace(n, string.Empty);
            n = n.Trim(' ', '-', '(', ')');
        }
        while (n != prev);

        n = MultiSpace().Replace(n, " ").Trim(' ', '-', '(', ')');
        return n.Length == 0 ? stem : n;
    }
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

    /// <summary>True when the lookup couldn't be finished, so finding nothing says nothing.</summary>
    [JsonIgnore]
    public bool Failed { get; set; }

    /// <summary>
    /// The product code the manifest gives: an MSI product code, or the name of the app's key under the Uninstall
    /// registry key, such as CitrixOnlinePluginPackWeb.
    /// </summary>
    public string ProductCode { get; set; } = string.Empty;

    /// <summary>The installer type of the app's Installed apps entry when the manifest says, such as msi for a bundle that installs an MSI.</summary>
    public string EntryInstallerType { get; set; } = string.Empty;

    /// <summary>The app's name in Installed apps, when the manifest says.</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>The version in Installed apps, when the manifest says it differs from <see cref="Version"/>.</summary>
    public string DisplayVersion { get; set; } = string.Empty;

    /// <summary>The publisher in Installed apps, when the manifest says.</summary>
    public string Publisher { get; set; } = string.Empty;

    /// <summary>True when <see cref="ProductCode"/> is a Windows Installer product code that Intune's MSI rule can check.</summary>
    public bool HasMsiProductCode => Guid.TryParse(ProductCode, out _) && (InstallerType is "msi" or "wix" || EntryInstallerType is "msi" or "wix");
}

/// <summary>
/// The entry in Installed apps an installer says it adds, read from its script or manifest. Texts the installer only knows
/// when it runs are empty.
/// </summary>
public sealed class DeclaredEntry
{
    public const string Machine = "machine";

    public const string User = "user";

    /// <summary>The name of its key under the Uninstall registry key.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>True when Windows Installer adds the entry, so <see cref="Key"/> is the app's MSI product code.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WindowsInstaller { get; set; }

    public string DisplayName { get; set; } = string.Empty;

    public string DisplayVersion { get; set; } = string.Empty;

    public string Publisher { get; set; } = string.Empty;

    /// <summary>machine or user, or empty when the installer can do both or doesn't say.</summary>
    public string Scope { get; set; } = string.Empty;

    /// <summary>
    /// True when the entry is always registered for the account that runs the installer, even when the app is installed for
    /// the whole device. Python's bundle does that.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RegistersForAccount { get; set; }

    /// <summary>What said so, to finish a sentence that ends in "according to".</summary>
    public string Source { get; set; } = string.Empty;
}

/// <summary>An app's entry in Installed apps, as seen after it was installed.</summary>
public sealed class InstalledAppRecord
{
    /// <summary>The full key seen in Sandbox, or just its final name in older reports.</summary>
    public string Key { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string DisplayVersion { get; set; } = string.Empty;

    public string Publisher { get; set; } = string.Empty;

    public string InstallLocation { get; set; } = string.Empty;

    /// <summary>The app's main program and its file version. Empty when the test couldn't tell.</summary>
    public string MainFile { get; set; } = string.Empty;

    public string MainFileVersion { get; set; } = string.Empty;

    /// <summary>True when Windows Installer installed the app, so <see cref="ProductCode"/> is its MSI product code.</summary>
    public bool WindowsInstaller { get; set; }

    public string ProductCode { get; set; } = string.Empty;
}

/// <summary>An MSI package carried inside another installer.</summary>
public sealed class PackedMsi
{
    /// <summary>The MSI's file name inside the installer.</summary>
    public string File { get; set; } = string.Empty;

    public string ProductName { get; set; } = string.Empty;

    public string ProductVersion { get; set; } = string.Empty;

    public string Manufacturer { get; set; } = string.Empty;

    public string ProductCode { get; set; } = string.Empty;

    public string UpgradeCode { get; set; } = string.Empty;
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

/// <summary>Whether an option is given on its own or with a value.</summary>
public enum OptionKind
{
    /// <summary>On its own, such as /includeSSON.</summary>
    Flag,

    /// <summary>With a value, such as /AutoUpdateCheck=manual or INSTALLDIR="C:\Apps".</summary>
    Value,
}

/// <summary>Where Packwright learnt about an option.</summary>
public enum OptionOrigin
{
    /// <summary>The installer's own usage text.</summary>
    Help,

    /// <summary>The setup program's code, which reads the option from its command line.</summary>
    Code,

    /// <summary>The Property table of an MSI package inside the installer.</summary>
    Msi,
}

/// <summary>One value an option can take, with what it means in plain words.</summary>
public sealed class OptionChoice
{
    public string Value { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;
}

/// <summary>A command-line option an installer accepts, such as Citrix Workspace's /InstallMSTeamsPlugin=Y.</summary>
public sealed class InstallerOption
{
    /// <summary>The option's name as it's written on the command line, without its prefix.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>What comes before the name: /, - or --, or nothing for a property.</summary>
    public string Prefix { get; set; } = "/";

    public OptionKind Kind { get; set; }

    public OptionOrigin Origin { get; set; }

    /// <summary>A short name in plain words, such as "Microsoft Teams plug-in".</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>What the option does, from the installer's help, or where Packwright found it.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>The values it takes, when they're known. Empty for free text.</summary>
    public List<OptionChoice> Choices { get; set; } = [];

    /// <summary>The value the installer uses when the option isn't given, when that's known.</summary>
    public string Default { get; set; } = string.Empty;

    /// <summary>An example value, for options that take free text.</summary>
    public string Example { get; set; } = string.Empty;

    /// <summary>The files inside the installer the option was found in.</summary>
    public List<string> FoundIn { get; set; } = [];

    public Confidence Confidence { get; set; }

    internal bool IsUnconfirmedCodeOption => Origin == OptionOrigin.Code && Confidence < Confidence.Medium;
}

/// <summary>The result of looking inside an installer for the options it accepts.</summary>
public sealed class OptionFinding
{
    public DateTime CheckedUtc { get; set; }

    public List<InstallerOption> Options { get; set; } = [];

    /// <summary>How many files the installer carries packed inside it.</summary>
    public int FilesInside { get; set; }

    /// <summary>The files Packwright read for options.</summary>
    public List<string> FilesRead { get; set; } = [];

    /// <summary>Why nothing could be read, in plain words.</summary>
    public string Problem { get; set; } = string.Empty;

    /// <summary>The switches the usage text packed inside the installer lists, such as /silent and /noreboot.</summary>
    public List<string> Switches { get; set; } = [];

    /// <summary>The packed file that usage text came from.</summary>
    public string SwitchesFrom { get; set; } = string.Empty;

    /// <summary>True when the usage text says MSI properties on the command line are passed on to the packages inside.</summary>
    public bool PassesMsiProperties { get; set; }

    /// <summary>The MSI packages the installer carries, with their product codes.</summary>
    public List<PackedMsi> Msis { get; set; } = [];

    /// <summary>The app's icon as a PNG, from an MSI inside the installer. Only looked for when the installer has none itself.</summary>
    [JsonIgnore]
    public byte[]? Icon { get; set; }
}
