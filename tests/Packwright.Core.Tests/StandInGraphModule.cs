using System.Diagnostics;
using System.Management.Automation;
using System.Text;
using Packwright.Core.Generation;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

/// <summary>
/// A module with the name of the one that signs in to Microsoft Graph, so tests never look for, install or use the real one.
/// Every test that runs a publish does it through here, in Windows PowerShell and with folders of its own for Documents and
/// Program Files. With the PC's own folders, a copy of the real module there would open a real sign-in.
/// </summary>
internal static class StandInGraphModule
{
    /// <summary>Adds the module to a folder of modules, laid out as PowerShell does, and returns the path of its manifest.</summary>
    public static string AddTo(string modules, string version, string script = "function Connect-MgGraph { }")
    {
        var folder = Directory.CreateDirectory(Path.Combine(modules, "Microsoft.Graph.Authentication", version)).FullName;
        File.WriteAllText(Path.Combine(folder, "Microsoft.Graph.Authentication.psm1"), script);
        var manifest = Path.Combine(folder, "Microsoft.Graph.Authentication.psd1");
        File.WriteAllText(manifest, $"@{{ RootModule = 'Microsoft.Graph.Authentication.psm1'; ModuleVersion = '{version}'; FunctionsToExport = '*' }}");
        return manifest;
    }

    /// <summary>Empty folders inside <paramref name="work"/> that stand in for the PC's own Documents and Program Files.</summary>
    public static (string Documents, string ProgramFiles) FoldersIn(string work) =>
        (Directory.CreateDirectory(Path.Combine(work, "Documents")).FullName, Directory.CreateDirectory(Path.Combine(work, "Program Files")).FullName);

    /// <summary>
    /// Runs a publish as the app does, without its window. <paramref name="folders"/> stand in for the PC's own Documents and
    /// Program Files, so a copy of the real module there doesn't matter.
    /// </summary>
    public static Task<int> RunAsync(PublishLaunch launch, string windowsPowerShellModules, (string Documents, string ProgramFiles) folders)
    {
        const string findDocuments = "[System.Environment]::GetFolderPath('MyDocuments')";
        Assert.Contains(findDocuments, launch.Command);
        return StartAsync(launch.Start, launch.Command.Replace(findDocuments, $"'{folders.Documents}'"), windowsPowerShellModules, folders);
    }

    /// <summary>
    /// Runs a generated publish script by itself, with <paramref name="moduleScript"/> as the commands of the stand-in module.
    /// Throws the error that stops it, and fails on any other error it writes.
    /// </summary>
    public static void RunScript(string script, string arguments, string moduleScript, string before = "", string? workingDirectory = null)
    {
        var work = TestPaths.NewTempDirectory();
        var modules = Path.Combine(work, "Modules");
        var manifest = AddTo(modules, GraphSignIn.ModuleVersion, moduleScript);
        var (stopped, written) = (Path.Combine(work, "stopped.txt"), Path.Combine(work, "errors.txt"));
        var command = $$"""
            Import-Module -Name '{{manifest}}' -Global -ErrorAction Stop
            {{before}}
            Set-Location -LiteralPath '{{workingDirectory ?? work}}'
            try
            {
                & '{{script}}' {{arguments}} 2>&1 | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] } |
                    ForEach-Object { [System.IO.File]::AppendAllText('{{written}}', "$_`r`n") }
            }
            catch { [System.IO.File]::WriteAllText('{{stopped}}', $_.Exception.Message) }
            """;
        var start = new ProcessStartInfo(Validation.WindowsPowerShell.ExePath()) { UseShellExecute = false, WorkingDirectory = work };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-EncodedCommand", string.Empty })
        {
            start.ArgumentList.Add(argument);
        }

        var exitCode = Task.Run(() => StartAsync(start, command, modules, FoldersIn(work))).GetAwaiter().GetResult();
        if (File.Exists(stopped))
        {
            throw new RuntimeException(File.ReadAllText(stopped));
        }

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, File.Exists(written) ? File.ReadAllText(written) : string.Empty);
    }

    private static async Task<int> StartAsync(ProcessStartInfo start, string command, string modules, (string Documents, string ProgramFiles) folders)
    {
        var tests = Path.Combine(Path.GetTempPath(), "packwright-tests");
        Assert.All([modules, folders.Documents, folders.ProgramFiles], folder => Assert.True(FileTree.IsInside(folder, tests), $"{folder} isn't a test's own folder."));

        start.CreateNoWindow = true;
        var modulePath = modules + ";" + Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");
        start.Environment["PSModulePath"] = modulePath;

        // Windows sets ProgramFiles again for each new process, and Windows PowerShell adds the folder of modules for all
        // users to PSModulePath as it starts. Both are changed once it runs.
        start.ArgumentList[^1] = Convert.ToBase64String(Encoding.Unicode.GetBytes($"$env:ProgramFiles = '{folders.ProgramFiles}'\r\n$env:PSModulePath = '{modulePath}'\r\n{command}"));
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await process.WaitForExitAsync(timeout.Token);
        return process.ExitCode;
    }
}

public class StandInGraphModuleTests
{
    [Fact]
    public async Task APublishInATestAlwaysHasItsOwnDocumentsAndProgramFiles()
    {
        Assert.DoesNotContain(typeof(StandInGraphModule).GetMethod(nameof(StandInGraphModule.RunAsync))!.GetParameters(), p => p.IsOptional);

        // The PC's own folders are refused before anything starts.
        using var work = TestPaths.Temp();
        var launch = IntunePublisher.CreateRemediationLaunch(work, new Models.PackageProject(), Path.Combine(work, "result.json"));
        launch.Start.FileName = Path.Combine(work, "missing.exe");
        var own = StandInGraphModule.FoldersIn(work);
        var pcs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        foreach (var folders in new[] { (pcs, own.ProgramFiles), (own.Documents, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) })
        {
            var refused = await Record.ExceptionAsync(() => StandInGraphModule.RunAsync(launch, Path.Combine(work, "Modules"), folders));
            Assert.Contains("isn't a test's own folder", refused!.Message);
        }
    }
}
