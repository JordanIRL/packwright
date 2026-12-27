using System.Reflection;
using Microsoft.Win32.SafeHandles;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("Packwright.Core.Tests.TestRunFramework", "Packwright.Core.Tests")]

namespace Packwright.Core.Tests;

internal static class TestPaths
{
    private static readonly Lazy<string> RunRoot = new(CreateRunRoot);

    public static string Fixtures => Path.Combine(AppContext.BaseDirectory, "Fixtures");

    public static string Msi => Path.Combine(Fixtures, "Installers", "ContosoAgent-2.4.1-x64.msi");

    public static string NsisExe => Path.Combine(Fixtures, "Installers", "FabrikamNotes-5.2.0-setup.exe");

    public static string ToolkitTemplate => Path.Combine(Fixtures, "Toolkit-4.1.8");

    public static string V4Template => Path.Combine(Fixtures, "Scripts", "Invoke-AppDeployToolkit-4.1.8.ps1");

    public static string V3Template => Path.Combine(Fixtures, "Scripts", "Deploy-Application-3.10.2.ps1");

    public static string NewTempDirectory()
    {
        var dir = Path.Combine(RunRoot.Value, Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Creates a temporary directory that is deleted when disposed.</summary>
    public static TempDirectory Temp() => new(NewTempDirectory());

    /// <summary>Keeps a folder from being renamed until disposed, as Windows Sandbox does with the folders it shares.</summary>
    public static SafeFileHandle HoldOpen(string folder)
    {
        const FileOptions backupSemantics = (FileOptions)0x02000000;
        return File.OpenHandle(folder, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, backupSemantics);
    }

    /// <summary>A toolkit folder that looks like the 4.1.8 template, with a placeholder launcher.</summary>
    public static string CreateToolkit()
    {
        var dir = NewTempDirectory();
        Packaging.ToolkitLibrary.CopyDirectory(ToolkitTemplate, dir);
        File.WriteAllBytes(Path.Combine(dir, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
        Directory.CreateDirectory(Path.Combine(dir, "Files"));
        Directory.CreateDirectory(Path.Combine(dir, "SupportFiles"));
        return dir;
    }

    /// <summary>A toolkit folder with only what a library needs to list it.</summary>
    public static void CreateToolkitFolder(string dir, string version, string prerelease)
    {
        var mod = Directory.CreateDirectory(Path.Combine(dir, "PSAppDeployToolkit")).FullName;
        File.WriteAllBytes(Path.Combine(dir, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
        var preLine = prerelease.Length > 0 ? $"Prerelease = '{prerelease}'" : "# Prerelease = ''";
        File.WriteAllText(Path.Combine(mod, "PSAppDeployToolkit.psd1"), $$"""
            @{
                ModuleVersion = '{{version}}'
                PrivateData = @{
                    PSData = @{
                        {{preLine}}
                    }
                }
            }
            """);
    }

    public static void CreateJunction(string junctionPath, string targetPath)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = System.Diagnostics.Process.Start(psi)!;
        proc.WaitForExit(10_000);
        Assert.Equal(0, proc.ExitCode);
    }

    internal static void CleanupRunRoot()
    {
        if (RunRoot.IsValueCreated)
        {
            TryDeleteRunRoot(RunRoot.Value);
        }
    }

    private static string CreateRunRoot()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "packwright-tests");
        var root = Path.Combine(
            baseDir,
            $"run-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(root);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupRunRoot();
        _ = Task.Run(() => TryCleanupStaleRunRoots(baseDir, root));
        return root;
    }

    private static void TryDeleteRunRoot(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        try
        {
            var children = Directory.GetDirectories(root);
            if (children.Length > 1)
            {
                Parallel.ForEach(children, TryDeleteDirectory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        TryDeleteDirectory(root);
    }

    private static void TryCleanupStaleRunRoots(string baseDir, string currentRoot)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(baseDir, "run-*"))
            {
                if (string.Equals(dir, currentRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = Path.GetFileName(dir);
                var parts = name.Split('-');
                if (parts.Length < 3 || !int.TryParse(parts[1], out var pid) || pid <= 0)
                {
                    continue;
                }

                if (IsProcessAliveForDirectory(pid, dir))
                {
                    continue;
                }

                TryDeleteRunRoot(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsProcessAliveForDirectory(int pid, string dir)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return false;
            }

            try
            {
                return process.StartTime <= Directory.GetCreationTime(dir).AddSeconds(5);
            }
            catch (Exception)
            {
                // Cannot inspect StartTime (for example an elevated process); assume alive.
                return true;
            }
        }
        catch (ArgumentException)
        {
            // No process with this PID is running.
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    internal static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fall back to best-effort per-entry cleanup so one locked or read-only file
            // does not leave the rest of the test run's temp directories behind.
        }

        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            foreach (var file in Directory.EnumerateFiles(path))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            foreach (var sub in Directory.EnumerateDirectories(path))
            {
                try
                {
                    Directory.Delete(sub, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public sealed class TempDirectory(string path) : IDisposable
    {
        public string Path { get; } = path;

        public static implicit operator string(TempDirectory dir) => dir.Path;

        public override string ToString() => Path;

        public void Dispose() => TryDeleteDirectory(Path);
    }
}

/// <summary>
/// Cleans up the per-run temporary directory before the test assembly finishes so vstest
/// waits for deletion instead of terminating testhost mid-cleanup during ProcessExit.
/// </summary>
public sealed class TestRunFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class Executor(
        AssemblyName assemblyName,
        ISourceInformationProvider sourceInformationProvider,
        IMessageSink diagnosticMessageSink)
        : XunitTestFrameworkExecutor(assemblyName, sourceInformationProvider, diagnosticMessageSink)
    {
        protected override async void RunTestCases(
            IEnumerable<IXunitTestCase> testCases,
            IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions)
        {
            using var assemblyRunner = new AssemblyRunner(
                TestAssembly,
                testCases,
                DiagnosticMessageSink,
                executionMessageSink,
                executionOptions);
            await assemblyRunner.RunAsync();
        }
    }

    private sealed class AssemblyRunner(
        ITestAssembly testAssembly,
        IEnumerable<IXunitTestCase> testCases,
        IMessageSink diagnosticMessageSink,
        IMessageSink executionMessageSink,
        ITestFrameworkExecutionOptions executionOptions)
        : XunitTestAssemblyRunner(
            testAssembly,
            testCases,
            diagnosticMessageSink,
            executionMessageSink,
            executionOptions)
    {
        protected override async Task BeforeTestAssemblyFinishedAsync()
        {
            await base.BeforeTestAssemblyFinishedAsync();
            TestPaths.CleanupRunRoot();
        }
    }
}
