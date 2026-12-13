using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Packwright.Core.Models;

public partial class IntuneSettings : ObservableObject
{
    [ObservableProperty] public partial string DisplayName { get; set; } = string.Empty;
    [ObservableProperty] public partial string Description { get; set; } = string.Empty;
    [ObservableProperty] public partial string Publisher { get; set; } = string.Empty;
    [ObservableProperty] public partial string Developer { get; set; } = string.Empty;
    [ObservableProperty] public partial string Owner { get; set; } = string.Empty;
    [ObservableProperty] public partial string Notes { get; set; } = string.Empty;
    [ObservableProperty] public partial string InformationUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial string PrivacyUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial string Categories { get; set; } = string.Empty;
    [ObservableProperty] public partial string ScopeTags { get; set; } = string.Empty;
    [ObservableProperty] public partial bool FeaturedInCompanyPortal { get; set; }
    [ObservableProperty] public partial string IconPath { get; set; } = string.Empty;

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

    public static readonly string[] InstallExperiences = ["system", "user"];
    public static readonly string[] RestartBehaviors = ["basedOnReturnCode", "allow", "suppress", "force"];
    public static readonly string[] DeployModes = ["", "Auto", "Interactive", "NonInteractive", "Silent"];
}

public partial class ReturnCodeEntry : ObservableObject
{
    [ObservableProperty] public partial int Code { get; set; }

    /// <summary>success, softReboot, hardReboot, retry or failed.</summary>
    [ObservableProperty] public partial string Type { get; set; } = "success";

    partial void OnTypeChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            Type = "success";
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

    /// <summary>Optional explicit template folder. Overrides <see cref="Version"/>.</summary>
    [ObservableProperty] public partial string TemplatePath { get; set; } = string.Empty;

    /// <summary>Fluent or Classic.</summary>
    [ObservableProperty] public partial string DialogStyle { get; set; } = "Fluent";

    /// <summary>ARGB hex such as 0xFF0078D7. Empty keeps the toolkit default.</summary>
    [ObservableProperty] public partial string FluentAccentColor { get; set; } = string.Empty;

    [ObservableProperty] public partial string CompanyName { get; set; } = string.Empty;
    [ObservableProperty] public partial string LogPath { get; set; } = string.Empty;
    [ObservableProperty] public partial bool LogToSubfolder { get; set; }
    [ObservableProperty] public partial bool CompressLogs { get; set; }
    [ObservableProperty] public partial string LanguageOverride { get; set; } = string.Empty;
    [ObservableProperty] public partial bool BalloonNotifications { get; set; } = true;
    [ObservableProperty] public partial int? DialogTimeoutSeconds { get; set; }

    [ObservableProperty] public partial string LogoPath { get; set; } = string.Empty;
    [ObservableProperty] public partial string LogoDarkPath { get; set; } = string.Empty;
    [ObservableProperty] public partial string BannerPath { get; set; } = string.Empty;

    public static readonly string[] DialogStyles = ["Fluent", "Classic"];

    public static readonly string[] Languages =
    [
        "", "ar", "bg", "cs", "da", "de", "en", "el", "es", "fi", "fr", "he", "hu", "it", "ja", "ko", "lv", "nl", "nb",
        "pl", "pt", "pt-BR", "ru", "sk", "sv", "tr", "zh-CN", "zh-HK",
    ];
}

public partial class SigningOptions : ObservableObject
{
    [ObservableProperty] public partial bool Enabled { get; set; }
    [ObservableProperty] public partial string CertificateThumbprint { get; set; } = string.Empty;
    [ObservableProperty] public partial string TimestampServer { get; set; } = "http://timestamp.digicert.com";
}
