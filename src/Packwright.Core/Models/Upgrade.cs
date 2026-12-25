using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Packwright.Core.Models;

/// <summary>What the package does with an older version of the app that is already installed.</summary>
public enum OlderVersionAction
{
    /// <summary>The app's own installer upgrades it.</summary>
    Installer,

    /// <summary>The package uninstalls it before the installer runs.</summary>
    Remove,
}

/// <summary>What the package does when a newer version of the app is already installed.</summary>
public enum NewerVersionAction
{
    /// <summary>The app's own installer decides.</summary>
    Installer,

    /// <summary>The package finishes successfully without changing anything.</summary>
    Skip,

    /// <summary>The package stops with an error, so Intune reports it.</summary>
    Stop,
}

/// <summary>
/// What the package does on a device that already has another version of the app, or an app this one replaces. These rules
/// run during the installation only. They have nothing to do with updating the installer in the project, with
/// supersedence in Intune or with the removal remediation, which removes every version.
/// </summary>
public partial class UpgradeSettings : ObservableObject
{
    [ObservableProperty] public partial OlderVersionAction Older { get; set; }

    [ObservableProperty] public partial NewerVersionAction Newer { get; set; }

    /// <summary>Other apps this one replaces, which the package uninstalls first.</summary>
    [ObservableProperty] public partial ObservableCollection<LegacyApp> LegacyApps { get; set; } = [];

    /// <summary>True when the package checks the versions of the app itself.</summary>
    [JsonIgnore]
    public bool ChecksVersions => Older != OlderVersionAction.Installer || Newer != NewerVersionAction.Installer;

    /// <summary>True when the package may uninstall something before it installs.</summary>
    [JsonIgnore]
    public bool RemovesApps => Older == OlderVersionAction.Remove || LegacyApps.Count > 0;

    /// <summary>True when the package does anything beyond running the installer.</summary>
    [JsonIgnore]
    public bool IsActive => ChecksVersions || LegacyApps.Count > 0;
}

/// <summary>An app that the package uninstalls before it installs, because this app replaces it.</summary>
public partial class LegacyApp : ObservableObject
{
    /// <summary>The name in Installed apps. Version numbers and architectures at the end of it can differ.</summary>
    [ObservableProperty] public partial string Name { get; set; } = string.Empty;

    [ObservableProperty] public partial string Publisher { get; set; } = string.Empty;

    /// <summary>An MSI product code, instead of the name or as well as it.</summary>
    [ObservableProperty] public partial string ProductCode { get; set; } = string.Empty;

    /// <summary>The oldest version to remove. Empty for no limit.</summary>
    [ObservableProperty] public partial string FromVersion { get; set; } = string.Empty;

    /// <summary>Only versions before this one are removed. Empty for no limit.</summary>
    [ObservableProperty] public partial string BelowVersion { get; set; } = string.Empty;

    /// <summary>Silent switches for an EXE uninstaller.</summary>
    [ObservableProperty] public partial string Arguments { get; set; } = string.Empty;
}
