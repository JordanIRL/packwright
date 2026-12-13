using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Packwright.Core.Catalog;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>An entry in Windows "Installed apps", as recorded by a test run.</summary>
public sealed class InstalledAppEntry
{
    public string Key { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string DisplayVersion { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
    public string UninstallString { get; set; } = string.Empty;
    public string QuietUninstallString { get; set; } = string.Empty;
    public string InstallLocation { get; set; } = string.Empty;
    public bool WindowsInstaller { get; set; }
    public string ProductCode { get; set; } = string.Empty;
}

/// <summary>One set of switches tried by the switch finder.</summary>
public sealed class SwitchAttempt
{
    public string Label { get; set; } = string.Empty;
    public string Install { get; set; } = string.Empty;
    public string Uninstall { get; set; } = string.Empty;

    /// <summary>Installed, NoChange, Failed, WaitingForInput, TimedOut or FailedToStart.</summary>
    public string Outcome { get; set; } = string.Empty;

    public int? ExitCode { get; set; }
    public double Seconds { get; set; }

    /// <summary>Title of the window that was waiting for an answer.</summary>
    public string Window { get; set; } = string.Empty;

    /// <summary>Screenshot file name, relative to the results folder.</summary>
    public string Screenshot { get; set; } = string.Empty;

    public List<InstalledAppEntry> NewApps { get; set; } = [];

    public string UninstallCommand { get; set; } = string.Empty;

    /// <summary>Removed, StillInstalled, Failed, WaitingForInput, TimedOut, NotTried.</summary>
    public string UninstallOutcome { get; set; } = "NotTried";

    public int? UninstallExitCode { get; set; }

    [JsonIgnore] public bool Installed => Outcome == "Installed";
    [JsonIgnore] public bool Removed => UninstallOutcome == "Removed";

    [JsonIgnore]
    public string OutcomeText => Outcome switch
    {
        "Installed" => $"Installed silently in {Seconds:0} s",
        "NoChange" => $"Finished with exit code {ExitCode}, but nothing appeared in Installed apps",
        "Failed" => $"Failed with exit code {ExitCode}",
        "WaitingForInput" => string.IsNullOrWhiteSpace(Window) ? "Stopped: a window was waiting for an answer" : $"Stopped: \"{Window}\" was waiting for an answer",
        "TimedOut" => $"Stopped after {Seconds:0} s without finishing",
        "FailedToStart" => "The installer couldn't be started",
        _ => Outcome,
    };

    [JsonIgnore]
    public string UninstallOutcomeText => UninstallOutcome switch
    {
        "Removed" => "Uninstalled silently",
        "StillInstalled" => $"Uninstall finished with exit code {UninstallExitCode}, but the app is still installed",
        "Failed" => $"Uninstall failed with exit code {UninstallExitCode}",
        "WaitingForInput" => "Uninstall stopped: a window was waiting for an answer",
        "TimedOut" => "Uninstall didn't finish in time",
        _ => "Uninstall not tried",
    };
}

/// <summary>Results of a switch finder run in Windows Sandbox.</summary>
public sealed class SwitchProbeReport
{
    public string Installer { get; set; } = string.Empty;
    public DateTime Started { get; set; }
    public List<SwitchAttempt> Attempts { get; set; } = [];

    /// <summary>Folder the report was read from.</summary>
    [JsonIgnore] public string Folder { get; set; } = string.Empty;

    /// <summary>The first attempt that installed silently, preferring one that also uninstalled silently.</summary>
    [JsonIgnore]
    public SwitchAttempt? Best => Attempts.FirstOrDefault(a => a.Installed && a.Removed) ?? Attempts.FirstOrDefault(a => a.Installed);
}

/// <summary>
/// Creates a Windows Sandbox run that tries each set of candidate switches on a clean Windows, records which
/// one installs without asking anything, and tests the uninstall the app registers.
/// </summary>
public static partial class SwitchProbe
{
    public const string SandboxInstallerFolder = @"C:\Installer";
    public const string SandboxToolsFolder = @"C:\Packwright";
    public const string WsbFileName = "Find-Switches.wsb";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>Writes the switch finder into <paramref name="outputDir"/> and returns the path of the .wsb file.</summary>
    public static string Write(string installerPath, IEnumerable<SwitchCandidate> candidates, string outputDir, string productName = "", int timeoutSeconds = 900, int idleWindowSeconds = 45)
    {
        Directory.CreateDirectory(outputDir);
        Directory.CreateDirectory(Path.Combine(outputDir, "Results"));
        var config = new
        {
            installer = Path.GetFileName(installerPath),
            productName,
            timeoutSeconds,
            idleWindowSeconds,
            candidates = candidates
                .Where(c => c.Source != SwitchSource.Tested)
                .DistinctBy(c => c.Install)
                .Select(c => new { label = c.Label, install = c.Install, uninstall = c.Uninstall })
                .ToList(),
        };
        File.WriteAllText(Path.Combine(outputDir, "candidates.json"), JsonSerializer.Serialize(config, JsonOptions), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outputDir, "Find-Switches.ps1"), Script, new UTF8Encoding(true));

        var wsb = new XElement("Configuration",
            new XElement("VGpu", "Enable"),
            new XElement("Networking", "Enable"),
            new XElement("MappedFolders",
                new XElement("MappedFolder",
                    new XElement("HostFolder", ToWindowsPath(Path.GetDirectoryName(Path.GetFullPath(installerPath))!)),
                    new XElement("SandboxFolder", SandboxInstallerFolder),
                    new XElement("ReadOnly", "true")),
                new XElement("MappedFolder",
                    new XElement("HostFolder", ToWindowsPath(outputDir)),
                    new XElement("SandboxFolder", SandboxToolsFolder),
                    new XElement("ReadOnly", "false"))),
            new XElement("LogonCommand",
                new XElement("Command", $"powershell.exe -ExecutionPolicy Bypass -NoProfile -WindowStyle Normal -File {SandboxToolsFolder}\\Find-Switches.ps1")));
        var wsbPath = Path.Combine(outputDir, WsbFileName);
        File.WriteAllText(wsbPath, wsb.ToString(), new UTF8Encoding(false));
        return wsbPath;
    }

    /// <summary>Reads the newest report in <paramref name="outputDir"/>\Results, or null when there is none.</summary>
    public static SwitchProbeReport? ReadLatest(string outputDir)
    {
        var results = Path.Combine(outputDir, "Results");
        if (!Directory.Exists(results))
        {
            return null;
        }

        var file = Directory.EnumerateFiles(results, "switches.json", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        return file is null ? null : Read(file);
    }

    public static SwitchProbeReport? Read(string file)
    {
        try
        {
            var json = File.ReadAllText(file);
            var report = JsonSerializer.Deserialize<SwitchProbeReport>(json, JsonOptions);
            if (report is not null)
            {
                report.Folder = Path.GetDirectoryName(file) ?? string.Empty;
            }

            return report;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Uses a successful attempt in the project: install switches for the installer's step, the uninstall the app
    /// registered, and detection by its entry in Installed apps.
    /// </summary>
    public static void Apply(PackageProject project, PackageFile installer, SwitchAttempt attempt)
    {
        foreach (var flow in new[] { project.Install, project.Repair })
        {
            foreach (var step in flow.Main.Where(s => s.Type == "exe" && IsSameFile(s.Get("FilePath"), installer)))
            {
                step.Set("ArgumentList", attempt.Install);
            }
        }

        if (installer.Analysis is { } analysis)
        {
            analysis.SilentInstallArgs = attempt.Install;
            analysis.SilentUninstallArgs = attempt.Uninstall;
            analysis.Confidence = Confidence.High;
            analysis.SwitchCandidates.RemoveAll(c => c.Source == SwitchSource.Tested);
            analysis.SwitchCandidates.Insert(0, new SwitchCandidate
            {
                Label = "Tested in Windows Sandbox",
                Install = attempt.Install,
                Uninstall = attempt.Uninstall,
                Confidence = Confidence.High,
                Source = SwitchSource.Tested,
                Reason = attempt.Removed ? "Installed and uninstalled without asking anything." : "Installed without asking anything.",
            });
        }

        var entry = MainEntry(attempt, project.App.Name);
        if (entry is null)
        {
            return;
        }

        var name = DetectionName(entry);
        var isMsi = entry.WindowsInstaller || !string.IsNullOrEmpty(entry.ProductCode);
        var uninstall = project.Uninstall.Main.FirstOrDefault(s => s.Type == "uninstall-app");
        if (uninstall is null)
        {
            uninstall = StepCatalog.Create("uninstall-app");
            project.Uninstall.Main.Add(uninstall);
        }

        uninstall.Set("Name", name.TrimEnd('*').Trim());
        uninstall.Set("ApplicationType", isMsi ? "MSI" : "EXE");
        uninstall.Set("ArgumentList", isMsi ? string.Empty : UninstallArguments(attempt, entry));

        var rule = project.Detection.Rules.FirstOrDefault(r => r.Kind == DetectionKind.UninstallEntry);
        if (isMsi && entry.ProductCode.Length > 0 && project.Detection.Rules.Count == 0)
        {
            project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.Msi, ProductCode = entry.ProductCode, ProductVersion = entry.DisplayVersion, Operator = ComparisonOperator.GreaterThanOrEqual });
        }
        else if (rule is not null || project.Detection.Rules.Count == 0)
        {
            if (rule is null)
            {
                rule = new DetectionRule { Kind = DetectionKind.UninstallEntry, Operator = ComparisonOperator.GreaterThanOrEqual };
                project.Detection.Rules.Add(rule);
            }

            rule.DisplayName = name;
            rule.MinimumVersion = entry.DisplayVersion;
            if (!string.IsNullOrWhiteSpace(entry.Publisher))
            {
                rule.PublisherFilter = entry.Publisher;
            }
        }
    }

    /// <summary>The Installed apps entry most likely to be the app itself.</summary>
    public static InstalledAppEntry? MainEntry(SwitchAttempt attempt, string productName)
    {
        if (attempt.NewApps.Count == 0)
        {
            return null;
        }

        var words = productName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return attempt.NewApps
            .OrderByDescending(a => words.Count(w => a.DisplayName.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .ThenBy(a => a.WindowsInstaller ? 1 : 0)
            .First();
    }

    /// <summary>Display name with the version replaced by a wildcard, so detection keeps working after updates.</summary>
    public static string DetectionName(InstalledAppEntry entry)
    {
        var name = entry.DisplayName.Trim();
        if (!string.IsNullOrWhiteSpace(entry.DisplayVersion))
        {
            var index = name.IndexOf(entry.DisplayVersion.Trim(), StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                var shortVersion = string.Join('.', entry.DisplayVersion.Split('.').Take(2));
                index = shortVersion.Contains('.') ? name.IndexOf(shortVersion, StringComparison.OrdinalIgnoreCase) : -1;
            }

            if (index > 0)
            {
                return name[..index].TrimEnd(' ', '-', 'v', 'V', '(') + "*";
            }
        }

        return name;
    }

    private static string UninstallArguments(SwitchAttempt attempt, InstalledAppEntry entry)
    {
        if (attempt.Removed && !string.IsNullOrWhiteSpace(attempt.UninstallCommand))
        {
            return SplitCommand(attempt.UninstallCommand).Arguments;
        }

        return attempt.Uninstall;
    }

    /// <summary>Splits a command line from the registry into the program and its arguments.</summary>
    public static (string FilePath, string Arguments) SplitCommand(string command)
    {
        var c = command.Trim();
        if (c.StartsWith('"'))
        {
            var end = c.IndexOf('"', 1);
            return end < 0 ? (c.Trim('"'), string.Empty) : (c[1..end], c[(end + 1)..].Trim());
        }

        var match = ExeEnd().Match(c);
        return match.Success ? (c[..match.Index].Trim() + match.Value.Trim(), c[(match.Index + match.Length)..].Trim()) : (c, string.Empty);
    }

    [GeneratedRegex(@"\.exe(\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ExeEnd();

    private static bool IsSameFile(string stepPath, PackageFile file) =>
        string.Equals(Path.GetFileName(stepPath.Replace('\\', '/')), file.FileName, StringComparison.OrdinalIgnoreCase);

    private static string ToWindowsPath(string path) => OperatingSystem.IsWindows() ? Path.GetFullPath(path) : path;

    public static string Script =>
        """
        <#
        .SYNOPSIS
        Finds the silent switches of an installer in Windows Sandbox.

        .DESCRIPTION
        Tries each set of switches in candidates.json in turn. A set works when the installer finishes without
        showing a window that waits for an answer and the app appears in Installed apps. The uninstall the app
        registers is then tried, so the next set starts from a clean system. Results are written to
        Results\<time>\switches.json, with a screenshot of any window that was waiting.
        #>
        [CmdletBinding()]
        param ()

        $ErrorActionPreference = 'Stop'
        $config = Get-Content -LiteralPath (Join-Path -Path $PSScriptRoot -ChildPath 'candidates.json') -Raw | ConvertFrom-Json
        $installer = Join-Path -Path 'C:\Installer' -ChildPath $config.installer
        $resultsDir = Join-Path -Path $PSScriptRoot -ChildPath "Results\$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        $null = New-Item -Path $resultsDir -ItemType Directory -Force
        $successCodes = @(0, 3010, 1641)
        $report = [ordered]@{ installer = $config.installer; started = (Get-Date).ToString('o'); attempts = [System.Collections.Generic.List[System.Object]]::new() }

        function Get-InstalledApps
        {
            $paths = @(
                'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
                'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
                'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'
            )
            foreach ($path in $paths)
            {
                Get-ItemProperty -Path $path -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -and $_.SystemComponent -ne 1 -and -not $_.ParentKeyName } | ForEach-Object {
                    [pscustomobject]@{
                        key = $_.PSPath -replace '^.*::', ''
                        displayName = [string]$_.DisplayName
                        displayVersion = [string]$_.DisplayVersion
                        publisher = [string]$_.Publisher
                        uninstallString = [string]$_.UninstallString
                        quietUninstallString = [string]$_.QuietUninstallString
                        installLocation = [string]$_.InstallLocation
                        windowsInstaller = [bool]$_.WindowsInstaller
                        productCode = $(if ($_.PSChildName -match '^\{[0-9A-Fa-f-]{36}\}$') { $_.PSChildName } else { '' })
                    }
                }
            }
        }

        function Get-ProcessTree([System.Int32]$RootId)
        {
            $all = @(Get-CimInstance -ClassName Win32_Process | Select-Object -Property ProcessId, ParentProcessId)
            $ids = [System.Collections.Generic.List[System.Int32]]::new()
            $ids.Add($RootId)
            do
            {
                $added = $false
                foreach ($process in $all)
                {
                    if ($ids.Contains([System.Int32]$process.ParentProcessId) -and -not $ids.Contains([System.Int32]$process.ProcessId))
                    {
                        $ids.Add([System.Int32]$process.ProcessId)
                        $added = $true
                    }
                }
            }
            while ($added)
            return $ids
        }

        function Save-Screenshot([System.String]$Path)
        {
            try
            {
                Add-Type -AssemblyName System.Windows.Forms, System.Drawing
                $bounds = [System.Windows.Forms.SystemInformation]::VirtualScreen
                $bitmap = New-Object -TypeName System.Drawing.Bitmap -ArgumentList $bounds.Width, $bounds.Height
                $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
                $graphics.CopyFromScreen($bounds.Left, $bounds.Top, 0, 0, $bitmap.Size)
                $bitmap.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
                $graphics.Dispose()
                $bitmap.Dispose()
                return (Split-Path -Path $Path -Leaf)
            }
            catch
            {
                return ''
            }
        }

        function Invoke-Attempt([System.String]$FilePath, [System.String]$Arguments, [System.String]$Name)
        {
            $start = Get-Date
            try
            {
                $startArgs = @{ FilePath = $FilePath; PassThru = $true }
                if ($Arguments) { $startArgs.ArgumentList = $Arguments }
                $process = Start-Process @startArgs
                $null = $process.Handle
            }
            catch
            {
                return [pscustomobject]@{ outcome = 'FailedToStart'; exitCode = $null; seconds = 0; window = $_.Exception.Message; screenshot = '' }
            }

            $visibleSince = $null
            $cpuAtVisible = 0
            $window = ''
            while ($true)
            {
                Start-Sleep -Seconds 3
                $tree = Get-ProcessTree -RootId $process.Id
                $running = @(Get-Process -Id $tree -ErrorAction SilentlyContinue)
                if ($process.HasExited -and $running.Count -eq 0) { break }

                $seconds = ((Get-Date) - $start).TotalSeconds
                $visible = @($running | Where-Object { $_.MainWindowHandle -ne [System.IntPtr]::Zero -and $_.MainWindowTitle })
                $cpu = ($running | Measure-Object -Property CPU -Sum).Sum
                if ($visible.Count -gt 0)
                {
                    if ($null -eq $visibleSince)
                    {
                        $visibleSince = Get-Date
                        $cpuAtVisible = $cpu
                        $window = $visible[0].MainWindowTitle
                    }
                    elseif (((Get-Date) - $visibleSince).TotalSeconds -ge $config.idleWindowSeconds -and ($cpu - $cpuAtVisible) -lt 2)
                    {
                        $shot = Save-Screenshot -Path (Join-Path -Path $resultsDir -ChildPath "$Name.png")
                        & taskkill.exe /PID $process.Id /T /F 2>&1 | Out-Null
                        return [pscustomobject]@{ outcome = 'WaitingForInput'; exitCode = $null; seconds = [System.Math]::Round($seconds); window = $window; screenshot = $shot }
                    }
                }
                else
                {
                    $visibleSince = $null
                }

                if ($seconds -ge $config.timeoutSeconds)
                {
                    $shot = Save-Screenshot -Path (Join-Path -Path $resultsDir -ChildPath "$Name.png")
                    & taskkill.exe /PID $process.Id /T /F 2>&1 | Out-Null
                    return [pscustomobject]@{ outcome = 'TimedOut'; exitCode = $null; seconds = [System.Math]::Round($seconds); window = $window; screenshot = $shot }
                }
            }

            return [pscustomobject]@{ outcome = 'Finished'; exitCode = $process.ExitCode; seconds = [System.Math]::Round(((Get-Date) - $start).TotalSeconds); window = ''; screenshot = '' }
        }

        function Split-Command([System.String]$Command)
        {
            $c = $Command.Trim()
            if ($c.StartsWith('"'))
            {
                $end = $c.IndexOf('"', 1)
                return @($c.Substring(1, $end - 1), $c.Substring($end + 1).Trim())
            }
            $match = [System.Text.RegularExpressions.Regex]::Match($c, '\.exe(\s|$)', 'IgnoreCase')
            if ($match.Success)
            {
                return @($c.Substring(0, $match.Index + 4), $c.Substring($match.Index + $match.Length).Trim())
            }
            return @($c, '')
        }

        $index = 0
        foreach ($candidate in $config.candidates)
        {
            $index++
            Write-Host "[$index/$($config.candidates.Count)] Trying $($candidate.label): $($candidate.install)" -ForegroundColor Cyan
            $before = @(Get-InstalledApps | ForEach-Object { $_.key })
            $run = Invoke-Attempt -FilePath $installer -Arguments $candidate.install -Name "attempt-$index"
            $newApps = @(Get-InstalledApps | Where-Object { $before -notcontains $_.key })
            $attempt = [ordered]@{
                label = $candidate.label; install = $candidate.install; uninstall = $candidate.uninstall
                outcome = $run.outcome; exitCode = $run.exitCode; seconds = $run.seconds; window = $run.window; screenshot = $run.screenshot
                newApps = $newApps; uninstallCommand = ''; uninstallOutcome = 'NotTried'; uninstallExitCode = $null
            }

            if ($run.outcome -eq 'Finished')
            {
                $attempt.outcome = if ($successCodes -contains $run.exitCode) { if ($newApps.Count -gt 0) { 'Installed' } else { 'NoChange' } } else { 'Failed' }
            }

            foreach ($app in $newApps)
            {
                if (@(Get-InstalledApps | Where-Object { $_.key -eq $app.key }).Count -eq 0)
                {
                    continue
                }

                if ($app.productCode)
                {
                    $command = "msiexec.exe /x $($app.productCode) /qn /norestart"
                }
                elseif ($app.quietUninstallString)
                {
                    $command = $app.quietUninstallString
                }
                elseif ($app.uninstallString)
                {
                    $parts = Split-Command -Command $app.uninstallString
                    $arguments = if ($candidate.uninstall) { $candidate.uninstall } else { $parts[1] }
                    $command = ('"{0}" {1}' -f $parts[0], $arguments).Trim()
                }
                else
                {
                    continue
                }

                if (-not $attempt.uninstallCommand) { $attempt.uninstallCommand = $command }
                Write-Host "    Uninstalling $($app.displayName): $command" -ForegroundColor DarkCyan
                $parts = Split-Command -Command $command
                $result = Invoke-Attempt -FilePath $parts[0] -Arguments $parts[1] -Name "attempt-$index-uninstall"
                $stillThere = @(Get-InstalledApps | Where-Object { $_.key -eq $app.key }).Count -gt 0
                if ($attempt.uninstallOutcome -in 'NotTried', 'Removed')
                {
                    $attempt.uninstallExitCode = $result.exitCode
                    $attempt.uninstallOutcome = switch ($result.outcome)
                    {
                        'Finished' { if ($stillThere) { 'StillInstalled' } elseif ($successCodes -contains $result.exitCode) { 'Removed' } else { 'Failed' } }
                        default { $result.outcome }
                    }
                }
            }

            $report.attempts.Add([pscustomobject]$attempt)
            $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path -Path $resultsDir -ChildPath 'switches.json') -Encoding UTF8
            Write-Host "    $($attempt.outcome)$(if ($attempt.uninstallOutcome -ne 'NotTried') { ", uninstall: $($attempt.uninstallOutcome)" })"
            if ($attempt.outcome -eq 'Installed' -and $attempt.uninstallOutcome -eq 'Removed') { break }
        }

        Write-Host ''
        Write-Host 'Finished. Packwright reads the results from the Results folder. You can close Windows Sandbox.' -ForegroundColor Green
        """;
}
