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

    /// <summary>A shared runtime the installer added, such as Visual C++ or .NET, rather than the app itself.</summary>
    public bool Prerequisite { get; set; }

    [JsonIgnore] public bool IsPrerequisite => Prerequisite || SwitchProbe.IsPrerequisite(DisplayName);

    [JsonIgnore]
    public string Title
    {
        get
        {
            var version = DisplayVersion.Trim();
            while (version.EndsWith(".0", StringComparison.Ordinal) && version.Count(c => c == '.') > 1)
            {
                version = version[..^2];
            }

            return version.Length == 0 || DisplayName.Contains(version, StringComparison.OrdinalIgnoreCase) ? DisplayName : $"{DisplayName} {DisplayVersion}";
        }
    }
}

/// <summary>One set of switches tried by the switch finder.</summary>
public sealed class SwitchAttempt
{
    public string Label { get; set; } = string.Empty;
    public string Install { get; set; } = string.Empty;
    public string Uninstall { get; set; } = string.Empty;

    /// <summary>Installed, NoChange, Failed, WaitingForInput, Stalled, TimedOut, Skipped or FailedToStart.</summary>
    public string Outcome { get; set; } = string.Empty;

    public int? ExitCode { get; set; }
    public double Seconds { get; set; }

    /// <summary>Title of the window that was waiting for an answer.</summary>
    public string Window { get; set; } = string.Empty;

    /// <summary>Screenshot file name, relative to the results folder.</summary>
    public string Screenshot { get; set; } = string.Empty;

    /// <summary>For an attempt that was stopped: the newest process still running then, with its command line.</summary>
    public string StuckOn { get; set; } = string.Empty;

    /// <summary>For an attempt that was stopped: the last line written to the newest installer log.</summary>
    public InstallerLogLine? LastLog { get; set; }

    public List<InstalledAppEntry> NewApps { get; set; } = [];

    public string UninstallCommand { get; set; } = string.Empty;

    /// <summary>Removed, StillInstalled, Failed, WaitingForInput, Stalled, TimedOut, NotTried.</summary>
    public string UninstallOutcome { get; set; } = "NotTried";

    public int? UninstallExitCode { get; set; }

    [JsonIgnore] public bool Installed => Outcome == "Installed";
    [JsonIgnore] public bool Removed => UninstallOutcome == "Removed";

    /// <summary>The installer ended with a Windows or .NET error code rather than an exit code of its own.</summary>
    [JsonIgnore] public bool Crashed => ExitCode is < 0 and var code && unchecked((uint)code) >= 0xC0000000;

    [JsonIgnore] public IEnumerable<InstalledAppEntry> Apps => NewApps.Where(a => !a.IsPrerequisite);

    [JsonIgnore] public IEnumerable<InstalledAppEntry> Prerequisites => NewApps.Where(a => a.IsPrerequisite);

    [JsonIgnore]
    public string OutcomeText => Outcome switch
    {
        "Installed" => $"Installed silently in {SwitchProbe.Duration(Seconds)}",
        "NoChange" => $"Finished with exit code {SwitchProbe.ExitCodeText(ExitCode)}, but the app didn't appear in Installed apps",
        "Failed" when Crashed => $"The installer crashed after {SwitchProbe.Duration(Seconds)} (exit code {SwitchProbe.ExitCodeText(ExitCode)})",
        "Failed" => $"Failed with exit code {SwitchProbe.ExitCodeText(ExitCode)} after {SwitchProbe.Duration(Seconds)}",
        "WaitingForInput" => string.IsNullOrWhiteSpace(Window) ? "Stopped: a window was waiting for an answer" : $"Stopped: \"{Window}\" was waiting for an answer",
        "Stalled" when StuckOnName.Length > 0 => $"Stopped after {SwitchProbe.Duration(Seconds)}: {StuckOnName} did nothing for several minutes",
        "Stalled" => $"Stopped after {SwitchProbe.Duration(Seconds)}: nothing happened for several minutes",
        "TimedOut" => $"Stopped after {SwitchProbe.Duration(Seconds)} without finishing",
        "Skipped" => $"Skipped after {SwitchProbe.Duration(Seconds)}",
        "FailedToStart" => "The installer couldn't be started",
        _ => Outcome,
    };

    /// <summary>The program name from <see cref="StuckOn"/>.</summary>
    [JsonIgnore] public string StuckOnName => SwitchProbe.ProgramName(StuckOn);

    [JsonIgnore]
    public string UninstallOutcomeText => UninstallOutcome switch
    {
        "Removed" => "Uninstalled silently",
        "StillInstalled" => $"Uninstall finished with exit code {SwitchProbe.ExitCodeText(UninstallExitCode)}, but the app is still installed",
        "Failed" => $"Uninstall failed with exit code {SwitchProbe.ExitCodeText(UninstallExitCode)}",
        "WaitingForInput" => "Uninstall stopped: a window was waiting for an answer",
        "Stalled" or "TimedOut" => "Uninstall didn't finish",
        "Skipped" => "Uninstall skipped",
        _ => "Uninstall not tried",
    };
}

/// <summary>What the switch finder is doing right now.</summary>
public sealed class SwitchProbeStatus
{
    public string Label { get; set; } = string.Empty;
    public string Install { get; set; } = string.Empty;

    /// <summary>Installing, Uninstalling, Cleaning up or Waiting for Windows Installer.</summary>
    public string Phase { get; set; } = string.Empty;

    public double Seconds { get; set; }

    /// <summary>The installer used the processor or disk in the last few seconds.</summary>
    public bool Busy { get; set; }

    /// <summary>What was busy: the names of the processes doing the most work, or the log being written.</summary>
    public string BusyWith { get; set; } = string.Empty;

    /// <summary>How long nothing has happened.</summary>
    public double QuietSeconds { get; set; }

    /// <summary>Windows Installer is in the middle of installing a package, busy or not.</summary>
    public bool WindowsInstaller { get; set; }

    /// <summary>The processes started since the attempt began, newest first.</summary>
    public List<RunningProcess> Running { get; set; } = [];

    /// <summary>The last line written to the newest installer log.</summary>
    public InstallerLogLine? LastLog { get; set; }

    [JsonIgnore]
    public string Text => Phase switch
    {
        "Waiting for Windows Installer" => $"Waiting {SwitchProbe.Duration(Seconds)} for Windows Installer to finish an earlier install.",
        "Getting Windows Sandbox ready" => "Getting Windows Sandbox ready to install apps.",
        "Checking Windows Sandbox" => $"Checking that Windows Sandbox can install apps, with a small test package ({SwitchProbe.Duration(Seconds)} so far).",
        _ => $"{Phase} for {SwitchProbe.Duration(Seconds)}" + (Busy
            ? string.IsNullOrWhiteSpace(BusyWith) ? ", and it's still busy." : $". Still busy: {BusyWith}."
            : QuietSeconds >= 60
                ? $". Nothing has happened for {SwitchProbe.Duration(QuietSeconds)}."
                : ", waiting to see whether anything else happens."),
    };

    /// <summary>The newest process, which is usually the package being installed, or empty.</summary>
    [JsonIgnore]
    public string RunningText => Running.Count == 0
        ? string.Empty
        : Running[0].QuietSeconds >= 60
            ? $"Running now: {Running[0].Title}, which has done nothing for {SwitchProbe.Duration(Running[0].QuietSeconds)}"
            : $"Running now: {Running[0].Title}";
}

/// <summary>A process that was running during an attempt.</summary>
public sealed class RunningProcess
{
    public string Name { get; set; } = string.Empty;
    public string CommandLine { get; set; } = string.Empty;

    /// <summary>How long it has used no processor time or disk.</summary>
    public double QuietSeconds { get; set; }

    /// <summary>The name, with the command line's arguments when they say more.</summary>
    [JsonIgnore]
    public string Title
    {
        get
        {
            var arguments = SwitchProbe.Arguments(CommandLine);
            return arguments.Length == 0 ? Name : $"{Name} {arguments}";
        }
    }
}

/// <summary>The last line an installer wrote to its log.</summary>
public sealed class InstallerLogLine
{
    public string File { get; set; } = string.Empty;
    public string Line { get; set; } = string.Empty;
    public DateTimeOffset? At { get; set; }
}

/// <summary>What the switch finder found out about Windows Sandbox before trying the installer.</summary>
public sealed class SandboxInfo
{
    /// <summary>Windows version and build the sandbox reports, such as "24H2, build 26100.4652".</summary>
    public string Windows { get; set; } = string.Empty;

    /// <summary>
    /// Windows version and build of the PC that ran the sandbox when Packwright wrote the run, such as
    /// "26H2, build 26300.4652". Empty in runs from earlier versions of Packwright.
    /// </summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>The PC's Windows recorded with the run, or else the Windows this PC runs now.</summary>
    private WindowsBuild? PcBuild(WindowsBuild? thisPc) => WindowsBuild.Parse(Host) ?? thisPc;

    /// <summary>Which Windows the sandbox ran, next to the Windows of the PC, in a sentence or three.</summary>
    public string WindowsText(WindowsBuild? thisPc) =>
        WindowsBuild.Parse(Windows) is { } sandbox ? WindowsBuild.Describe(sandbox, PcBuild(thisPc))
        : Windows.Length > 0 ? $"Windows {Windows}."
        : string.Empty;

    /// <summary>Which Windows the sandbox ran, for one line.</summary>
    public string WindowsShortText(WindowsBuild? thisPc) =>
        WindowsBuild.Parse(Windows) is { } sandbox ? WindowsBuild.DescribeShort(sandbox, PcBuild(thisPc)) : Windows;

    public string User { get; set; } = string.Empty;
    public bool IsSandbox { get; set; }
    public bool IsAdmin { get; set; }

    /// <summary>TurnedOff, TurnedOffNotRefreshed, AlreadyOff, NotPresent, NotSandbox or "Failed: reason".</summary>
    public string SmartAppControl { get; set; } = string.Empty;

    public bool MsiLogging { get; set; }

    /// <summary>Reachable or "NotReachable: reason".</summary>
    public string Internet { get; set; } = string.Empty;

    /// <summary>Version of the Edge WebView2 Runtime in the sandbox, or empty when it isn't there.</summary>
    public string WebView2 { get; set; } = string.Empty;

    public SandboxSelfTest? SelfTest { get; set; }

    [JsonIgnore] public bool InternetReachable => Internet == "Reachable";

    [JsonIgnore] public bool SlowCheckStillOn => SmartAppControl.StartsWith("Failed", StringComparison.Ordinal);

    /// <summary>Things about the sandbox that can make installers fail or wait, in plain language.</summary>
    [JsonIgnore]
    public IEnumerable<string> Warnings
    {
        get
        {
            if (SlowCheckStillOn)
            {
                yield return "Packwright couldn't turn off the Smart App Control check, so each Windows Installer package may wait several minutes.";
            }

            if (!string.IsNullOrEmpty(Internet) && !InternetReachable)
            {
                yield return "The sandbox couldn't reach the internet. Installers that download prerequisites, such as WebView2 or .NET, will fail or wait.";
            }

            if (IsSandbox && !IsAdmin)
            {
                yield return "The script wasn't running as an administrator, so installs for all users may fail.";
            }
        }
    }
}

/// <summary>The small package installed and removed to check that the sandbox can install apps.</summary>
public sealed class SandboxSelfTest
{
    /// <summary>Passed, Slow, Failed, TimedOut, NotRegistered or Missing.</summary>
    public string Outcome { get; set; } = string.Empty;

    public double? InstallSeconds { get; set; }
    public double? UninstallSeconds { get; set; }
    public int? ExitCode { get; set; }
    public string Detail { get; set; } = string.Empty;

    [JsonIgnore] public bool Works => Outcome is "Passed" or "Slow";

    [JsonIgnore]
    public string Text => Outcome switch
    {
        "Passed" => $"A test package installed in {SwitchProbe.Duration(InstallSeconds ?? 0)} and was removed in {SwitchProbe.Duration(UninstallSeconds ?? 0)}.",
        "Slow" => $"A test package took {SwitchProbe.Duration(InstallSeconds ?? 0)} to install, so every package will be slow in this sandbox.",
        "Failed" when !string.IsNullOrWhiteSpace(Detail) => $"A test package couldn't be installed: {Detail}",
        "Failed" => $"A test package failed to install with exit code {SwitchProbe.ExitCodeText(ExitCode)}.",
        "TimedOut" => "A test package didn't finish installing in 10 minutes.",
        "NotRegistered" => "A test package installed but didn't appear in Installed apps.",
        _ => string.Empty,
    };
}

/// <summary>Results of a switch finder run in Windows Sandbox.</summary>
public sealed class SwitchProbeReport
{
    public string Installer { get; set; } = string.Empty;
    public DateTime Started { get; set; }

    /// <summary>The run has ended; no more attempts will be added.</summary>
    public bool Finished { get; set; }

    /// <summary>Why the run ended before every set of switches was tried, if it did.</summary>
    public string StopReason { get; set; } = string.Empty;

    /// <summary>The attempt in progress, while the run is going.</summary>
    public SwitchProbeStatus? Current { get; set; }

    /// <summary>What the run found out about Windows Sandbox before trying the installer.</summary>
    public SandboxInfo? Sandbox { get; set; }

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
    public const string SkipFileName = "skip";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>
    /// Display names of shared runtimes that installers add as prerequisites. They stay installed between attempts
    /// and are never taken for the app itself.
    /// </summary>
    public const string PrerequisitePattern =
        @"^(Microsoft Visual C\+\+ |Microsoft \.NET|Microsoft Windows Desktop Runtime|Microsoft ASP\.NET|Microsoft Edge WebView2|Microsoft Windows App Runtime|Windows App Runtime|Microsoft Visual Studio 20\d\d Tools for Office Runtime|Microsoft Visual Studio Tools for Applications)";

    [GeneratedRegex(PrerequisitePattern, RegexOptions.IgnoreCase)]
    private static partial Regex PrerequisiteRegex();

    public static bool IsPrerequisite(string displayName) => PrerequisiteRegex().IsMatch(displayName);

    /// <summary>Writes the switch finder into <paramref name="outputDir"/> and returns the path of the .wsb file.</summary>
    /// <param name="maxMinutes">Longest an attempt may run, however busy the installer is.</param>
    /// <param name="idleWindowSeconds">How long a window may sit with nothing happening before it counts as waiting for an answer.</param>
    /// <param name="quietSeconds">How long an installer may show nothing and do nothing before it counts as stuck.</param>
    public static string Write(string installerPath, IEnumerable<SwitchCandidate> candidates, string outputDir, string productName = "", int maxMinutes = 60, int idleWindowSeconds = 30, int quietSeconds = 300)
    {
        Directory.CreateDirectory(outputDir);
        Directory.CreateDirectory(Path.Combine(outputDir, "Results"));
        var config = new
        {
            installer = Path.GetFileName(installerPath),
            productName,
            hostWindows = WindowsBuild.ThisPc()?.ToString() ?? string.Empty,
            timeoutSeconds = maxMinutes * 60,
            idleWindowSeconds,
            quietSeconds,
            prerequisitePattern = PrerequisitePattern,
            sandboxCheck = new { msi = SandboxPrep.CheckMsiFileName, productCode = SandboxPrep.CheckProductCode },
            candidates = candidates
                .Where(c => c.Source != SwitchSource.Tested)
                .DistinctBy(c => c.Install)
                .Select(c => new { label = c.Label, install = c.Install, uninstall = c.Uninstall })
                .ToList(),
        };
        File.WriteAllText(Path.Combine(outputDir, "candidates.json"), JsonSerializer.Serialize(config, JsonOptions), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outputDir, "Find-Switches.ps1"), Script, new UTF8Encoding(true));
        SandboxPrep.WriteTo(outputDir);

        File.Delete(Path.Combine(outputDir, SkipFileName));
        var wsb = new XElement("Configuration",
            new XElement("VGpu", "Enable"),
            new XElement("Networking", "Enable"),
            new XElement("MemoryInMB", SandboxConfig.MemoryInMB()),
            new XElement("MappedFolders",
                new XElement("MappedFolder",
                    new XElement("HostFolder", ToWindowsPath(InstallerFolder(installerPath, outputDir))),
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

    /// <summary>
    /// The folder shared with the sandbox for the installer. An installer kept in a folder of its own is shared with
    /// the files beside it, which some installers need. One sitting in a personal folder such as Downloads or the
    /// desktop is copied into the switch finder's folder first, so the sandbox sees only the installer.
    /// </summary>
    public static string InstallerFolder(string installerPath, string outputDir)
    {
        var full = Path.GetFullPath(installerPath);
        var folder = Path.GetDirectoryName(full)!;
        if (!IsPersonalFolder(folder))
        {
            return folder;
        }

        var copyFolder = Path.Combine(outputDir, "Installer");
        Directory.CreateDirectory(copyFolder);
        foreach (var old in Directory.EnumerateFiles(copyFolder).Where(f => !string.Equals(Path.GetFileName(f), Path.GetFileName(full), StringComparison.OrdinalIgnoreCase)))
        {
            File.Delete(old);
        }

        var copy = Path.Combine(copyFolder, Path.GetFileName(full));
        var source = new FileInfo(full);
        var existing = new FileInfo(copy);
        if (!existing.Exists || existing.Length != source.Length || existing.LastWriteTimeUtc != source.LastWriteTimeUtc)
        {
            File.Copy(full, copy, true);
            File.SetLastWriteTimeUtc(copy, source.LastWriteTimeUtc);
        }

        return copyFolder;
    }

    private static bool IsPersonalFolder(string folder)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var personal = new[]
        {
            home,
            Path.Combine(home, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.GetPathRoot(folder) ?? string.Empty,
        };
        var trimmed = Path.TrimEndingDirectorySeparator(folder);
        return personal.Any(p => p.Length > 0 && string.Equals(Path.TrimEndingDirectorySeparator(p), trimmed, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    /// <summary>Asks a running switch finder to skip the attempt in progress.</summary>
    public static void RequestSkip(string outputDir) => File.WriteAllText(Path.Combine(outputDir, SkipFileName), string.Empty);

    /// <summary>The program at the start of "name command line", such as "msiexec.exe" from "msiexec.exe /i x.msi".</summary>
    public static string ProgramName(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            return end < 0 ? trimmed.Trim('"') : trimmed[1..end];
        }

        var match = ProgramNameRegex().Match(trimmed);
        return match.Success ? match.Groups[1].Value : trimmed.Split(' ', 2)[0];
    }

    /// <summary>A command line without the program it starts.</summary>
    public static string Arguments(string commandLine)
    {
        var line = commandLine.Trim();
        if (line.StartsWith('"'))
        {
            var end = line.IndexOf('"', 1);
            return end < 0 ? string.Empty : line[(end + 1)..].Trim();
        }

        var match = ProgramNameRegex().Match(line);
        if (match.Success)
        {
            return line[match.Length..].Trim();
        }

        var space = line.IndexOf(' ');
        return space < 0 ? string.Empty : line[(space + 1)..].Trim();
    }

    [GeneratedRegex(@"^(.+?\.(?:exe|com|bat|cmd))(?=\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ProgramNameRegex();

    /// <summary>A length of time as people say it: seconds under two minutes, then minutes.</summary>
    public static string Duration(double seconds) => seconds < 120
        ? $"{Math.Max(0, Math.Round(seconds)):0} s"
        : $"{Math.Round(seconds / 60):0} min";

    /// <summary>An exit code with what it means, for the codes installers commonly end with.</summary>
    public static string ExitCodeText(int? code) => code switch
    {
        null => "unknown",
        1602 or 1223 => $"{code}, cancelled",
        1603 => "1603, a fatal error during installation",
        1618 => "1618, another installation was in progress",
        unchecked((int)0xE0434352) => "0xE0434352, a .NET error",
        unchecked((int)0xC0000005) => "0xC0000005, an access violation",
        < 0 => $"0x{unchecked((uint)code.Value):X8}",
        _ => code.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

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

        if (installer.Analysis is { } seen)
        {
            seen.InstalledApp = new InstalledAppRecord
            {
                Key = entry.Key,
                DisplayName = entry.DisplayName,
                DisplayVersion = entry.DisplayVersion,
                Publisher = entry.Publisher,
                InstallLocation = entry.InstallLocation,
                WindowsInstaller = entry.WindowsInstaller,
                ProductCode = entry.ProductCode,
            };
        }

        var name = DetectionName(entry);
        var isMsi = entry.WindowsInstaller;
        var uninstall = project.Uninstall.Main.FirstOrDefault(s => s.Type == "uninstall-app");
        if (uninstall is null)
        {
            uninstall = StepCatalog.Create("uninstall-app");
            project.Uninstall.Main.Add(uninstall);
        }

        uninstall.Set("Name", name.TrimEnd('*').Trim());
        uninstall.Set("ApplicationType", isMsi ? "MSI" : "EXE");
        uninstall.Set("ArgumentList", isMsi ? string.Empty : UninstallArguments(attempt));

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
        var apps = attempt.Apps.ToList();
        if (apps.Count == 0)
        {
            return null;
        }

        var words = productName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return apps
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

    private static string UninstallArguments(SwitchAttempt attempt)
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
        Tries each set of switches in candidates.json in turn, each on a clean system. A set works when the installer
        finishes without a window waiting for an answer and the app appears in Installed apps. The run stops at the
        first set that works and then tests the uninstall the app registers.

        An attempt is stopped only when a window sits waiting with nothing happening, when nothing at all has happened
        for several minutes, or at the time limit, so slow installers are given the time they need. Anything a stopped
        attempt left installed is removed before the next one starts.

        Before the first attempt, the sandbox is made fit for installing apps (see Prepare-Sandbox.ps1) and a tiny test
        package is installed and removed, to show that the sandbox itself can install apps.

        Results are written to Results\<time>\switches.json as the run goes, with a screenshot of any window that was
        waiting, what was running when an attempt was stopped, and the logs installers wrote, in Results\<time>\Logs.
        Creating a file named skip next to this script skips the attempt in progress.
        #>
        [CmdletBinding()]
        param ()

        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $config = Get-Content -LiteralPath (Join-Path -Path $PSScriptRoot -ChildPath 'candidates.json') -Raw | ConvertFrom-Json
        $installer = Join-Path -Path 'C:\Installer' -ChildPath $config.installer
        $resultsDir = Join-Path -Path $PSScriptRoot -ChildPath "Results\$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        $null = New-Item -Path $resultsDir -ItemType Directory -Force
        $reportPath = Join-Path -Path $resultsDir -ChildPath 'switches.json'
        $successCodes = @(0, 3010, 1641)
        $pollSeconds = 2

        # Packwright writes this file to skip the attempt in progress.
        $skipPath = Join-Path -Path $PSScriptRoot -ChildPath 'skip'
        Remove-Item -LiteralPath $skipPath -Force -ErrorAction SilentlyContinue
        $report = [ordered]@{
            installer = $config.installer
            started = (Get-Date).ToString('o')
            finished = $false
            stopReason = ''
            sandbox = $null
            current = $null
            attempts = [System.Collections.Generic.List[System.Object]]::new()
        }

        . (Join-Path -Path $PSScriptRoot -ChildPath 'Prepare-Sandbox.ps1')
        $runStart = Get-Date
        $logsDir = Join-Path -Path $resultsDir -ChildPath 'Logs'
        $null = New-Item -Path $logsDir -ItemType Directory -Force
        try { $null = Start-Transcript -LiteralPath (Join-Path -Path $logsDir -ChildPath 'Packwright transcript.txt') -Force } catch { }
        $copiedLogs = @{}
        $quietSeconds = [System.Int32]$config.quietSeconds

        # Started by Windows itself rather than by an installer, so their work says nothing about the install.
        # Task Manager and Settings are here because people open them to watch.
        $ignoredProcesses = @('WmiPrvSE.exe', 'WMIADAP.exe', 'conhost.exe', 'taskhostw.exe', 'backgroundTaskHost.exe', 'RuntimeBroker.exe', 'SearchProtocolHost.exe', 'SearchFilterHost.exe', 'SearchHost.exe', 'CompatTelRunner.exe', 'audiodg.exe', 'msedge.exe', 'msedgewebview2.exe', 'Taskmgr.exe', 'SystemSettings.exe', 'ShellExperienceHost.exe', 'StartMenuExperienceHost.exe', 'ApplicationFrameHost.exe', 'TextInputHost.exe', 'ctfmon.exe', 'smartscreen.exe', 'sppsvc.exe')

        # Windows Installer and Windows servicing do an installer's work in processes of their own.
        $installerServices = @('msiexec.exe', 'TrustedInstaller.exe', 'TiWorker.exe', 'drvinst.exe')

        # Names of programs that install or remove things, as opposed to the app an installer starts once it's done.
        $installerPattern = '(?i)setup|install|bootstrap|msiexec|unins|redist|trolley|^_is|\.tmp$'

        # A crash dialog would hold a failed installer open, so Windows Error Reporting stays quiet in this sandbox.
        foreach ($name in 'DontShowUI', 'Disabled')
        {
            try { $null = New-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\Windows Error Reporting' -Name $name -Value 1 -PropertyType DWord -Force } catch { }
        }

        # Screenshots cover the whole screen only when this process works in real pixels.
        try
        {
            Add-Type -Namespace Packwright -Name Native -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();'
            $null = [Packwright.Native]::SetProcessDPIAware()
        }
        catch { }

        function Save-Report
        {
            try { $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $reportPath -Encoding UTF8 } catch { }
        }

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
                    $windowsInstaller = [bool]$_.WindowsInstaller
                    [pscustomobject]@{
                        key = $_.PSPath -replace '^.*::', ''
                        displayName = [string]$_.DisplayName
                        displayVersion = [string]$_.DisplayVersion
                        publisher = [string]$_.Publisher
                        uninstallString = [string]$_.UninstallString
                        quietUninstallString = [string]$_.QuietUninstallString
                        installLocation = [string]$_.InstallLocation
                        windowsInstaller = $windowsInstaller
                        productCode = $(if ($windowsInstaller -and $_.PSChildName -match '^\{[0-9A-Fa-f-]{36}\}$') { $_.PSChildName } else { '' })
                        prerequisite = [bool]([string]$_.DisplayName -match $config.prerequisitePattern)
                    }
                }
            }
        }

        function Test-AppPresent([System.String]$Key)
        {
            return @(Get-InstalledApps | Where-Object { $_.key -eq $Key }).Count -gt 0
        }

        function Test-Goal([System.String]$Goal, [System.Object[]]$Keys)
        {
            $apps = @(Get-InstalledApps)
            if ($Goal -eq 'Install')
            {
                return @($apps | Where-Object { -not $_.prerequisite -and $Keys -notcontains $_.key }).Count -gt 0
            }
            return @($apps | Where-Object { $Keys -contains $_.key }).Count -eq 0
        }

        # Windows Installer holds this mutex only while it runs an install. The mutex can exist while nothing is
        # installing, so it counts as busy only when it can't be taken.
        function Test-MsiBusy
        {
            try
            {
                $mutex = [System.Threading.Mutex]::OpenExisting('Global\_MSIExecute')
            }
            catch
            {
                return $false
            }

            try
            {
                if ($mutex.WaitOne(0, $false))
                {
                    $mutex.ReleaseMutex()
                    return $false
                }
                return $true
            }
            catch [System.Threading.AbandonedMutexException]
            {
                try { $mutex.ReleaseMutex() } catch { }
                return $false
            }
            catch
            {
                return $false
            }
            finally
            {
                $mutex.Dispose()
            }
        }

        function Wait-MsiIdle([System.Int32]$Seconds, [System.String]$Label)
        {
            $start = Get-Date
            $nextSave = $start
            while (Test-MsiBusy)
            {
                $seconds = ((Get-Date) - $start).TotalSeconds
                if ($seconds -ge $Seconds) { return $false }
                if ((Get-Date) -ge $nextSave)
                {
                    if ($seconds -lt 1) { Write-Host '    Waiting for Windows Installer to finish' -ForegroundColor DarkGray }
                    $report.current = [ordered]@{ label = $Label; install = ''; phase = 'Waiting for Windows Installer'; seconds = [System.Math]::Round($seconds); busy = $true }
                    Save-Report
                    $nextSave = (Get-Date).AddSeconds(10)
                }
                Start-Sleep -Seconds $pollSeconds
            }
            return $true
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

        # Ends processes with everything they started. A process that has already ended is skipped, and nothing here
        # stops the run: taskkill's complaints would otherwise end it, as errors stop this script.
        function Stop-Processes([System.Int32[]]$Ids)
        {
            $ErrorActionPreference = 'SilentlyContinue'
            foreach ($id in $Ids)
            {
                if (-not (Get-Process -Id $id -ErrorAction SilentlyContinue)) { continue }
                try { $null = & taskkill.exe /PID $id /T /F 2>$null } catch { }
            }
        }

        function Format-CommandLine([System.String]$Text)
        {
            $line = ([string]$Text).Trim()
            if ($line.Length -gt 240) { $line = $line.Substring(0, 237) + '...' }
            return $line
        }

        function Invoke-Watched
        {
            param (
                [System.String]$FilePath,
                [System.String]$Arguments,
                [System.String]$Name,
                [System.String]$Label,
                [System.String]$Phase,
                [System.String]$Goal,
                [System.Object[]]$Keys
            )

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
                return [pscustomobject]@{ outcome = 'FailedToStart'; exitCode = $null; seconds = 0; window = $_.Exception.Message; screenshot = ''; stuckOn = ''; lastLog = $null }
            }

            # Every process the installer starts, by id and creation time, so a reused id isn't mistaken for one of them.
            $members = @{ $process.Id = $process.StartTime }
            $since = $start.AddSeconds(-2)
            $counters = @{}
            $moved = @{}
            $running = @()
            $logBytes = -1
            $logState = $null
            $lastLog = $null
            $msiBusy = $false
            $nextLogCopy = (Get-Date).AddSeconds(60)
            $lastActive = Get-Date
            $lastInstalling = Get-Date
            $exitedAt = $null
            $exitCode = $null
            $window = ''
            $lastBusyWith = ''
            $skipped = $false
            $nextSave = Get-Date
            $nextNote = (Get-Date).AddSeconds(60)

            while ($true)
            {
                Start-Sleep -Seconds $pollSeconds
                $now = Get-Date
                $seconds = ($now - $start).TotalSeconds
                if ($null -eq $exitedAt -and $process.HasExited)
                {
                    $exitedAt = $now
                    $exitCode = $process.ExitCode
                }

                $all = @(Get-CimInstance -ClassName Win32_Process -Property ProcessId, ParentProcessId, CreationDate, Name, CommandLine, KernelModeTime, UserModeTime, ReadTransferCount, WriteTransferCount, OtherTransferCount -ErrorAction SilentlyContinue)
                foreach ($p in $all)
                {
                    $id = [System.Int32]$p.ProcessId
                    if ($members.ContainsKey($id) -and $null -ne $p.CreationDate -and [System.Math]::Abs(($p.CreationDate - $members[$id]).TotalSeconds) -gt 1)
                    {
                        $members.Remove($id)
                    }
                }
                do
                {
                    $added = $false
                    foreach ($p in $all)
                    {
                        $id = [System.Int32]$p.ProcessId
                        $parent = [System.Int32]$p.ParentProcessId
                        if (-not $members.ContainsKey($id) -and $null -ne $p.CreationDate -and $p.CreationDate -ge $since -and $members.ContainsKey($parent) -and $p.CreationDate -ge $members[$parent].AddSeconds(-1))
                        {
                            $members[$id] = $p.CreationDate
                            $added = $true
                        }
                    }
                }
                while ($added)

                $alive = @($all | Where-Object { $members.ContainsKey([System.Int32]$_.ProcessId) -and ($null -eq $exitedAt -or [System.Int32]$_.ProcessId -ne $process.Id) })

                # Watched: the installer's processes, anything started since it began, and Windows Installer and servicing,
                # which do an installer's work in processes of their own.
                $watched = @($all | Where-Object {
                    $id = [System.Int32]$_.ProcessId
                    $id -ne $PID -and $ignoredProcesses -notcontains $_.Name -and (
                        ($members.ContainsKey($id) -and ($null -eq $exitedAt -or $id -ne $process.Id)) -or
                        ($null -ne $_.CreationDate -and $_.CreationDate -ge $since) -or
                        $installerServices -contains $_.Name)
                })

                # Busy means a process started, the watched processes used a noticeable amount of processor time or disk
                # between two checks, or an installer log grew. Windows Installer merely being in the middle of an install
                # doesn't count: a package that waits on something holds it while nothing happens.
                $busyWith = [System.Collections.Generic.List[System.String]]::new()
                $msiBusy = Test-MsiBusy
                $seen = @{}
                $cpu = 0.0
                $io = 0.0
                $movers = @{}
                foreach ($p in $watched)
                {
                    $key = '{0}|{1}' -f $p.ProcessId, $p.CreationDate
                    $c = ([System.Double]$p.KernelModeTime + [System.Double]$p.UserModeTime) / 1e7
                    $b = [System.Double]$p.ReadTransferCount + [System.Double]$p.WriteTransferCount + [System.Double]$p.OtherTransferCount
                    $seen[$key] = @($c, $b)
                    if (-not $counters.ContainsKey($key))
                    {
                        if ($counters.Count -gt 0 -and -not $busyWith.Contains("$($p.Name) started")) { $busyWith.Add("$($p.Name) started") }
                        $moved[$key] = $now
                        continue
                    }
                    $dc = $c - $counters[$key][0]
                    $db = $b - $counters[$key][1]
                    if ($dc -ge 0.05 -or $db -ge 64KB) { $moved[$key] = $now }
                    $cpu += $dc
                    $io += $db
                    $movers[[string]$p.Name] = [System.Double]$movers[[string]$p.Name] + $dc + $db / 2MB
                }
                $firstCheck = $counters.Count -eq 0
                $counters = $seen
                if ($cpu -ge 0.25 -or $io -ge 512KB)
                {
                    foreach ($mover in @($movers.GetEnumerator() | Sort-Object -Property Value -Descending | Select-Object -First 3 | ForEach-Object { $_.Key }))
                    {
                        if (-not $busyWith.Contains($mover)) { $busyWith.Add($mover) }
                    }
                }

                $logState = Get-LogState -Since $start
                $logGrew = $logBytes -ge 0 -and $logState.bytes -ne $logBytes -and $null -ne $logState.newest
                if ($logGrew) { $busyWith.Add("writing $($logState.newest.Name)") }
                $logBytes = $logState.bytes

                # Still installing: Windows Installer is mid-install, a log grew, or an installer's own program is running.
                # The app an installer starts once it's done doesn't count, however busy it is.
                $installerRunning = @($alive | Where-Object { [string]$_.Name -match $installerPattern })
                if ($msiBusy -or $logGrew -or $installerRunning.Count -gt 0 -or $null -eq $exitedAt) { $lastInstalling = $now }

                # What's running now, newest first: usually the package being installed is the newest.
                $running = @($watched | Where-Object { $null -ne $_.CreationDate -and $_.CreationDate -ge $since -and -not ($_.Name -eq 'msiexec.exe' -and [string]$_.CommandLine -match '\s/V\s*$') } |
                    Sort-Object -Property CreationDate -Descending | Select-Object -First 5 | ForEach-Object {
                        $key = '{0}|{1}' -f $_.ProcessId, $_.CreationDate
                        $quiet = if ($moved.ContainsKey($key)) { ($now - $moved[$key]).TotalSeconds } else { 0 }
                        [ordered]@{ name = [string]$_.Name; commandLine = (Format-CommandLine -Text $_.CommandLine); quietSeconds = [System.Math]::Round($quiet) }
                    })

                if ($busyWith.Count -gt 0 -or $firstCheck) { $lastActive = $now; $lastBusyWith = $busyWith -join ', ' }
                $idle = ($now - $lastActive).TotalSeconds
                if (Test-Path -LiteralPath $skipPath)
                {
                    Remove-Item -LiteralPath $skipPath -Force -ErrorAction SilentlyContinue
                    $skipped = $true
                }

                $visible = @()
                if ($alive.Count -gt 0)
                {
                    $visible = @(Get-Process -Id ($alive | ForEach-Object { [System.Int32]$_.ProcessId }) -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne [System.IntPtr]::Zero -and $_.MainWindowTitle })
                }
                if ($visible.Count -gt 0) { $window = $visible[0].MainWindowTitle }

                if ($now -ge $nextSave)
                {
                    $lastLog = Get-LastLogLine -File $logState.newest
                    $report.current = [ordered]@{
                        label = $Label; install = $Arguments; phase = $Phase; seconds = [System.Math]::Round($seconds)
                        busy = ($idle -lt 10); busyWith = $(if ($idle -lt 10) { $lastBusyWith } else { '' }); quietSeconds = [System.Math]::Round($idle)
                        windowsInstaller = $msiBusy; running = $running; lastLog = $lastLog
                    }
                    Save-Report
                    $nextSave = $now.AddSeconds(10)
                }
                if ($now -ge $nextNote)
                {
                    $state = if ($idle -lt 10) { "busy: $lastBusyWith" } else { "nothing happening for $([System.Math]::Round($idle)) s" }
                    $newest = if ($running.Count -gt 0) { ", running $($running[0].name)" } else { '' }
                    Write-Host "    $Phase for $([System.Math]::Round($seconds / 60)) min, $state$newest" -ForegroundColor DarkGray
                    $nextNote = $now.AddSeconds(60)
                }
                if ($now -ge $nextLogCopy)
                {
                    Save-InstallerLogs -Since $runStart -Destination $logsDir -Copied $copiedLogs
                    $nextLogCopy = $now.AddSeconds(60)
                }

                $stopped = $null
                if ($skipped)
                {
                    $stopped = 'Skipped'
                }
                elseif ($null -ne $exitedAt)
                {
                    if ($alive.Count -eq 0) { break }

                    # The installer has ended but left processes running, often the app it started. Stop once they're quiet,
                    # or once the app is installed (or removed) and nothing has been installing for 20 seconds.
                    $settled = ($now - $lastInstalling).TotalSeconds -ge 20 -and (Test-Goal -Goal $Goal -Keys $Keys)
                    if ($idle -ge 15 -or $settled -or ($now - $exitedAt).TotalSeconds -ge 600)
                    {
                        if ($visible.Count -gt 0 -and -not (Test-Goal -Goal $Goal -Keys $Keys))
                        {
                            $stopped = 'WaitingForInput'
                        }
                        else
                        {
                            Stop-Processes -Ids @($alive | ForEach-Object { [System.Int32]$_.ProcessId })
                            break
                        }
                    }
                }
                elseif ($visible.Count -gt 0 -and $idle -ge $config.idleWindowSeconds)
                {
                    $stopped = 'WaitingForInput'
                }
                elseif ($visible.Count -eq 0 -and $idle -ge $quietSeconds)
                {
                    $stopped = 'Stalled'
                }

                if ($null -eq $stopped -and $seconds -ge $config.timeoutSeconds) { $stopped = 'TimedOut' }
                if ($null -ne $stopped)
                {
                    $shot = Save-Screenshot -Path (Join-Path -Path $resultsDir -ChildPath "$Name.png")
                    $stuckOn = if ($running.Count -gt 0) { ('{0} {1}' -f $running[0].name, $running[0].commandLine).Trim() } else { '' }
                    $lastLog = Get-LastLogLine -File $(if ($null -ne $logState) { $logState.newest } else { $null })
                    Save-InstallerLogs -Since $runStart -Destination $logsDir -Copied $copiedLogs
                    $ids = @($alive | ForEach-Object { [System.Int32]$_.ProcessId })
                    if (-not $process.HasExited) { $ids = @($process.Id) + $ids }
                    Stop-Processes -Ids $ids
                    return [pscustomobject]@{ outcome = $stopped; exitCode = $null; seconds = [System.Math]::Round($seconds); window = $window; screenshot = $shot; stuckOn = $stuckOn; lastLog = $lastLog }
                }
            }

            if ($null -eq $exitCode) { $exitCode = $process.ExitCode }
            return [pscustomobject]@{ outcome = 'Finished'; exitCode = $exitCode; seconds = [System.Math]::Round(((Get-Date) - $start).TotalSeconds); window = ''; screenshot = ''; stuckOn = ''; lastLog = $null }
        }

        function Split-Command([System.String]$Command)
        {
            $c = $Command.Trim()
            if ($c.StartsWith('"'))
            {
                $end = $c.IndexOf('"', 1)
                if ($end -lt 0) { return @($c.Trim('"'), '') }
                return @($c.Substring(1, $end - 1), $c.Substring($end + 1).Trim())
            }
            $match = [System.Text.RegularExpressions.Regex]::Match($c, '\.exe(\s|$)', 'IgnoreCase')
            if ($match.Success)
            {
                return @($c.Substring(0, $match.Index + 4), $c.Substring($match.Index + $match.Length).Trim())
            }
            return @($c, '')
        }

        function Join-Arguments([System.String]$First, [System.String]$Second)
        {
            $tokens = [System.Collections.Generic.List[System.String]]::new()
            foreach ($text in $First, $Second)
            {
                foreach ($token in [System.Text.RegularExpressions.Regex]::Matches([string]$text, '"[^"]*"|\S+'))
                {
                    if (-not ($tokens | Where-Object { $_ -eq $token.Value })) { $tokens.Add($token.Value) }
                }
            }
            return ($tokens -join ' ')
        }

        function Get-UninstallCommands($App, $Candidate)
        {
            $commands = [System.Collections.Generic.List[System.String]]::new()
            $code = $App.productCode
            if (-not $code -and $App.uninstallString -match '(?i)msiexec(\.exe)?"?\s.*?(\{[0-9A-F-]{36}\})') { $code = $Matches[2] }
            if ($code) { $commands.Add("msiexec.exe /x $code /qn /norestart") }
            if ($App.quietUninstallString) { $commands.Add($App.quietUninstallString) }
            if ($App.uninstallString -and -not ($App.uninstallString -match '(?i)msiexec'))
            {
                $parts = Split-Command -Command $App.uninstallString
                foreach ($extra in @($Candidate.uninstall) + @($config.candidates | ForEach-Object { $_.uninstall }))
                {
                    $command = ('"{0}" {1}' -f $parts[0], (Join-Arguments -First $parts[1] -Second $extra)).Trim()
                    if (-not $commands.Contains($command)) { $commands.Add($command) }
                }
            }
            return @($commands | Select-Object -First 4)
        }

        function Invoke-Uninstall($App, $Candidate, [System.String]$Name, [System.String]$Label, [System.String]$Phase)
        {
            $first = $null
            $n = 0
            foreach ($command in (Get-UninstallCommands -App $App -Candidate $Candidate))
            {
                $n++
                if (-not (Wait-MsiIdle -Seconds 600 -Label $Label)) { break }
                Write-Host "    $Phase $($App.displayName): $command" -ForegroundColor DarkCyan
                $parts = Split-Command -Command $command
                $run = Invoke-Watched -FilePath $parts[0] -Arguments $parts[1] -Name "$Name-$n" -Label $Label -Phase $Phase -Goal 'Uninstall' -Keys @($App.key)
                $null = Wait-MsiIdle -Seconds 600 -Label $Label
                $gone = -not (Test-AppPresent -Key $App.key)
                $outcome = if ($run.outcome -ne 'Finished') { $run.outcome } elseif (-not $gone) { 'StillInstalled' } elseif ($successCodes -contains $run.exitCode) { 'Removed' } else { 'Failed' }
                $result = [pscustomobject]@{ command = $command; outcome = $outcome; exitCode = $run.exitCode }
                if ($outcome -eq 'Removed') { return $result }
                if ($null -eq $first) { $first = $result }
                if ($gone) { break }
            }
            if ($null -eq $first) { return [pscustomobject]@{ command = ''; outcome = 'NotTried'; exitCode = $null } }
            return $first
        }

        function Select-MainApp($Apps)
        {
            $words = @(([string]$config.productName) -split '\s+' | Where-Object { $_ })
            $score = { $name = $_.displayName; @($words | Where-Object { $name.IndexOf($_, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 }).Count }
            return $Apps | Sort-Object -Property @{ Expression = $score; Descending = $true }, @{ Expression = { [System.Int32]$_.windowsInstaller }; Descending = $false } | Select-Object -First 1
        }

        Write-Host 'Packwright switch finder' -ForegroundColor Green
        Write-Host 'Getting Windows Sandbox ready to install apps'
        $report.current = [ordered]@{ label = 'Windows Sandbox'; install = ''; phase = 'Getting Windows Sandbox ready'; seconds = 0; busy = $true }
        Save-Report
        $report.sandbox = Initialize-Sandbox -HostWindows ([System.String]$config.hostWindows)
        $pcWindows = if ($report.sandbox.host) { " on a PC running $($report.sandbox.host)" } else { '' }
        Write-Host "    Windows Sandbox reports Windows $($report.sandbox.windows)$pcWindows. Smart App Control check: $($report.sandbox.smartAppControl). Internet: $($report.sandbox.internet)." -ForegroundColor DarkGray

        # If the slow check is still on, each package can wait minutes with nothing happening.
        if ([string]$report.sandbox.smartAppControl -like 'Failed*') { $quietSeconds = [System.Math]::Max($quietSeconds, 900) }

        if ($config.sandboxCheck)
        {
            Write-Host 'Checking that it can install apps, with a small test package'
            $checkStart = Get-Date
            $report.current = [ordered]@{ label = 'Windows Sandbox'; install = ''; phase = 'Checking Windows Sandbox'; seconds = 0; busy = $true }
            Save-Report
            $report.sandbox.selfTest = Test-SandboxInstall -MsiPath (Join-Path -Path $PSScriptRoot -ChildPath $config.sandboxCheck.msi) -ProductCode $config.sandboxCheck.productCode -OnWait {
                $report.current.seconds = [System.Math]::Round(((Get-Date) - $checkStart).TotalSeconds)
                Save-Report
            }
            $check = $report.sandbox.selfTest
            Write-Host "    $($check.outcome): installed in $($check.installSeconds) s, removed in $($check.uninstallSeconds) s" -ForegroundColor DarkGray
            if (@('Passed', 'Slow', 'Missing') -notcontains $check.outcome)
            {
                $report.stopReason = 'Windows Sandbox couldn''t install a small test package, so the installer wasn''t tried.'
            }
        }
        $report.current = $null
        Save-Report
        Write-Host 'Each set of switches is given as long as the installer stays busy, so a large installer can take 10 to 20 minutes.'

        $index = 0
        foreach ($candidate in $(if ($report.stopReason) { @() } else { $config.candidates }))
        {
            $index++
            Write-Host ''
            Write-Host "[$index/$($config.candidates.Count)] Trying $($candidate.label): $($candidate.install)" -ForegroundColor Cyan
            try
            {
                if (-not (Wait-MsiIdle -Seconds 600 -Label $candidate.label))
                {
                    $report.stopReason = 'Windows Installer stayed busy with an earlier attempt, so the remaining switches weren''t tried.'
                    break
                }

                $before = @(Get-InstalledApps | ForEach-Object { $_.key })
                $run = Invoke-Watched -FilePath $installer -Arguments $candidate.install -Name "attempt-$index" -Label $candidate.label -Phase 'Installing' -Goal 'Install' -Keys $before
                $null = Wait-MsiIdle -Seconds 600 -Label $candidate.label
                $newApps = @(Get-InstalledApps | Where-Object { $before -notcontains $_.key })
                $appsAdded = @($newApps | Where-Object { -not $_.prerequisite })
                $outcome = $run.outcome
                if ($outcome -eq 'Finished')
                {
                    $outcome = if ($successCodes -notcontains $run.exitCode) { 'Failed' } elseif ($appsAdded.Count -gt 0) { 'Installed' } else { 'NoChange' }
                }

                $attempt = [ordered]@{
                    label = $candidate.label; install = $candidate.install; uninstall = $candidate.uninstall
                    outcome = $outcome; exitCode = $run.exitCode; seconds = $run.seconds; window = $run.window; screenshot = $run.screenshot
                    stuckOn = $run.stuckOn; lastLog = $run.lastLog
                    newApps = $newApps; uninstallCommand = ''; uninstallOutcome = 'NotTried'; uninstallExitCode = $null
                }
                $report.attempts.Add($attempt)
                Save-InstallerLogs -Since $runStart -Destination $logsDir -Copied $copiedLogs
                Save-Report
                Write-Host "    $outcome$(if ($null -ne $run.exitCode) { ", exit code $($run.exitCode)" })"

                if ($outcome -eq 'Installed')
                {
                    $main = Select-MainApp -Apps $appsAdded
                    $result = Invoke-Uninstall -App $main -Candidate $candidate -Name "attempt-$index-uninstall" -Label $candidate.label -Phase 'Uninstalling'
                    $attempt.uninstallCommand = $result.command
                    $attempt.uninstallOutcome = $result.outcome
                    $attempt.uninstallExitCode = $result.exitCode
                    Write-Host "    Uninstall: $($result.outcome)"
                    break
                }

                # Remove anything this attempt left installed, so the next one starts from a clean system.
                $left = @(Get-InstalledApps | Where-Object { -not $_.prerequisite -and $before -notcontains $_.key })
                foreach ($app in $left)
                {
                    $null = Invoke-Uninstall -App $app -Candidate $candidate -Name "attempt-$index-cleanup" -Label $candidate.label -Phase 'Cleaning up'
                }
                $still = @(Get-InstalledApps | Where-Object { -not $_.prerequisite -and $before -notcontains $_.key })
                if ($still.Count -gt 0)
                {
                    $report.stopReason = "$($still[0].displayName) was left installed by this attempt and couldn't be removed, so the remaining switches weren't tried on a clean system."
                    break
                }
            }
            catch
            {
                # Whatever went wrong is recorded, so the run ends with a reason instead of looking stuck.
                $report.stopReason = "The switch check stopped on an error while trying $($candidate.label): $($_.Exception.Message)"
                Write-Host "    $($report.stopReason)" -ForegroundColor Red
                Save-Report
                break
            }
        }

        try { Save-InstallerLogs -Since $runStart -Destination $logsDir -Copied $copiedLogs } catch { }
        Save-InstallerEvents -Since $runStart -Destination $logsDir
        $report.current = $null
        $report.finished = $true
        Save-Report
        Write-Host ''
        Write-Host 'Finished. Packwright reads the results from the Results folder. You can close Windows Sandbox.' -ForegroundColor Green
        try { Stop-Transcript | Out-Null } catch { }
        """;
}
