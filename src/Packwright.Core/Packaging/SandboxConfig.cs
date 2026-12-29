using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>A package test that runs in Windows Sandbox.</summary>
public enum TestScenario
{
    /// <summary>Install, install again, repair and uninstall, checking detection and leftovers.</summary>
    Lifecycle,

    /// <summary>Install showing every dialog, as people will see it.</summary>
    Interactive,

    /// <summary>Install a previous package first and this one over it.</summary>
    Upgrade,
}

/// <summary>
/// Creates Windows Sandbox configurations that run the package in a clean, disposable Windows, check the result
/// after each step (exit code, detection, Installed apps, run time, leftovers, toolkit log) and write a report
/// with the logs back to the host.
/// </summary>
public static class SandboxConfig
{
    public const string SandboxPackageFolder = @"C:\Package";
    public const string SandboxToolsFolder = @"C:\Packwright";
    public const string SandboxPreviousFolder = @"C:\PreviousPackage";

    /// <summary>The tests every build has a launcher for. An upgrade also needs a previous package: see <see cref="UpgradeTest"/>.</summary>
    public static readonly IReadOnlyList<TestScenario> Scenarios = [TestScenario.Lifecycle, TestScenario.Interactive];

    public static string FileName(TestScenario scenario) => scenario switch
    {
        TestScenario.Lifecycle => "Test-Lifecycle.wsb",
        TestScenario.Upgrade => "Test-Upgrade.wsb",
        _ => "Test-Interactive.wsb",
    };

    public static string Title(TestScenario scenario) => scenario switch
    {
        TestScenario.Lifecycle => "Full lifecycle",
        TestScenario.Upgrade => "Upgrade from a previous version",
        _ => "Install as people see it",
    };

    public static string Description(TestScenario scenario) => scenario switch
    {
        TestScenario.Lifecycle => "Installs, installs again over itself, repairs and uninstalls, checking detection, Installed apps, run time and leftovers.",
        TestScenario.Upgrade => "Installs a previous package first and this one over it, checking detection, the version, what's left of the old one and the uninstall.",
        _ => "Installs with every dialog showing, so you can see the welcome, progress and restart prompts.",
    };

    // The .wsb mappings must use the final host folders even when staging a build.
    internal static void WriteFiles(PackageProject project, string packageDir, string sandboxDir, string hostSandboxDir, Guid? buildId)
    {
        Directory.CreateDirectory(sandboxDir);
        Directory.CreateDirectory(Path.Combine(sandboxDir, "Results"));
        File.WriteAllText(Path.Combine(sandboxDir, "Run-Test.ps1"), RunnerScript, new UTF8Encoding(true));
        SandboxPrep.WriteTo(sandboxDir);
        File.WriteAllText(Path.Combine(sandboxDir, "Test-Detection.ps1"), DetectionTestGenerator.Script(project), new UTF8Encoding(true));
        if (DetectionScriptGenerator.ForProject(project) is { } detection)
        {
            File.WriteAllText(Path.Combine(sandboxDir, DetectionTestGenerator.DetectionScriptFileName), detection, new UTF8Encoding(true));
        }

        File.WriteAllText(Path.Combine(sandboxDir, "test-config.json"), TestConfigJson(project, buildId), new UTF8Encoding(false));
        foreach (var scenario in Scenarios)
        {
            File.WriteAllText(Path.Combine(sandboxDir, FileName(scenario)), Wsb(packageDir, hostSandboxDir, scenario), new UTF8Encoding(false));
        }
    }

    internal static IEnumerable<string> RetiredLaunchers(string packageDir, string sandboxDir)
    {
        // A rebuild can reuse a Sandbox folder with older launchers. Only remove
        // unchanged generated files so custom configurations and reports survive.
        foreach (var retired in new[] { "Install", "InstallUninstall" })
        {
            var path = Path.Combine(sandboxDir, $"Test-{retired}.wsb");
            var file = new FileInfo(path);
            if (file.Exists && file.Length < 64 * 1024 && File.ReadAllText(path) == Configuration(packageDir, sandboxDir, retired))
            {
                yield return path;
            }
        }
    }

    public static string TestConfigJson(PackageProject project, Guid? buildId = null)
    {
        // Only interpret a vendor exit code if we can attribute it to this installer.
        var install = project.Install.Main.FirstOrDefault(s => s.Enabled);
        var citrixWorkspace = project.Install.EnabledStepCount == 1 && install is { Type: "exe" }
            && project.Files.Any(f => f.Analysis is { Kind: InstallerKind.Exe, Framework: InstallerFramework.CitrixSetup } a
                && a.BestName.StartsWith("Citrix Workspace", StringComparison.OrdinalIgnoreCase)
                && InstallerSwitches.IsSameFile(install.Get("FilePath"), f));

        // Older projects copied the install command into Repair. Leave the saved steps intact.
        var duplicateRepair = citrixWorkspace && install is { Values.Count: 2, Condition.IsActive: false, ContinueOnError: false }
            && project.Repair.Pre.Count == 0 && project.Repair.Post.Count == 0
            && project.Repair.Main is [{ Type: "exe", Enabled: true, ContinueOnError: false, Note: "", Condition.IsActive: false } repair]
            && repair.Values.Count == 2 && repair.Get("FilePath") == install.Get("FilePath")
            && repair.Get("ArgumentList") == install.Get("ArgumentList");
        var config = new
        {
            buildId,
            appName = project.App.DisplayTitle,
            maxRuntimeMinutes = project.Intune.MaxRuntimeMinutes <= 0 ? 60 : project.Intune.MaxRuntimeMinutes,
            citrixWorkspace,
            duplicateRepair,
            hasRepair = project.Repair.EnabledStepCount > 0 && !duplicateRepair,
            returnCodes = project.Intune.ReturnCodes.Select(r => new { code = r.Code, type = r.Type }).ToList(),
            logPath = project.Toolkit.EffectiveLogPath,
            customLogName = project.Toolkit.CustomLogName.Trim(),
            logStyle = string.Equals(project.Toolkit.LogStyle, "Legacy", StringComparison.OrdinalIgnoreCase) ? "Legacy" : "CMTrace",
            compressLogs = project.Toolkit.CompressLogs,
            sandboxCheck = new { msi = SandboxPrep.CheckMsiFileName, productCode = SandboxPrep.CheckProductCode },
            hostWindows = WindowsBuild.ThisPc()?.ToString() ?? string.Empty,
        };
        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Check that all files needed by the two Sandbox launchers are available for this build.</summary>
    public static bool HasTestFiles(PackageProject project)
    {
        var output = project.Status.LastBuildOutput;
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        var folder = Path.Combine(output, "Sandbox");
        bool Exists(string file) => File.Exists(Path.Combine(folder, file));
        return File.Exists(Path.Combine(output, "Package", IntuneArtifacts.SetupFile))
            && File.Exists(Path.Combine(output, "Package", "Invoke-AppDeployToolkit.ps1"))
            && Exists("Run-Test.ps1") && Exists("Test-Detection.ps1")
            && Exists(SandboxPrep.ScriptFileName) && Exists(SandboxPrep.CheckMsiFileName)
            && (!project.Detection.Rules.Any(r => r.IsScriptBased) || Exists(DetectionTestGenerator.DetectionScriptFileName))
            && Scenarios.All(s => Exists(FileName(s)))
            && MatchesBuild(folder, project.Status.LastBuildId);
    }

    public static bool MatchesBuild(string sandboxDir, Guid? buildId)
    {
        try
        {
            using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(sandboxDir, "test-config.json")));
            var root = config.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!root.TryGetProperty("buildId", out var id) || id.ValueKind == JsonValueKind.Null)
            {
                return buildId is null;
            }

            return id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var found) && found == buildId;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public static string Wsb(string packageDir, string sandboxDir, TestScenario scenario) =>
        Configuration(packageDir, sandboxDir, scenario.ToString());

    private static string Configuration(string packageDir, string sandboxDir, string scenario) =>
        Configuration(packageDir, sandboxDir, null, $"Run-Test.ps1 -Scenario {scenario}");

    /// <summary>The upgrade test's configuration, which also shares the previous package read-only.</summary>
    internal static string UpgradeWsb(string packageDir, string sandboxDir, string previousPackageDir) =>
        Configuration(packageDir, sandboxDir, previousPackageDir, "Run-UpgradeTest.ps1");

    private static string Configuration(string packageDir, string sandboxDir, string? previousPackageDir, string command)
    {
        static XElement Mapped(string host, string sandbox, bool readOnly) => new("MappedFolder",
            new XElement("HostFolder", Path.GetFullPath(host)),
            new XElement("SandboxFolder", sandbox),
            new XElement("ReadOnly", readOnly ? "true" : "false"));
        var doc = new XElement("Configuration",
            new XElement("VGpu", "Enable"),
            new XElement("Networking", "Enable"),
            new XElement("MemoryInMB", MemoryInMB()),
            new XElement("MappedFolders",
                Mapped(packageDir, SandboxPackageFolder, readOnly: true),
                previousPackageDir is null ? null : Mapped(previousPackageDir, SandboxPreviousFolder, readOnly: true),
                Mapped(sandboxDir, SandboxToolsFolder, readOnly: false)),
            new XElement("LogonCommand",
                new XElement("Command", $"powershell.exe -ExecutionPolicy Bypass -NoProfile -File {SandboxToolsFolder}\\{command}")));
        return doc.ToString();
    }

    /// <summary>
    /// Memory to give Windows Sandbox: half of this computer's memory, between 4 GB (the sandbox's own default) and
    /// 8 GB. Installers run noticeably faster with more than the default.
    /// </summary>
    public static int MemoryInMB(long? totalBytes = null)
    {
        var total = totalBytes ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var half = total / 2 / (1024 * 1024);
        return (int)Math.Clamp(half, 4096, 8192);
    }

    /// <summary>Run-Test.ps1, for the full lifecycle and for an install as people see it.</summary>
    public const string RunnerScript = LifecycleStart + "\n" + RunnerFunctions + "\n" + RunnerSetup + "\n" + LifecycleBody + "\n" + RunnerEnd;

    /// <summary>The lifecycle runner's own start: its help, scenario and empty report.</summary>
    private const string LifecycleStart =
        """
        <#
        .SYNOPSIS
        Tests a PSAppDeployToolkit package in Windows Sandbox.

        .DESCRIPTION
        Gets Windows Sandbox ready to install apps and checks that it can, with a small test package. Then copies the
        package into the sandbox, as Intune copies it to a device, runs it, checks the result after each step and
        writes Results\<time>-<scenario>\results.json, with the toolkit logs and the logs installers wrote in Logs.
        Then it closes Windows Sandbox.
        Checks: exit code against the Intune return codes, run time against the Intune limit, detection, the
        Installed apps entry, the toolkit log, a second install, repair, uninstall and leftovers. After a failed
        install it skips the second install and the repair.

        .PARAMETER Scenario
        Lifecycle (install, install again, repair, uninstall) or Interactive.
        #>
        [CmdletBinding()]
        param
        (
            [ValidateSet('Lifecycle', 'Interactive')]
            [System.String]$Scenario = 'Lifecycle'
        )

        $ErrorActionPreference = 'Stop'
        $config = Get-Content -LiteralPath (Join-Path -Path $PSScriptRoot -ChildPath 'test-config.json') -Raw | ConvertFrom-Json
        . (Join-Path -Path $PSScriptRoot -ChildPath 'Test-Detection.ps1')
        $package = 'C:\Package\Invoke-AppDeployToolkit.exe'
        $resultsDir = Join-Path -Path $PSScriptRoot -ChildPath "Results\$(Get-Date -Format 'yyyyMMdd-HHmmss')-$Scenario"
        $null = New-Item -Path $resultsDir -ItemType Directory -Force
        $os = Get-CimInstance -ClassName Win32_OperatingSystem
        $report = [ordered]@{
            buildId = $config.buildId
            scenario = $Scenario
            appName = $config.appName
            started = (Get-Date).ToString('o')
            finished = $null
            heartbeat = $null
            computer = $env:COMPUTERNAME
            windows = "$($os.Caption) $($os.Version)"
            runs = [System.Collections.Generic.List[System.Object]]::new()
            checks = [System.Collections.Generic.List[System.Object]]::new()
            leftovers = [System.Collections.Generic.List[System.String]]::new()
            apps = [System.Collections.Generic.List[System.Object]]::new()
            logs = [System.Collections.Generic.List[System.String]]::new()
            sandbox = $null
        }

        """;

    /// <summary>What every runner uses to run a package, check it and compare the sandbox before and after.</summary>
    internal const string RunnerFunctions =
        """
        # The heartbeat tells Packwright the test is still going; a report that stops changing was cut short.
        function Save-Report
        {
            $report.heartbeat = (Get-Date).ToString('o')
            $script:lastSave = Get-Date
            $target = Join-Path -Path $resultsDir -ChildPath 'results.json'
            $temp = "$target.tmp"
            try
            {
                $json = $report | ConvertTo-Json -Depth 6
                [System.IO.File]::WriteAllText($temp, $json, [System.Text.UTF8Encoding]::new($true))
                Move-Item -LiteralPath $temp -Destination $target -Force
            }
            catch
            {
                try { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue } } catch { }
            }
        }

        function Update-Heartbeat
        {
            if (((Get-Date) - $script:lastSave).TotalSeconds -ge 30) { Save-Report }
        }

        # Packwright may be reading the report just as it's saved, so a last save that didn't work is tried again.
        function Save-FinishedReport
        {
            for ($try = 1; $try -le 10; $try++)
            {
                Save-Report
                try
                {
                    $saved = Get-Content -LiteralPath (Join-Path -Path $resultsDir -ChildPath 'results.json') -Raw -ErrorAction Stop | ConvertFrom-Json
                    if ($saved.finished) { return $true }
                }
                catch { }
                Start-Sleep -Seconds 1
            }
            return $false
        }

        # Shutting down Windows inside the sandbox closes its window too. Everything in it is lost, so the results have
        # to be saved first. It never shuts down a PC that runs this script outside Windows Sandbox.
        function Test-InSandbox { $env:USERNAME -eq 'WDAGUtilityAccount' }

        function Close-Sandbox([System.Boolean]$Saved)
        {
            if (-not (Test-InSandbox)) { return }
            if (-not $Saved)
            {
                Write-Host 'The results couldn''t be saved, so Windows Sandbox stays open. The checks above show what the test found.' -ForegroundColor Yellow
                return
            }

            # The toolkit's restart prompt stays open after the package ends, and this test is there to show it.
            if ($report.scenario -eq 'Interactive' -and (Get-Process -Name 'PSADT.ClientServer.Client*' -ErrorAction SilentlyContinue))
            {
                Write-Host 'Windows Sandbox closes after you answer the restart prompt.'
                while (Get-Process -Name 'PSADT.ClientServer.Client*' -ErrorAction SilentlyContinue) { Start-Sleep -Seconds 1 }
            }
            Write-Host 'Windows Sandbox closes in 10 seconds.'
            Start-Sleep -Seconds 10
            & shutdown.exe /s /f /t 0
        }

        function Add-Check([System.String]$Id, [System.String]$Title, [System.String]$Status, [System.String]$Detail, [System.String]$Run)
        {
            $report.checks.Add([pscustomobject]@{ id = $Id; title = $Title; status = $Status; detail = $Detail; run = $Run })
            $colour = switch ($Status) { 'passed' { 'Green' } 'warning' { 'Yellow' } 'failed' { 'Red' } default { 'Gray' } }
            Write-Host ("  [{0}] {1}. {2}" -f $Status, $Title, $Detail) -ForegroundColor $colour
            Save-Report
        }

        function Get-ConfiguredResultType([System.Int32]$Code)
        {
            foreach ($entry in $config.returnCodes)
            {
                if ($entry.code -eq $Code) { return [System.String]$entry.type }
            }
            return $null
        }

        # Every Installed apps entry, including the parts of bundles and updates that Installed apps hides.
        function Get-UninstallEntries
        {
            $paths = @(
                'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
                'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
                'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'
            )

            # Read only these values: one damaged value in any app's entry would otherwise stop the whole search.
            $values = 'DisplayName', 'DisplayVersion', 'Publisher', 'InstallLocation', 'DisplayIcon', 'WindowsInstaller', 'SystemComponent', 'ParentKeyName'
            foreach ($path in $paths)
            {
                Get-ItemProperty -Path $path -Name $values -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName } | ForEach-Object {
                    [pscustomobject]@{
                        key = $_.PSPath -replace '^.*::', ''
                        id = [System.String]$_.PSChildName
                        name = [System.String]$_.DisplayName
                        version = [System.String]$_.DisplayVersion
                        publisher = [System.String]$_.Publisher
                        installLocation = [System.String]$_.InstallLocation
                        icon = [System.String]$_.DisplayIcon
                        msi = ($_.WindowsInstaller -eq 1)
                        hidden = ($_.SystemComponent -eq 1 -or [System.Boolean]$_.ParentKeyName)
                    }
                }
            }
        }

        # The app's main program and its file version, going by the icon the app shows in Installed apps.
        function Get-MainProgram([System.String]$Icon)
        {
            try
            {
                $path = [System.Environment]::ExpandEnvironmentVariables(($Icon -replace ',\s*-?\d+\s*$', '').Trim().Trim('"'))
                $file = [System.IO.Path]::GetFileName($path)
                if ($file -notlike '*.exe' -or $file -match '^(unins|uninst|unwise|setup|install)' -or $path -match '\\(Package Cache|Windows\\Installer)\\') { return $null }
                $info = (Get-Item -LiteralPath $path -ErrorAction Stop).VersionInfo
                return [pscustomobject]@{ path = $path; version = ('{0}.{1}.{2}.{3}' -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart) }
            }
            catch
            {
                return $null
            }
        }

        # The folders MSI apps have files in, by product code. Windows Installer records them for each app, so this also finds
        # a plug-in's files in another app's folder.
        function Get-AppFolders([System.String[]]$ProductCodes)
        {
            $folders = @{}
            $packed = @{}
            foreach ($code in $ProductCodes)
            {
                $guid = [System.Guid]::Empty
                if (-not [System.Guid]::TryParse($code, [ref]$guid)) { continue }

                # Windows Installer writes a product code with the digits of each part turned around.
                $digits = $guid.ToString('N').ToUpperInvariant()
                $order = @(7..0) + @(11..8) + @(15..12) + @(for ($i = 16; $i -lt 32; $i += 2) { $i + 1; $i })
                $packed[$code] = -join ($order | ForEach-Object { $digits[$_] })
                $folders[$code] = [System.Collections.Generic.SortedSet[System.String]]::new([System.StringComparer]::OrdinalIgnoreCase)
            }
            if ($packed.Count -eq 0) { return $folders }

            $machine = $null
            $users = $null
            try
            {
                $machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64')
                $users = $machine.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData')
                if (-not $users) { return $folders }
                foreach ($user in $users.GetSubKeyNames())
                {
                    $components = $null
                    try
                    {
                        $components = $users.OpenSubKey("$user\Components")
                        if (-not $components) { continue }
                        foreach ($name in $components.GetSubKeyNames())
                        {
                            $component = $null
                            try
                            {
                                $component = $components.OpenSubKey($name)
                                if (-not $component) { continue }
                                foreach ($code in $packed.Keys)
                                {
                                    # A shared file has a question mark for the colon. Registry keys start with a number.
                                    $file = [System.String]$component.GetValue($packed[$code]) -replace '^([A-Za-z])\?', '$1:'
                                    if ($file -match '^[A-Za-z]:\\.*\\') { $null = $folders[$code].Add($file.Substring(0, $file.LastIndexOf('\'))) }
                                }
                            }
                            catch { }
                            finally { if ($component) { $component.Dispose() } }
                        }
                    }
                    catch { }
                    finally { if ($components) { $components.Dispose() } }
                }
            }
            catch
            {
                Write-Host "Windows Installer's records couldn't be read: $($_.Exception.Message)"
            }
            finally
            {
                if ($users) { $users.Dispose() }
                if ($machine) { $machine.Dispose() }
            }
            return $folders
        }

        # Adds those folders to the apps in the report that the uninstall didn't remove.
        function Add-AppFolders
        {
            $still = @($report.apps | Where-Object { $_.msi -and $_.removed -eq $false })
            $folders = Get-AppFolders -ProductCodes @($still | ForEach-Object { $_.key })
            foreach ($app in $still)
            {
                if ($folders.ContainsKey($app.key)) { $app.folders = @($folders[$app.key] | Select-Object -First 200) }
            }
        }

        function Get-InstalledApps
        {
            Get-UninstallEntries | Where-Object { -not $_.hidden } | ForEach-Object { [pscustomobject]@{ key = $_.key; name = "$($_.name) $($_.version)".Trim() } }
        }

        function Add-SnapshotItem($List, $Item)
        {
            # Folders end with a backslash, so Packwright can tell them from files.
            if ($Item.PSIsContainer) { $List.Add($Item.FullName + '\') } else { $List.Add($Item.FullName) }
        }

        function Add-SnapshotChildren($List, [System.String]$Folder)
        {
            Get-ChildItem -LiteralPath $Folder -Force -ErrorAction SilentlyContinue | ForEach-Object { Add-SnapshotItem $List $_ }
        }

        function Get-Snapshot
        {
            # Two levels deep where apps install, one level on the desktops, all of the Start menu.
            $files = [System.Collections.Generic.List[System.String]]::new()
            foreach ($root in @($env:ProgramFiles, ${env:ProgramFiles(x86)}, "$env:ProgramData\Package Cache"))
            {
                if (-not $root -or -not (Test-Path -LiteralPath $root)) { continue }
                foreach ($item in Get-ChildItem -LiteralPath $root -Force -ErrorAction SilentlyContinue)
                {
                    Add-SnapshotItem $files $item
                    if ($item.PSIsContainer) { Add-SnapshotChildren $files $item.FullName }
                }
            }
            foreach ($item in Get-ChildItem -LiteralPath $env:ProgramData -Directory -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -notin 'Microsoft', 'Packages', 'Package Cache', 'USOShared', 'USOPrivate', 'regid.1991-06.com.microsoft', 'ssh', 'SoftwareDistribution' })
            {
                Add-SnapshotItem $files $item
                Add-SnapshotChildren $files $item.FullName
            }
            foreach ($desktop in @("$env:PUBLIC\Desktop", [System.Environment]::GetFolderPath('Desktop')))
            {
                if ($desktop -and (Test-Path -LiteralPath $desktop)) { Add-SnapshotChildren $files $desktop }
            }
            foreach ($startMenu in @("$env:ProgramData\Microsoft\Windows\Start Menu\Programs", "$env:APPDATA\Microsoft\Windows\Start Menu\Programs"))
            {
                Get-ChildItem -LiteralPath $startMenu -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object { Add-SnapshotItem $files $_ }
            }

            # The user's profile, for what the app, or the program it starts, writes for the user.
            foreach ($root in @($env:APPDATA, $env:LOCALAPPDATA, (Join-Path -Path $env:USERPROFILE -ChildPath 'AppData\LocalLow')))
            {
                if (-not $root -or -not (Test-Path -LiteralPath $root)) { continue }
                foreach ($item in Get-ChildItem -LiteralPath $root -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -notin 'Microsoft', 'Packages', 'Temp' })
                {
                    Add-SnapshotItem $files $item
                    if ($item.PSIsContainer -and -not ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) { Add-SnapshotChildren $files $item.FullName }
                }
            }

            $registry = [System.Collections.Generic.List[System.String]]::new()
            foreach ($root in 'HKLM:\SOFTWARE', 'HKLM:\SOFTWARE\WOW6432Node', 'HKCU:\Software')
            {
                foreach ($key in Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -notin 'Microsoft', 'Classes', 'WOW6432Node', 'Policies', 'RegisteredApplications', 'AppDataLow' })
                {
                    $registry.Add($key.Name)
                    Get-ChildItem -LiteralPath $key.PSPath -ErrorAction SilentlyContinue | ForEach-Object { $registry.Add($_.Name) }
                }
            }

            [pscustomobject]@{
                files = $files
                registry = $registry
                services = @(Get-Service -ErrorAction SilentlyContinue | ForEach-Object { "Service: $($_.Name)" })
                tasks = @(Get-ScheduledTask -ErrorAction SilentlyContinue | ForEach-Object { "Scheduled task: $($_.TaskPath)$($_.TaskName)" })
            }
        }

        function Compare-Snapshot($Before, $After)
        {
            foreach ($part in 'files', 'registry', 'services', 'tasks')
            {
                $old = [System.Collections.Generic.HashSet[System.String]]::new([System.String[]]@($Before.$part), [System.StringComparer]::OrdinalIgnoreCase)
                @($After.$part) | Where-Object { -not $old.Contains($_) }
            }
        }

        function Test-RestartPending
        {
            (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') -or
            (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') -or
            [System.Boolean](Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name PendingFileRenameOperations -ErrorAction SilentlyContinue)
        }

        function Invoke-Deployment([System.String]$DeploymentType, [System.String]$DeployMode, [System.String]$Run)
        {
            Write-Host "$Run ($DeploymentType, $DeployMode)" -ForegroundColor Cyan
            $start = Get-Date
            $logOffsets = Get-ToolkitLogOffsets

            # Waits for the package itself, as Intune does, not for programs it leaves running. A package still
            # running well past Intune's limit is stopped, so a stuck install can't hold the test forever.
            $process = Start-Process -FilePath $package -ArgumentList "-DeploymentType $DeploymentType -DeployMode $DeployMode" -PassThru
            $null = $process.Handle
            $limitMinutes = [System.Int32]$config.maxRuntimeMinutes + 15
            $done = $false
            while (-not $done -and ((Get-Date) - $start).TotalMinutes -lt $limitMinutes)
            {
                $done = $process.WaitForExit(15000)
                Update-Heartbeat
            }
            $seconds = [System.Math]::Round(((Get-Date) - $start).TotalSeconds)
            Save-InstallerLogs -Since $runStart -Destination $installerLogs -Copied $copiedLogs
            if (-not $done)
            {
                try { $process.Kill() } catch { }
                $report.runs.Add([pscustomobject]@{ run = $Run; deploymentType = $DeploymentType; deployMode = $DeployMode; exitCode = $null; result = 'timedOut'; seconds = $seconds; started = $start.ToString('o') })
                Add-Check -Id "$Run-exit" -Title "$Run finished" -Status 'failed' -Detail "Still running after $limitMinutes minutes, so the test stopped it. Intune stops a package after $($config.maxRuntimeMinutes) minutes. The logs show what it was doing." -Run $Run
                Test-Detected -Run $Run -Expected ($DeploymentType -ne 'Uninstall')
                return 'failed'
            }
            $code = $process.ExitCode
            $type = Get-ConfiguredResultType -Code $code
            # Citrix CTX695019. Check detection once and keep the original code in the report.
            $detection = Get-DetectionResult
            $alreadyCurrent = -not $type -and $config.citrixWorkspace -and $Run -eq 'Reinstall' -and $code -eq 40032 -and $detection.detected
            if ($alreadyCurrent) { $type = 'success' }
            elseif (-not $type) { $type = 'failed' }
            $report.runs.Add([pscustomobject]@{ run = $Run; deploymentType = $DeploymentType; deployMode = $DeployMode; exitCode = $code; result = $type; seconds = $seconds; started = $start.ToString('o') })

            $meaning = switch ($type) { 'success' { 'success' } 'softReboot' { 'success, restart needed' } 'hardReboot' { 'success, the device restarts' } 'retry' { 'Intune tries again later' } default { 'failure' } }
            if ($alreadyCurrent) { $meaning = 'Citrix Workspace is already up to date' }
            $status = switch ($type) { 'success' { 'passed' } 'softReboot' { 'passed' } 'hardReboot' { 'warning' } 'retry' { 'warning' } default { 'failed' } }
            Add-Check -Id "$Run-exit" -Title "$Run finished" -Status $status -Detail "Exit code $code ($meaning) after $seconds s." -Run $Run

            if ($DeployMode -ne 'Interactive')
            {
                $limit = [System.Int32]$config.maxRuntimeMinutes * 60
                $timeStatus = if ($seconds -le $limit) { 'passed' } else { 'failed' }
                Add-Check -Id "$Run-time" -Title "$Run fits Intune's time limit" -Status $timeStatus -Detail "Took $seconds s of the $($config.maxRuntimeMinutes)-minute limit." -Run $Run
            }

            Test-ToolkitLog -Run $Run -Since $start -BeforeOffsets $logOffsets
            Test-Detected -Run $Run -Expected ($DeploymentType -ne 'Uninstall') -Detection $detection
            return $type
        }

        # Intune copies a package to the device before it runs it, so the test does too. Running it from the folder
        # shared with the PC reads every file across that share again in each run.
        function Copy-PackageToSandbox([System.String]$Folder = 'Packwright')
        {
            $source = Split-Path -Path $package -Parent
            $target = Join-Path -Path $env:SystemRoot -ChildPath "IMECache\$Folder"
            Write-Host 'Copying the package into Windows Sandbox' -ForegroundColor Cyan
            $watch = [System.Diagnostics.Stopwatch]::StartNew()
            $null = & robocopy.exe $source $target /E /MT:16 /R:1 /W:1 /NFL /NDL /NJH /NJS /NP
            if ($LASTEXITCODE -ge 8)
            {
                Write-Host "Couldn't copy the package (robocopy exit code $LASTEXITCODE), so it runs from $source." -ForegroundColor Yellow
                return $package
            }
            $report.sandbox.packageCopySeconds = [System.Math]::Round($watch.Elapsed.TotalSeconds, 1)
            Join-Path -Path $target -ChildPath (Split-Path -Path $package -Leaf)
        }

        # The toolkit's log folders, with the package's own log folder when it sets one.
        function Get-ToolkitLogFolders
        {
            $folders = [System.Collections.Generic.List[System.String]]::new()
            $folders.Add("$env:ProgramData\Microsoft\IntuneManagementExtension\Logs")
            $folders.Add("$env:WinDir\Logs\Software")
            $folders.Add("$env:ProgramData\Logs\Software")
            if ($config.logPath)
            {
                try
                {
                    $toolkitVars = [System.Collections.Hashtable]::new([System.StringComparer]::OrdinalIgnoreCase)
                    $toolkitVars['envWinDir'] = $env:WinDir
                    $toolkitVars['envSystemRoot'] = $env:SystemRoot
                    $toolkitVars['envSystemDrive'] = $env:SystemDrive
                    $toolkitVars['envProgramData'] = $env:ProgramData
                    $toolkitVars['envAllUsersProfile'] = $env:ALLUSERSPROFILE
                    $toolkitVars['envProgramFiles'] = $env:ProgramFiles
                    $toolkitVars['envProgramFilesX86'] = ${env:ProgramFiles(x86)}
                    $toolkitVars['envCommonProgramFiles'] = $env:CommonProgramFiles
                    $toolkitVars['envCommonProgramFilesX86'] = ${env:CommonProgramFiles(x86)}
                    $toolkitVars['envLocalAppData'] = $env:LOCALAPPDATA
                    $toolkitVars['envAppData'] = $env:APPDATA
                    $toolkitVars['envTemp'] = $env:TEMP
                    $toolkitVars['envPublic'] = $env:PUBLIC
                    $expanded = [System.Text.RegularExpressions.Regex]::Replace([System.String]$config.logPath, '\$\{env:([^}]+)\}|\$env:([A-Za-z_][A-Za-z0-9_]*)|\$(env[A-Za-z0-9_]+)', {
                        param($m)
                        if ($m.Groups[1].Success) { $v = [System.Environment]::GetEnvironmentVariable($m.Groups[1].Value); if ($null -ne $v) { return $v } }
                        elseif ($m.Groups[2].Success) { $v = [System.Environment]::GetEnvironmentVariable($m.Groups[2].Value); if ($null -ne $v) { return $v } }
                        elseif ($m.Groups[3].Success -and $toolkitVars.ContainsKey($m.Groups[3].Value)) { $v = $toolkitVars[$m.Groups[3].Value]; if ($null -ne $v) { return [System.String]$v } }
                        return $m.Value
                    }, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
                    $custom = [System.Environment]::ExpandEnvironmentVariables($expanded).TrimEnd('\')
                    if ($custom -and -not ($folders -contains $custom)) { $folders.Add($custom) }
                }
                catch { }
            }
            return $folders.ToArray()
        }

        function Get-ToolkitFiles([System.String]$Filter)
        {
            foreach ($folder in Get-ToolkitLogFolders)
            {
                if (Test-Path -LiteralPath $folder -PathType Container)
                {
                    Get-ChildItem -LiteralPath $folder -Filter $Filter -Recurse -File -ErrorAction SilentlyContinue
                }
            }
        }

        function Get-ToolkitLogOffsets
        {
            $offsets = @{}
            foreach ($file in @(Get-ToolkitFiles -Filter '*.log'))
            {
                $offsets[$file.FullName] = [System.Int64]$file.Length
            }
            return $offsets
        }

        function Read-LogSlice([System.String]$Path, [System.Int64]$Offset = 0)
        {
            $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]'ReadWrite, Delete')
            try
            {
                if ($Offset -gt 0 -and $stream.Length -ge $Offset)
                {
                    $null = $stream.Seek($Offset, [System.IO.SeekOrigin]::Begin)
                }
                $reader = [System.IO.StreamReader]::new($stream, [System.Text.Encoding]::UTF8, $true)
                try { return $reader.ReadToEnd() }
                finally { $reader.Dispose() }
            }
            finally
            {
                $stream.Dispose()
            }
        }

        function Read-CompressedToolkitLog([System.DateTime]$Since, [System.String]$CustomLog, [System.String]$CustomBase)
        {
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zips = @(Get-ToolkitFiles -Filter '*.zip' |
                Where-Object { $_.LastWriteTime -ge $Since.AddSeconds(-5) } |
                Sort-Object -Property LastWriteTime -Descending)
            foreach ($zip in $zips)
            {
                $archive = $null
                try
                {
                    $archive = [System.IO.Compression.ZipFile]::OpenRead($zip.FullName)
                    $entries = @($archive.Entries | Where-Object { $_.Name -like '*.log' })
                    $match = $entries | Where-Object {
                        if ($CustomLog) { $_.Name -eq $CustomLog -or ($CustomBase -and $_.Name.StartsWith($CustomBase, [System.StringComparison]::OrdinalIgnoreCase)) -or $_.Name -match 'PSAppDeployToolkit' }
                        else { $_.Name -match 'PSAppDeployToolkit' }
                    } | Select-Object -First 1
                    if (-not $match) { $match = $entries | Select-Object -First 1 }
                    if ($match)
                    {
                        $reader = [System.IO.StreamReader]::new($match.Open(), [System.Text.Encoding]::UTF8, $true)
                        try
                        {
                            return [pscustomobject]@{ Name = "$($zip.Name)/$($match.Name)"; Text = $reader.ReadToEnd() }
                        }
                        finally { $reader.Dispose() }
                    }
                }
                catch { }
                finally { if ($null -ne $archive) { $archive.Dispose() } }
            }
            return $null
        }

        function Test-ToolkitLog([System.String]$Run, [System.DateTime]$Since, [System.Collections.Hashtable]$BeforeOffsets = $null)
        {
            $customLog = if ($config.customLogName) { [System.String]$config.customLogName } else { '' }
            $customBase = if ($customLog) { [System.IO.Path]::GetFileNameWithoutExtension($customLog) } else { '' }
            $isLegacy = ([System.String]$config.logStyle -eq 'Legacy')
            $log = @(Get-ToolkitFiles -Filter '*.log' |
                Where-Object {
                    $_.LastWriteTime -ge $Since.AddSeconds(-5) -and
                    $(if ($customLog) { $_.Name -eq $customLog -or ($customBase -and $_.Name.StartsWith($customBase, [System.StringComparison]::OrdinalIgnoreCase)) -or $_.Name -match 'PSAppDeployToolkit' } else { $_.Name -match 'PSAppDeployToolkit' })
                } |
                Sort-Object -Property @{ Expression = { if ($customLog -and ($_.Name -eq $customLog -or ($customBase -and $_.Name.StartsWith($customBase, [System.StringComparison]::OrdinalIgnoreCase)))) { 0 } else { 1 } }; Ascending = $true }, @{ Expression = { $_.LastWriteTime }; Descending = $true }) |
                Select-Object -First 1

            $text = $null
            $logName = $null
            if ($log)
            {
                $offset = if ($null -ne $BeforeOffsets -and $BeforeOffsets.ContainsKey($log.FullName)) { [System.Int64]$BeforeOffsets[$log.FullName] } else { 0L }
                $text = Read-LogSlice -Path $log.FullName -Offset $offset
                $logName = $log.Name
            }
            else
            {
                $archived = Read-CompressedToolkitLog -Since $Since -CustomLog $customLog -CustomBase $customBase
                if ($archived)
                {
                    $text = $archived.Text
                    $logName = $archived.Name
                }
            }

            if ($null -eq $text)
            {
                Add-Check -Id "$Run-log" -Title "Toolkit log for $($Run.ToLowerInvariant())" -Status 'warning' -Detail 'No toolkit log was written.' -Run $Run
                return
            }

            $useLegacy = $isLegacy -or ($text -notmatch '<!\[LOG\[' -and $text -match '(?m)\[(?:Error|Warning)\]\s*::')
            if ($useLegacy)
            {
                $errors = ([System.Text.RegularExpressions.Regex]::Matches($text, '(?m)\[Error\]\s*::')).Count
                $warnings = ([System.Text.RegularExpressions.Regex]::Matches($text, '(?m)\[Warning\]\s*::')).Count
            }
            else
            {
                $errors = ([System.Text.RegularExpressions.Regex]::Matches($text, 'type="3"')).Count
                $warnings = ([System.Text.RegularExpressions.Regex]::Matches($text, 'type="2"')).Count
            }
            $status = if ($errors -gt 0 -or $warnings -gt 0) { 'warning' } else { 'passed' }
            Add-Check -Id "$Run-log" -Title "Toolkit log for $($Run.ToLowerInvariant())" -Status $status -Detail "$errors errors and $warnings warnings in $logName." -Run $Run
        }

        function Get-DetectionResult
        {
            try { Test-PackwrightDetection }
            catch { [pscustomobject]@{ detected = $false; rules = @([pscustomobject]@{ rule = 'Detection'; passed = $false; detail = "The check stopped with an error: $($_.Exception.Message)" }) } }
        }

        function Test-Detected([System.String]$Run, [System.Boolean]$Expected, $Detection = (Get-DetectionResult))
        {
            $detail = (@($detection.rules) | ForEach-Object { "$(if ($_.passed) { 'Met' } else { 'Not met' }): $($_.rule). $($_.detail)" }) -join ' '
            if (-not $detail) { $detail = 'The package has no detection rules.' }
            if ($Expected)
            {
                $status = if ($detection.detected) { 'passed' } else { 'failed' }
                Add-Check -Id "$Run-detect" -Title "Intune detects the app after $($Run.ToLowerInvariant())" -Status $status -Detail $detail -Run $Run
            }
            else
            {
                $status = if (-not $detection.detected) { 'passed' } else { 'failed' }
                Add-Check -Id "$Run-detect" -Title 'Intune no longer detects the app' -Status $status -Detail $detail -Run $Run
            }
        }

        """;

    /// <summary>Gets Windows Sandbox ready and checks it can install apps. A runner's body goes inside its last block.</summary>
    internal const string RunnerSetup =
        """
        $logTarget = Join-Path -Path $resultsDir -ChildPath 'Logs'
        $installerLogs = Join-Path -Path $logTarget -ChildPath 'Installers'
        $null = New-Item -Path $logTarget -ItemType Directory -Force
        try { $null = Start-Transcript -LiteralPath (Join-Path -Path $logTarget -ChildPath 'Packwright transcript.txt') -Force } catch { }
        $runStart = Get-Date
        $copiedLogs = @{}

        $script:lastSave = Get-Date
        try
        {
            Write-Host 'Getting Windows Sandbox ready to install apps' -ForegroundColor Cyan
            . (Join-Path -Path $PSScriptRoot -ChildPath 'Prepare-Sandbox.ps1')
            $report.sandbox = Initialize-Sandbox -HostWindows ([System.String]$config.hostWindows)
            Save-Report
            $sandboxReady = $true
            if ($config.sandboxCheck)
            {
                $check = Test-SandboxInstall -MsiPath (Join-Path -Path $PSScriptRoot -ChildPath $config.sandboxCheck.msi) -ProductCode $config.sandboxCheck.productCode -OnWait { Update-Heartbeat }
                $report.sandbox.selfTest = $check
                switch ($check.outcome)
                {
                    'Passed' { Add-Check -Id 'sandbox-check' -Title 'Windows Sandbox can install apps' -Status 'passed' -Detail "A small test package installed in $($check.installSeconds) s and was removed in $($check.uninstallSeconds) s." -Run 'Sandbox' }
                    'Slow' { Add-Check -Id 'sandbox-check' -Title 'Windows Sandbox can install apps' -Status 'warning' -Detail "A small test package took $($check.installSeconds) s to install, so run times here are longer than on a normal PC." -Run 'Sandbox' }
                    'Missing' { }
                    default
                    {
                        $sandboxReady = $false
                        $why = switch ($check.outcome) { 'TimedOut' { 'It didn''t finish installing in 10 minutes.' } 'NotRegistered' { 'It installed but didn''t appear in Installed apps.' } default { if ($check.detail) { $check.detail } else { "Exit code $($check.exitCode)." } } }
                        Add-Check -Id 'sandbox-check' -Title 'Windows Sandbox can install apps' -Status 'failed' -Detail "A small test package couldn't be installed, so the package wasn't tried. $why The logs show what Windows Installer reported." -Run 'Sandbox'
                    }
                }
            }
            if ([string]$report.sandbox.smartAppControl -like 'Failed*')
            {
                Add-Check -Id 'sandbox-slow-check' -Title 'Smart App Control check' -Status 'warning' -Detail 'Packwright couldn''t turn off the check that makes each Windows Installer package wait for minutes in Windows Sandbox, so run times here are longer than on a normal PC.' -Run 'Sandbox'
            }
            if ([string]$report.sandbox.internet -ne 'Reachable')
            {
                Add-Check -Id 'sandbox-internet' -Title 'Internet in Windows Sandbox' -Status 'warning' -Detail 'The sandbox couldn''t reach the internet. Installers that download prerequisites, such as WebView2 or .NET, fail or wait.' -Run 'Sandbox'
            }

            if ($sandboxReady)
            {
        """;

    /// <summary>Installs, installs again, repairs and uninstalls the package.</summary>
    private const string LifecycleBody =
        """
                $package = Copy-PackageToSandbox
                $before = Get-Snapshot
                $appsBefore = @(Get-InstalledApps | ForEach-Object { $_.key })
                $entriesBefore = @(Get-UninstallEntries | ForEach-Object { $_.key })
                $mode = if ($Scenario -eq 'Interactive') { 'Interactive' } else { 'Silent' }

                $installed = Invoke-Deployment -DeploymentType 'Install' -DeployMode $mode -Run 'Install'
                $added = @(Get-InstalledApps | Where-Object { $appsBefore -notcontains $_.key })

                # Everything the install added to Installed apps, so Packwright can tell runtimes and add-ons apart.
                $addedEntries = @(Get-UninstallEntries | Where-Object { $entriesBefore -notcontains $_.key })
                foreach ($entry in $addedEntries)
                {
                    $program = Get-MainProgram -Icon $entry.icon
                    $report.apps.Add([pscustomobject]@{ key = $entry.id; path = $entry.key; name = $entry.name; version = $entry.version; publisher = $entry.publisher; installLocation = $entry.installLocation; mainFile = [System.String]$program.path; mainFileVersion = [System.String]$program.version; msi = $entry.msi; hidden = $entry.hidden; removed = $null; folders = @() })
                }
                if ($added.Count -gt 0)
                {
                    Add-Check -Id 'install-apps' -Title 'Shows in Installed apps' -Status 'passed' -Detail ("Added: {0}." -f (($added | ForEach-Object { $_.name }) -join ', ')) -Run 'Install'
                }
                else
                {
                    Add-Check -Id 'install-apps' -Title 'Shows in Installed apps' -Status 'warning' -Detail 'Nothing new appeared in Installed apps, so people can''t see or remove it there.' -Run 'Install'
                }

                $afterInstall = Get-Snapshot
                $shortcuts = @(Compare-Snapshot -Before $before -After $afterInstall | Where-Object { $_ -like '*.lnk' })
                if ($shortcuts.Count -gt 0)
                {
                    Add-Check -Id 'install-shortcuts' -Title 'Shortcuts created' -Status 'info' -Detail (($shortcuts | ForEach-Object { Split-Path -Path $_ -Leaf }) -join ', ') -Run 'Install'
                }
                if (Test-RestartPending)
                {
                    Add-Check -Id 'install-restart' -Title 'Restart needed' -Status 'info' -Detail 'Windows reports a pending restart after the install.' -Run 'Install'
                }

                if ($Scenario -eq 'Lifecycle')
                {
                    # After a failed install, a second install and a repair only repeat the failure. Go straight to
                    # the uninstall, which still shows what a failed install leaves behind.
                    if ($installed -eq 'failed')
                    {
                        Add-Check -Id 'reinstall-exit' -Title 'Reinstall skipped' -Status 'skipped' -Detail 'The install failed, so the test went straight to the uninstall.' -Run 'Reinstall'
                        Add-Check -Id 'repair-exit' -Title 'Repair skipped' -Status 'skipped' -Detail 'The install failed, so the test went straight to the uninstall.' -Run 'Repair'
                    }
                    else
                    {
                        $null = Invoke-Deployment -DeploymentType 'Install' -DeployMode 'Silent' -Run 'Reinstall'
                        if ($config.hasRepair)
                        {
                            $null = Invoke-Deployment -DeploymentType 'Repair' -DeployMode 'Silent' -Run 'Repair'
                        }
                        elseif ($config.duplicateRepair)
                        {
                            Add-Check -Id 'repair-exit' -Title 'Repair skipped' -Status 'skipped' -Detail 'The repair command repeats the Citrix Workspace install command already tested by Reinstall.' -Run 'Repair'
                        }
                        else
                        {
                            Add-Check -Id 'repair-exit' -Title 'Repair skipped' -Status 'skipped' -Detail 'The package has no enabled repair steps.' -Run 'Repair'
                        }
                    }

                    $null = Invoke-Deployment -DeploymentType 'Uninstall' -DeployMode 'Silent' -Run 'Uninstall'
                    $remaining = @($added | Where-Object { $key = $_.key; @(Get-InstalledApps | Where-Object { $_.key -eq $key }).Count -gt 0 })
                    $entriesAfter = @(Get-UninstallEntries | ForEach-Object { $_.key })
                    for ($i = 0; $i -lt $addedEntries.Count; $i++)
                    {
                        $report.apps[$i].removed = -not ($entriesAfter -contains $addedEntries[$i].key)
                    }
                    Add-AppFolders
                    if ($remaining.Count -eq 0)
                    {
                        Add-Check -Id 'uninstall-apps' -Title 'Removed from Installed apps' -Status 'passed' -Detail 'Every entry the install added is gone.' -Run 'Uninstall'
                    }
                    else
                    {
                        Add-Check -Id 'uninstall-apps' -Title 'Removed from Installed apps' -Status 'failed' -Detail ("Still listed: {0}." -f (($remaining | ForEach-Object { $_.name }) -join ', ')) -Run 'Uninstall'
                    }

                    $leftovers = @(Compare-Snapshot -Before $before -After (Get-Snapshot))
                    $leftovers | Select-Object -First 1000 | ForEach-Object { $report.leftovers.Add($_) }
                    if ($leftovers.Count -eq 0)
                    {
                        Add-Check -Id 'uninstall-leftovers' -Title 'Uninstall leaves nothing behind' -Status 'passed' -Detail 'No new files, folders, registry keys, services or scheduled tasks remain.' -Run 'Uninstall'
                    }
                    else
                    {
                        Add-Check -Id 'uninstall-leftovers' -Title 'Uninstall leaves nothing behind' -Status 'warning' -Detail "$($leftovers.Count) items remain, for example $($leftovers[0])." -Run 'Uninstall'
                    }
                }
        """;

    /// <summary>Closes the last block, collects the logs, finishes the report and closes Windows Sandbox.</summary>
    internal const string RunnerEnd =
        """
            }
        }
        catch
        {
            $where = if ($_.InvocationInfo -and $_.InvocationInfo.ScriptName) { " ($([System.IO.Path]::GetFileName($_.InvocationInfo.ScriptName)) line $($_.InvocationInfo.ScriptLineNumber))" } else { '' }
            Add-Check -Id 'test-error' -Title 'Test finished' -Status 'failed' -Detail "The test stopped early with an error$($where): $($_.Exception.Message)" -Run 'Sandbox'
        }

        $ErrorActionPreference = 'Continue'
        try { Save-InstallerLogs -Since $runStart -Destination $installerLogs -Copied $copiedLogs } catch { }
        try { Save-InstallerEvents -Since $runStart -Destination $installerLogs } catch { }
        foreach ($folder in Get-ToolkitLogFolders)
        {
            if (Test-Path -LiteralPath $folder -PathType Container)
            {
                foreach ($item in @(Get-ChildItem -LiteralPath $folder -ErrorAction SilentlyContinue))
                {
                    Copy-Item -LiteralPath $item.FullName -Destination $logTarget -Recurse -Force -ErrorAction SilentlyContinue
                }
            }
        }
        Get-ChildItem -LiteralPath $logTarget -File -Recurse -ErrorAction SilentlyContinue | ForEach-Object { $report.logs.Add($_.FullName.Substring($resultsDir.Length + 1)) }

        $report.finished = (Get-Date).ToString('o')
        $saved = Save-FinishedReport
        try { Stop-Transcript | Out-Null } catch { }
        $failed = @($report.checks | Where-Object { $_.status -eq 'failed' }).Count
        $warned = @($report.checks | Where-Object { $_.status -eq 'warning' }).Count
        Write-Host ''
        Write-Host "Finished: $failed failed, $warned warnings. Packwright shows the full results." -ForegroundColor $(if ($failed) { 'Red' } elseif ($warned) { 'Yellow' } else { 'Green' })
        Close-Sandbox -Saved $saved
        """;
}
