using System.Text.Json;
using System.Text.Json.Serialization;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>One check made during a package test.</summary>
public sealed class TestCheck
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;

    /// <summary>passed, warning, failed, skipped or info.</summary>
    public string Status { get; set; } = string.Empty;

    public string Detail { get; set; } = string.Empty;
    public string Run { get; set; } = string.Empty;

    [JsonIgnore] public bool IsPassed => Status == "passed";
    [JsonIgnore] public bool IsWarning => Status == "warning";
    [JsonIgnore] public bool IsFailed => Status == "failed";
    [JsonIgnore] public bool IsNeutral => Status is "skipped" or "info";
}

/// <summary>One run of the package during a test.</summary>
public sealed class TestRun
{
    public string Run { get; set; } = string.Empty;
    public string DeploymentType { get; set; } = string.Empty;
    public string DeployMode { get; set; } = string.Empty;
    /// <summary>Exit code, or null when the package was still running at the time limit and was stopped.</summary>
    public int? ExitCode { get; set; }

    /// <summary>success, softReboot, hardReboot, retry, failed or timedOut.</summary>
    public string Result { get; set; } = string.Empty;
    public double Seconds { get; set; }
}

/// <summary>An entry the install added to Installed apps (the Uninstall registry keys).</summary>
public sealed class TestApp
{
    /// <summary>The Uninstall key's name: a product code, a bundle ID or a name.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The whole registry path of the key. Empty in older tests.</summary>
    public string Path { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
    public string InstallLocation { get; set; } = string.Empty;

    /// <summary>The app's main program and its file version. Empty when the test couldn't tell, and in older tests.</summary>
    public string MainFile { get; set; } = string.Empty;

    public string MainFileVersion { get; set; } = string.Empty;

    /// <summary>True for a Windows Installer (MSI) entry; null when the test didn't say.</summary>
    public bool? Msi { get; set; }

    /// <summary>True for an entry Installed apps doesn't show, such as a part of a bundle or an update.</summary>
    public bool Hidden { get; set; }

    /// <summary>Whether the uninstall removed it; null when the test didn't uninstall.</summary>
    public bool? Removed { get; set; }
}

/// <summary>One of the two packages an upgrade test used.</summary>
public sealed class TestInput
{
    /// <summary>The app's name and version.</summary>
    public string App { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;
    public Guid? BuildId { get; set; }

    /// <summary>Identifies the package's files, also for a package that Packwright didn't build.</summary>
    public string Fingerprint { get; set; } = string.Empty;

    public string Folder { get; set; } = string.Empty;

    internal static TestInput Clean(TestInput input)
    {
        input.App ??= string.Empty;
        input.Version ??= string.Empty;
        input.Fingerprint ??= string.Empty;
        input.Folder ??= string.Empty;
        return input;
    }
}

/// <summary>Results written by Run-Test.ps1 or Run-UpgradeTest.ps1 in Windows Sandbox.</summary>
public sealed class TestReport
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public Guid? BuildId { get; set; }
    public string Scenario { get; set; } = string.Empty;
    public string AppName { get; set; } = string.Empty;
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Finished { get; set; }

    /// <summary>When the test last saved its results. A test that is still running saves at least every 30 seconds.</summary>
    public DateTimeOffset? Heartbeat { get; set; }

    public string Computer { get; set; } = string.Empty;
    public string Windows { get; set; } = string.Empty;
    public List<TestRun> Runs { get; set; } = [];
    public List<TestCheck> Checks { get; set; } = [];
    public List<string> Leftovers { get; set; } = [];

    /// <summary>In an upgrade test, the package installed first. Null in every other test.</summary>
    public TestInput? Previous { get; set; }

    /// <summary>In an upgrade test, the package installed over it.</summary>
    public TestInput? Target { get; set; }

    /// <summary>In an upgrade test, what should have happened. See <see cref="UpgradeExpectation"/>.</summary>
    public string Expected { get; set; } = string.Empty;

    /// <summary>In an upgrade test, the leftovers that came with the previous package.</summary>
    public List<string> PreviousLeftovers { get; set; } = [];

    /// <summary>Everything the install added to Installed apps. Older tests only have the names in the checks.</summary>
    public List<TestApp> Apps { get; set; } = [];

    public List<string> Logs { get; set; } = [];

    /// <summary>What the test found out about Windows Sandbox before running the package.</summary>
    public SandboxInfo? Sandbox { get; set; }

    /// <summary>Which Windows the test ran on, for one line.</summary>
    [JsonIgnore]
    public string WindowsText => Sandbox?.WindowsShortText(WindowsBuild.ThisPc()) is { Length: > 0 } text ? text : Windows;

    [JsonIgnore] public string Folder { get; set; } = string.Empty;

    /// <summary>When results.json was last written.</summary>
    [JsonIgnore] public DateTime WrittenUtc { get; set; }

    /// <summary>How long an unfinished test can go without saving before it counts as stopped.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    /// <summary>The last sign of life from the test.</summary>
    [JsonIgnore]
    public DateTime LastSignUtc => Heartbeat is { } h && h.UtcDateTime > WrittenUtc ? h.UtcDateTime : WrittenUtc;

    /// <summary>
    /// True when the test never finished and has stopped saving, for example because Windows Sandbox was closed.
    /// </summary>
    public bool StoppedEarlyAt(DateTime utcNow) => !IsFinished && WrittenUtc != default && utcNow - LastSignUtc > StaleAfter;

    [JsonIgnore] public bool StoppedEarly => StoppedEarlyAt(DateTime.UtcNow);

    [JsonIgnore] public bool IsRunning => !IsFinished && !StoppedEarly;

    [JsonIgnore] public bool IsFinished => Finished is not null;
    [JsonIgnore] public int PassedCount => Checks.Count(c => c.IsPassed);
    [JsonIgnore] public int WarningCount => Checks.Count(c => c.IsWarning);
    [JsonIgnore] public int FailedCount => Checks.Count(c => c.IsFailed);
    [JsonIgnore] public bool Succeeded => IsFinished && FailedCount == 0 && PassedCount > 0;

    [JsonIgnore] public bool IsUpgrade => ScenarioValue == TestScenario.Upgrade;

    /// <summary>"Contoso Agent 2.3.0 → Contoso Agent 2.4.1", for an upgrade test.</summary>
    [JsonIgnore]
    public string InputsText => IsUpgrade && Previous is { } from && Target is { } to ? $"{from.App} → {to.App}" : string.Empty;

    /// <summary>Old reports have no build ID. Only accept those for an older build they postdate.</summary>
    public bool MatchesBuild(ProjectStatus status) => status.LastBuilt is { } built
        && BuildId == status.LastBuildId
        && (BuildId is not null || (Started ?? Finished) >= built);

    /// <summary>The latest test of the package on its own. An upgrade test says nothing about a clean install.</summary>
    public static TestReport? LatestForBuild(IEnumerable<TestReport> reports, ProjectStatus status) =>
        Latest(reports.Where(r => !r.IsUpgrade), status);

    /// <summary>The latest upgrade test that installed this build over a previous package.</summary>
    public static TestReport? LatestUpgradeForBuild(IEnumerable<TestReport> reports, ProjectStatus status) =>
        Latest(reports.Where(r => r is { IsUpgrade: true, Previous: not null }), status);

    private static TestReport? Latest(IEnumerable<TestReport> reports, ProjectStatus status) =>
        reports.Where(r => r.IsFinished && r.MatchesBuild(status) && (r.PassedCount > 0 || r.FailedCount > 0))
            .MaxBy(r => r.Finished);

    [JsonIgnore]
    public TestScenario? ScenarioValue =>
        !string.IsNullOrWhiteSpace(Scenario)
        && !int.TryParse(Scenario.Trim(), out _)
        && Enum.TryParse<TestScenario>(Scenario.Trim(), ignoreCase: true, out var s)
        && Enum.IsDefined(s)
            ? s
            : null;

    [JsonIgnore]
    public string Title => ScenarioValue is { } s ? SandboxConfig.Title(s) : Scenario;

    [JsonIgnore]
    public string Summary => !IsFinished
        ? StoppedEarly ? $"Stopped before finishing, {Checks.Count} {(Checks.Count == 1 ? "check" : "checks")} done" : $"Running: {Checks.Count} {(Checks.Count == 1 ? "check" : "checks")} so far"
        : FailedCount > 0
            ? $"{FailedCount} failed, {WarningCount} {(WarningCount == 1 ? "warning" : "warnings")}, {PassedCount} passed"
            : PassedCount == 0 ? "No checks passed or failed. Run the test again."
            : WarningCount > 0 ? $"Passed with {WarningCount} {(WarningCount == 1 ? "warning" : "warnings")}"
            : PassedCount == 1 ? "1 check passed"
            : $"All {PassedCount} checks passed";

    /// <summary>"Full lifecycle, 3 Dec 14:05", for picking an earlier test.</summary>
    [JsonIgnore]
    public string ListLabel => (Finished ?? Started) is { } t ? $"{Title}, {t.ToLocalTime():d MMM HH:mm}" : Title;

    public static TestReport? Read(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var report = JsonSerializer.Deserialize<TestReport>(stream, JsonOptions);
            if (report?.Checks is null || report.Checks.Any(c => c is null)
                || report.Runs is null || report.Runs.Any(r => r is null)
                || report.Leftovers is null || report.Leftovers.Any(l => l is null)
                || report.Apps is null || report.Apps.Any(a => a is null)
                || report.PreviousLeftovers is null || report.PreviousLeftovers.Any(l => l is null)
                || report.Logs is null || report.Logs.Any(l => l is null))
            {
                return null;
            }

            report.Scenario ??= string.Empty;
            report.AppName ??= string.Empty;
            report.Computer ??= string.Empty;
            report.Windows ??= string.Empty;
            report.Expected ??= string.Empty;
            foreach (var input in new[] { report.Previous, report.Target }.OfType<TestInput>())
            {
                TestInput.Clean(input);
            }

            foreach (var check in report.Checks)
            {
                check.Id ??= string.Empty;
                check.Title ??= string.Empty;
                check.Status ??= string.Empty;
                check.Detail ??= string.Empty;
                check.Run ??= string.Empty;
            }

            foreach (var run in report.Runs)
            {
                run.Run ??= string.Empty;
                run.DeploymentType ??= string.Empty;
                run.DeployMode ??= string.Empty;
                run.Result ??= string.Empty;
            }

            foreach (var app in report.Apps)
            {
                app.Key ??= string.Empty;
                app.Name ??= string.Empty;
                app.Version ??= string.Empty;
                app.Publisher ??= string.Empty;
                app.InstallLocation ??= string.Empty;
                app.Path ??= string.Empty;
                app.MainFile ??= string.Empty;
                app.MainFileVersion ??= string.Empty;
            }

            if (report.Sandbox is { } sandbox)
            {
                sandbox.Windows ??= string.Empty;
                sandbox.Host ??= string.Empty;
                sandbox.User ??= string.Empty;
                sandbox.SmartAppControl ??= string.Empty;
                sandbox.RealtimeScanning ??= string.Empty;
                sandbox.Internet ??= string.Empty;
                sandbox.WebView2 ??= string.Empty;
                if (sandbox.SelfTest is { } selfTest)
                {
                    selfTest.Outcome ??= string.Empty;
                    selfTest.Detail ??= string.Empty;
                }
            }

            report.Folder = Path.GetDirectoryName(file) ?? string.Empty;
            report.WrittenUtc = File.GetLastWriteTimeUtc(file);
            try
            {
                LeftoverAnalysis.Annotate(report);
            }
            catch (Exception)
            {
                // Keep the original Sandbox checks if this report can't be classified.
            }

            return report;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Reports in <paramref name="sandboxDir"/>\Results, newest first.</summary>
    public static IReadOnlyList<TestReport> ReadAll(string sandboxDir)
    {
        var results = Path.Combine(sandboxDir, "Results");
        if (!Directory.Exists(results))
        {
            return [];
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        return Directory.EnumerateFiles(results, "results.json", options)
            .OrderByDescending(SafeLastWriteTimeUtc)
            .Select(Read)
            .OfType<TestReport>()
            .ToList();
    }

    private static DateTime SafeLastWriteTimeUtc(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }
}
