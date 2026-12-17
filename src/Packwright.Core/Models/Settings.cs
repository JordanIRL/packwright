using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Packwright.Core.Models;

public partial class IntuneSettings : ObservableObject
{
    [ObservableProperty] public partial string Developer { get; set; } = string.Empty;
    [ObservableProperty] public partial string Owner { get; set; } = string.Empty;
    [ObservableProperty] public partial string Notes { get; set; } = string.Empty;
    [ObservableProperty] public partial string InformationUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial string PrivacyUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial string Categories { get; set; } = string.Empty;
    [ObservableProperty] public partial string ScopeTags { get; set; } = string.Empty;
    [ObservableProperty] public partial bool FeaturedInCompanyPortal { get; set; }

    /// <summary>system or user.</summary>
    [ObservableProperty] public partial string InstallExperience { get; set; } = "system";

    /// <summary>allow, basedOnReturnCode, suppress or force.</summary>
    [ObservableProperty] public partial string RestartBehavior { get; set; } = "basedOnReturnCode";

    [ObservableProperty] public partial int MaxRuntimeMinutes { get; set; } = 60;
    [ObservableProperty] public partial bool AllowAvailableUninstall { get; set; } = true;

    /// <summary>DeployMode passed on the command line. Empty uses the toolkit default (Auto).</summary>
    [ObservableProperty] public partial string DeployMode { get; set; } = string.Empty;

    [ObservableProperty] public partial string InstallCommandOverride { get; set; } = string.Empty;
    [ObservableProperty] public partial string UninstallCommandOverride { get; set; } = string.Empty;

    [ObservableProperty] public partial ObservableCollection<ReturnCodeEntry> ReturnCodes { get; set; } = new(ReturnCodeEntry.Defaults());

    /// <summary>Folder (absolute or relative to the project) that receives build output.</summary>
    [ObservableProperty] public partial string OutputFolder { get; set; } = "Output";

    /// <summary>Each build writes removal scripts for all versions in this scope.</summary>
    [ObservableProperty] public partial RemovalScope RemovalScope { get; set; } = RemovalScope.Everywhere;

    /// <summary>Schedule a delayed Intune Management Extension restart after verified removal so required apps reinstall sooner.</summary>
    [ObservableProperty] public partial bool RestartIntuneAfterRemoval { get; set; } = true;

    public static readonly string[] InstallExperiences = ["system", "user"];
    public static readonly string[] RestartBehaviors = ["basedOnReturnCode", "allow", "suppress", "force"];
    public static readonly string[] DeployModes = ["", "Auto", "Interactive", "NonInteractive", "Silent"];
}

/// <summary>Which copies of an app the removal remediation removes.</summary>
public enum RemovalScope
{
    /// <summary>Copies people installed for themselves, in their own profile. Copies installed for the whole PC stay.</summary>
    InstalledByUsers,

    /// <summary>Every copy, including ones installed for the whole PC.</summary>
    Everywhere,
}

public partial class ReturnCodeEntry : ObservableObject
{
    [ObservableProperty] public partial int Code { get; set; }

    /// <summary>success, softReboot, hardReboot, retry or failed.</summary>
    [ObservableProperty] public partial string Type { get; set; } = "success";

    partial void OnTypeChanged(string value)
    {
        var match = Array.Find(Types, t => string.Equals(t, value?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "success";
        if (!string.Equals(value, match, StringComparison.Ordinal))
        {
            Type = match;
        }
    }

    [ObservableProperty] public partial string Note { get; set; } = string.Empty;

    public static readonly string[] Types = ["success", "softReboot", "hardReboot", "retry", "failed"];

    public static IEnumerable<ReturnCodeEntry> Defaults() =>
    [
        new() { Code = 0, Type = "success", Note = "Success" },
        new() { Code = 1707, Type = "success", Note = "Success (MSI)" },
        new() { Code = 3010, Type = "softReboot", Note = "Restart required" },
        new() { Code = 1641, Type = "hardReboot", Note = "Restart initiated" },
        new() { Code = 1618, Type = "retry", Note = "Another installation is in progress, or a dialog timed out" },
        new() { Code = 1602, Type = "retry", Note = "User deferred the deployment" },
    ];
}

public partial class ToolkitOptions : ObservableObject
{
    /// <summary>Toolkit version from the toolkit library, for example 4.1.8.</summary>
    [ObservableProperty] public partial string Version { get; set; } = string.Empty;

    /// <summary>Fluent or Classic.</summary>
    [ObservableProperty] public partial string DialogStyle { get; set; } = "Fluent";

    /// <summary>ARGB hex such as 0xFF0078D7. Empty keeps the toolkit default.</summary>
    [ObservableProperty] public partial string FluentAccentColor { get; set; } = string.Empty;

    /// <summary>Optional dark-mode accent colour (PSADT 4.2+). Empty matches <see cref="FluentAccentColor"/>.</summary>
    [ObservableProperty] public partial string FluentAccentColorDark { get; set; } = string.Empty;

    /// <summary>Default log folder collected by Intune's Collect diagnostics action.</summary>
    public const string DefaultLogPath = @"$env:ProgramData\Microsoft\IntuneManagementExtension\Logs";

    [ObservableProperty] public partial string CompanyName { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveLogPath))]
    public partial string LogPath { get; set; } = string.Empty;

    [ObservableProperty] public partial string LogPathNoAdminRights { get; set; } = string.Empty;

    /// <summary>Log folder written to config.psd1: the custom path when set, otherwise Intune's diagnostics folder.</summary>
    [JsonIgnore]
    public string EffectiveLogPath => string.IsNullOrWhiteSpace(LogPath) ? DefaultLogPath : LogPath.Trim();

    /// <summary>True when <paramref name="path"/> is empty or matches Packwright's default Intune diagnostics log path.</summary>
    public static bool IsDefaultLogPath(string? path)
    {
        var normalized = NormalizeLogPath(path);
        return normalized.Length == 0
            || normalized.Equals(DefaultLogPath, StringComparison.OrdinalIgnoreCase)
            || normalized.Equals(@"$envProgramData\Microsoft\IntuneManagementExtension\Logs", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="path"/> targets Intune's diagnostics log folder (via variable or drive path).</summary>
    public static bool IsIntuneDiagnosticsLogPath(string? path)
    {
        var normalized = NormalizeLogPath(path);
        return IsDefaultLogPath(normalized)
            || normalized.Equals(@"%ProgramData%\Microsoft\IntuneManagementExtension\Logs", StringComparison.OrdinalIgnoreCase)
            || (normalized.Length == @"C:\ProgramData\Microsoft\IntuneManagementExtension\Logs".Length
                && char.IsAsciiLetter(normalized[0])
                && normalized[1..].Equals(@":\ProgramData\Microsoft\IntuneManagementExtension\Logs", StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeLogPath(string? path) =>
        (path ?? string.Empty).Trim().Replace('/', '\\').TrimEnd('\\');
    [ObservableProperty] public partial bool LogToSubfolder { get; set; }
    [ObservableProperty] public partial bool LogToHierarchy { get; set; }
    [ObservableProperty] public partial bool CompressLogs { get; set; }
    [ObservableProperty] public partial bool LogDebugMessage { get; set; }

    /// <summary>CMTrace or Legacy. Empty keeps toolkit default (CMTrace).</summary>
    [ObservableProperty] public partial string LogStyle { get; set; } = string.Empty;

    /// <summary>Null keeps toolkit default ($true).</summary>
    [ObservableProperty] public partial bool? LogAppend { get; set; }

    [ObservableProperty] public partial int? LogMaxHistory { get; set; }
    [ObservableProperty] public partial int? LogMaxSizeMB { get; set; }
    [ObservableProperty] public partial int? LogMaxHierarchy { get; set; }

    /// <summary>Native or Robocopy. Empty keeps the toolkit default (Native).</summary>
    [ObservableProperty] public partial string FileCopyMode { get; set; } = string.Empty;

    /// <summary>Use NoAdminRights paths whenever the caller isn't LocalSystem (PSADT 4.2+).</summary>
    [ObservableProperty] public partial bool PathsBasedOnSystemContext { get; set; }

    // MSI defaults (config.psd1 MSI.*)
    [ObservableProperty] public partial string MsiInstallParams { get; set; } = string.Empty;
    [ObservableProperty] public partial string MsiSilentParams { get; set; } = string.Empty;
    [ObservableProperty] public partial string MsiUninstallParams { get; set; } = string.Empty;
    [ObservableProperty] public partial string MsiLoggingOptions { get; set; } = string.Empty;
    [ObservableProperty] public partial string MsiLogPath { get; set; } = string.Empty;
    [ObservableProperty] public partial string MsiLogPathNoAdminRights { get; set; } = string.Empty;
    [ObservableProperty] public partial int? MsiMutexWaitTimeSeconds { get; set; }

    // Toolkit paths (config.psd1 Toolkit.*)
    [ObservableProperty] public partial string CachePath { get; set; } = string.Empty;
    [ObservableProperty] public partial string CachePathNoAdminRights { get; set; } = string.Empty;
    [ObservableProperty] public partial string TempPath { get; set; } = string.Empty;
    [ObservableProperty] public partial string TempPathNoAdminRights { get; set; } = string.Empty;
    [ObservableProperty] public partial string RegPath { get; set; } = string.Empty;
    [ObservableProperty] public partial string RegPathNoAdminRights { get; set; } = string.Empty;

    // UI timings & exit codes (config.psd1 UI.*)
    [ObservableProperty] public partial string LanguageOverride { get; set; } = string.Empty;
    [ObservableProperty] public partial bool BalloonNotifications { get; set; } = true;
    [ObservableProperty] public partial int? DialogTimeoutSeconds { get; set; }
    [ObservableProperty] public partial int? DefaultExitCode { get; set; }
    [ObservableProperty] public partial int? DeferExitCode { get; set; }
    [ObservableProperty] public partial int? PromptToSaveTimeoutSeconds { get; set; }
    [ObservableProperty] public partial int? PromptPersistIntervalSeconds { get; set; }
    [ObservableProperty] public partial int? RestartPromptPersistIntervalSeconds { get; set; }

    // Open-ADTSession overrides
    [ObservableProperty] public partial bool NoSessionDetection { get; set; }
    [ObservableProperty] public partial bool NoOobeDetection { get; set; }
    [ObservableProperty] public partial bool NoProcessDetection { get; set; }
    [ObservableProperty] public partial bool TerminalServerMode { get; set; }
    [ObservableProperty] public partial string CustomLogName { get; set; } = string.Empty;

    /// <summary>PSAppDeployToolkit.* extension module folders bundled alongside the toolkit.</summary>
    [ObservableProperty] public partial ObservableCollection<string> Extensions { get; set; } = [];

    [ObservableProperty] public partial string BannerPath { get; set; } = string.Empty;

    public static readonly string[] DialogStyles = ["Fluent", "Classic"];
    public static readonly string[] FileCopyModes = ["", "Native", "Robocopy"];
    public static readonly string[] LogStyles = ["", "CMTrace", "Legacy"];

    public static readonly string[] Languages =
    [
        "", "ar", "bg", "cs", "da", "de", "en", "el", "es", "fi", "fr", "he", "hu", "it", "ja", "ko", "lv", "nl", "nb",
        "pl", "pt", "pt-BR", "ru", "sk", "sv", "tr", "zh-CN", "zh-HK",
    ];
}
