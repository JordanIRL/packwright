using System.Text.RegularExpressions;

namespace Packwright.Core.Import;

/// <summary>
/// How PSAppDeployToolkit 3.x functions and variables translate to their 4.x equivalents, following the
/// compatibility layer that ships with the toolkit (Frontend\v3\AppDeployToolkit\AppDeployToolkitMain.ps1).
/// </summary>
public static partial class V3CommandMap
{
    /// <summary>A 3.x function: its 4.x name, renamed parameters (null drops the parameter) and boolean parameters.</summary>
    public sealed record Mapping(string V4Name, IReadOnlyDictionary<string, string?> Parameters, IReadOnlySet<string> BoolParameters, bool ContinueOnErrorByDefault);

    private static readonly Dictionary<string, Mapping> Map = Build();

    /// <summary>3.x session variables and the 4.x expression that replaces them.</summary>
    public static readonly IReadOnlyDictionary<string, string> Variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["dirFiles"] = "adtSession.DirFiles",
        ["dirSupportFiles"] = "adtSession.DirSupportFiles",
        ["scriptDirectory"] = "adtSession.ScriptDirectory",
        ["appVendor"] = "adtSession.AppVendor",
        ["appName"] = "adtSession.AppName",
        ["appVersion"] = "adtSession.AppVersion",
        ["appArch"] = "adtSession.AppArch",
        ["appLang"] = "adtSession.AppLang",
        ["appRevision"] = "adtSession.AppRevision",
        ["appScriptVersion"] = "adtSession.AppScriptVersion",
        ["appScriptDate"] = "adtSession.AppScriptDate",
        ["appScriptAuthor"] = "adtSession.AppScriptAuthor",
        ["installName"] = "adtSession.InstallName",
        ["installTitle"] = "adtSession.InstallTitle",
        ["installPhase"] = "adtSession.InstallPhase",
        ["deploymentType"] = "adtSession.DeploymentType",
        ["deployMode"] = "adtSession.DeployMode",
        ["useDefaultMsi"] = "adtSession.UseDefaultMsi",
        ["defaultMsiFile"] = "adtSession.DefaultMsiFile",
        ["defaultMstFile"] = "adtSession.DefaultMstFile",
        ["defaultMspFiles"] = "adtSession.DefaultMspFiles",
        ["logName"] = "adtSession.LogName",
    };

    public static Mapping? Find(string v3Name) => Map.TryGetValue(v3Name, out var m) ? m : null;

    /// <summary>Replaces 3.x variables inside a string or expression with their 4.x equivalent, as $($adtSession.X).</summary>
    public static string RenameVariablesInText(string text) =>
        V3Variable().Replace(text, m =>
        {
            var name = m.Groups["b"].Success ? m.Groups["b"].Value : m.Groups["n"].Value;
            return Variables.TryGetValue(name, out var replacement) ? $"{m.Groups["ticks"].Value}$(${replacement})" : m.Value;
        });

    [GeneratedRegex(@"(?<!`)(?<ticks>(?:``)*)\$(?:\{(?<b>[A-Za-z]+)\}|(?<n>[A-Za-z]+)\b(?!:))")]
    private static partial Regex V3Variable();

    private static Dictionary<string, Mapping> Build()
    {
        var map = new Dictionary<string, Mapping>(StringComparer.OrdinalIgnoreCase);

        void Add(string v3, string v4, string[]? bools = null, bool continueOnError = false, params (string From, string? To)[] renames)
        {
            var p = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["ContinueOnError"] = null,
                ["PassThru"] = null,
            };
            foreach (var (from, to) in renames)
            {
                p[from] = to;
            }

            var b = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ContinueOnError" };
            foreach (var x in bools ?? [])
            {
                b.Add(x);
            }

            map[v3] = new Mapping(v4, p, b, continueOnError);
        }

        Add("Execute-MSI", "Start-ADTMsiProcess", ["ExitOnProcessFailure", "RepairFromSource"], false,
            ("Path", "FilePath"), ("Transform", "Transforms"), ("Patch", "Patches"), ("Parameters", "ArgumentList"), ("Arguments", "ArgumentList"),
            ("AddParameters", "AdditionalArgumentList"), ("SecureParameters", "SecureArgumentList"), ("LogName", "LogFileName"), ("ExitOnProcessFailure", null));
        Add("Execute-Process", "Start-ADTProcess", ["ExitOnProcessFailure"], false,
            ("Path", "FilePath"), ("Parameters", "ArgumentList"), ("Arguments", "ArgumentList"), ("SecureParameters", "SecureArgumentList"), ("ExitOnProcessFailure", null));
        Add("Execute-ProcessAsUser", "Start-ADTProcessAsUser", null, true,
            ("UserName", "Username"), ("Path", "FilePath"), ("Parameters", "ArgumentList"), ("SecureParameters", "SecureArgumentList"), ("TempPath", null), ("RunLevel", null), ("Wait", null));
        Add("Execute-MSP", "Start-ADTMspProcess", null, false,
            ("Path", "FilePath"), ("Parameters", "AdditionalArgumentList"), ("Arguments", "AdditionalArgumentList"),
            ("AddParameters", "AdditionalArgumentList"), ("SecureParameters", "SecureArgumentList"), ("LogName", "LogFileName"));
        Add("Remove-MSIApplications", "Uninstall-ADTApplication", null, true,
            ("Parameters", "ArgumentList"), ("AddParameters", "AdditionalArgumentList"), ("LogName", "LogFileName"), ("Exact", null), ("WildCard", null), ("RegEx", null));
        Add("Get-InstalledApplication", "Get-ADTApplication", null, false, ("Exact", null), ("WildCard", null), ("RegEx", null));
        Add("Show-InstallationWelcome", "Show-ADTInstallationWelcome", ["MinimizeWindows", "TopMost"], false,
            ("CloseApps", "CloseProcesses"), ("CloseAppsCountdown", "CloseProcessesCountdown"), ("ForceCloseAppsCountdown", "ForceCloseProcessesCountdown"),
            ("AllowDeferCloseApps", "AllowDeferCloseProcesses"));
        Add("Show-InstallationProgress", "Show-ADTInstallationProgress", ["TopMost"], false, ("Quiet", null));
        Add("Show-InstallationPrompt", "Show-ADTInstallationPrompt", ["MinimizeWindows", "TopMost", "ExitOnTimeout"], false);
        Add("Show-InstallationRestartPrompt", "Show-ADTInstallationRestartPrompt", ["NoSilentRestart", "TopMost"], false);
        Add("Show-DialogBox", "Show-ADTDialogBox", ["TopMost"], false);
        Add("Show-BalloonTip", "Show-ADTBalloonTip", null, false, ("NoWait", null), ("BalloonTipTitle", null));
        Add("Close-InstallationProgress", "Close-ADTInstallationProgress");
        Add("Copy-File", "Copy-ADTFile", ["UseRobocopy", "ContinueFileCopyOnError"], true);
        Add("Remove-File", "Remove-ADTFile", ["ContinueFileRemovalOnError"], true, ("ContinueFileRemovalOnError", null));
        Add("Copy-FileToUserProfiles", "Copy-ADTFileToUserProfiles", ["UseRobocopy", "ContinueFileCopyOnError", "ExcludeSystemProfiles", "ExcludeServiceProfiles"], true);
        Add("Remove-FileFromUserProfiles", "Remove-ADTFileFromUserProfiles", ["ExcludeSystemProfiles", "ExcludeServiceProfiles"], true);
        Add("New-Folder", "New-ADTFolder", null, true, ("Path", "LiteralPath"));
        Add("Remove-Folder", "Remove-ADTFolder", null, true);
        Add("Set-RegistryKey", "Set-ADTRegistryKey", null, true, ("Key", "LiteralPath"));
        Add("Remove-RegistryKey", "Remove-ADTRegistryKey", null, true, ("Key", "LiteralPath"));
        Add("New-Shortcut", "New-ADTShortcut", null, true, ("Path", "LiteralPath"));
        Add("Set-Shortcut", "Set-ADTShortcut", null, true, ("Path", "LiteralPath"));
        Add("Stop-ServiceAndDependencies", "Stop-ADTServiceAndDependencies", null, true, ("ComputerName", null), ("SkipServiceExistsTest", null));
        Add("Start-ServiceAndDependencies", "Start-ADTServiceAndDependencies", null, true, ("ComputerName", null), ("SkipServiceExistsTest", null));
        Add("Set-ServiceStartMode", "Set-ADTServiceStartMode", null, true, ("Name", "Service"), ("ComputerName", null));
        Add("Set-ActiveSetup", "Set-ADTActiveSetup", ["ExecuteForCurrentUser"], true);
        Add("Register-DLL", "Register-ADTDll", null, true);
        Add("Unregister-DLL", "Unregister-ADTDll", null, true);
        Add("Set-IniValue", "Set-ADTIniValue", null, true);
        Add("Update-Desktop", "Update-ADTDesktop", null, true);
        Add("Update-GroupPolicy", "Update-ADTGroupPolicy", null, true);
        Add("Block-AppExecution", "Block-ADTAppExecution", null, false, ("ProcessName", "Processes"));
        Add("Unblock-AppExecution", "Unblock-ADTAppExecution");
        Add("Install-MSUpdates", "Install-ADTMSUpdates");
        Add("Set-ItemPermission", "Set-ADTItemPermission", null, false, ("Path", "LiteralPath"));
        Add("Write-Log", "Write-ADTLogEntry", ["WriteHost", "AppendToLogFile", "DebugMessage"], false, ("Text", "Message"), ("ScriptSection", null),
            ("LogType", null), ("LogFileDirectory", null), ("LogFileName", null), ("MaxLogHistory", null), ("MaxLogFileSizeMB", null), ("WriteHost", null), ("AppendToLogFile", null));
        Add("Configure-EdgeExtension", "Add-ADTEdgeExtension");
        Add("Get-RegistryKey", "Get-ADTRegistryKey", null, true, ("Key", "LiteralPath"), ("Value", "Name"));
        Add("Test-RegistryValue", "Test-ADTRegistryValue", null, false, ("Value", "Name"));

        // Functions that are renamed one-to-one. Their parameters are unchanged, so code that calls them only needs the new name.
        (string, string)[] renamed =
        [
            ("Exit-Script", "Close-ADTSession"), ("Invoke-HKCURegistrySettingsForAllUsers", "Invoke-ADTAllUsersRegistryAction"),
            ("Get-FreeDiskSpace", "Get-ADTFreeDiskSpace"), ("Remove-InvalidFileNameChars", "Remove-ADTInvalidFileNameChars"),
            ("Get-InstalledApplication", "Get-ADTApplication"), ("Get-FileVersion", "Get-ADTFileVersion"), ("Get-UserProfiles", "Get-ADTUserProfiles"),
            ("Update-SessionEnvironmentVariables", "Update-ADTEnvironmentPsProvider"), ("Get-WindowTitle", "Get-ADTWindowTitle"),
            ("Copy-ContentToCache", "Copy-ADTContentToCache"), ("Remove-ContentFromCache", "Remove-ADTContentFromCache"),
            ("Test-NetworkConnection", "Test-ADTNetworkConnection"), ("Get-LoggedOnUser", "Get-ADTLoggedOnUser"), ("Get-IniValue", "Get-ADTIniValue"),
            ("Get-UniversalDate", "Get-ADTUniversalDate"), ("Test-ServiceExists", "Test-ADTServiceExists"),
            ("Disable-TerminalServerInstallMode", "Disable-ADTTerminalServerInstallMode"), ("Enable-TerminalServerInstallMode", "Enable-ADTTerminalServerInstallMode"),
            ("Resolve-Error", "Resolve-ADTErrorRecord"), ("Get-ServiceStartMode", "Get-ADTServiceStartMode"),
            ("Convert-RegistryPath", "Convert-ADTRegistryPath"), ("Test-MSUpdates", "Test-ADTMSUpdates"), ("Test-Battery", "Test-ADTBattery"),
            ("Get-PendingReboot", "Get-ADTPendingReboot"), ("Invoke-RegisterOrUnregisterDLL", "Invoke-ADTRegSvr32"),
            ("New-MsiTransform", "New-ADTMsiTransform"), ("Invoke-SCCMTask", "Invoke-ADTSCCMTask"), ("Install-SCCMSoftwareUpdates", "Install-ADTSCCMSoftwareUpdates"),
            ("Send-Keys", "Send-ADTKeys"), ("Get-Shortcut", "Get-ADTShortcut"), ("ConvertTo-NTAccountOrSID", "ConvertTo-ADTNTAccountOrSID"),
            ("Get-DeferHistory", "Get-ADTDeferHistory"), ("Set-DeferHistory", "Set-ADTDeferHistory"), ("Get-MsiTableProperty", "Get-ADTMsiTableProperty"),
            ("Set-MsiProperty", "Set-ADTMsiProperty"), ("Get-MsiExitCodeMessage", "Get-ADTMsiExitCodeMessage"), ("Get-ObjectProperty", "Get-ADTObjectProperty"),
            ("Invoke-ObjectMethod", "Invoke-ADTObjectMethod"), ("Get-PEFileArchitecture", "Get-ADTPEFileArchitecture"),
            ("Test-IsMutexAvailable", "Test-ADTMutexAvailability"), ("New-ZipFile", "New-ADTZipFile"),
        ];
        // These carried on after an error unless they were told not to.
        HashSet<string> carriedOn = new(StringComparer.OrdinalIgnoreCase)
        {
            "Disable-TerminalServerInstallMode", "Enable-TerminalServerInstallMode", "Get-FileVersion", "Get-FreeDiskSpace", "Get-IniValue", "Get-MsiTableProperty",
            "Get-PEFileArchitecture", "Get-ServiceStartMode", "Get-Shortcut", "Install-SCCMSoftwareUpdates", "Invoke-RegisterOrUnregisterDLL", "Invoke-SCCMTask",
            "New-MsiTransform", "New-ZipFile", "Set-MsiProperty", "Test-MSUpdates", "Test-ServiceExists", "Update-SessionEnvironmentVariables",
        };
        foreach (var (v3, v4) in renamed)
        {
            if (!map.ContainsKey(v3))
            {
                map[v3] = new Mapping(v4, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["ContinueOnError"] = null }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ContinueOnError" }, carriedOn.Contains(v3));
            }
        }

        return map;
    }
}
