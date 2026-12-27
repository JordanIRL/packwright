using System.Diagnostics;
using System.Text;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

/// <summary>A module with the name of the one that signs in to Microsoft Graph, so tests never look for, install or use the real one.</summary>
internal static class StandInGraphModule
{
    /// <summary>Adds the module to a folder of modules, laid out as PowerShell does, and returns the path of its manifest.</summary>
    public static string AddTo(string modules, string version)
    {
        var folder = Directory.CreateDirectory(Path.Combine(modules, "Microsoft.Graph.Authentication", version)).FullName;
        File.WriteAllText(Path.Combine(folder, "Microsoft.Graph.Authentication.psm1"), "function Connect-MgGraph { }");
        var manifest = Path.Combine(folder, "Microsoft.Graph.Authentication.psd1");
        File.WriteAllText(manifest, $"@{{ RootModule = 'Microsoft.Graph.Authentication.psm1'; ModuleVersion = '{version}'; FunctionsToExport = 'Connect-MgGraph' }}");
        return manifest;
    }

    /// <summary>
    /// Runs a publish as the app does, without its window. <paramref name="folders"/> stand in for the PC's own Documents and
    /// Program Files, so a copy of the real module there doesn't matter.
    /// </summary>
    public static async Task<int> RunAsync(PublishLaunch launch, string windowsPowerShellModules, (string Documents, string ProgramFiles)? folders = null)
    {
        launch.Start.CreateNoWindow = true;
        var modulePath = windowsPowerShellModules + ";" + Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");
        launch.Start.Environment["PSModulePath"] = modulePath;
        if (folders is var (documents, programFiles))
        {
            const string findDocuments = "[System.Environment]::GetFolderPath('MyDocuments')";
            Assert.Contains(findDocuments, launch.Command);

            // Windows sets ProgramFiles again for each new process, and Windows PowerShell adds the folder of modules for all
            // users to PSModulePath as it starts. Both are changed once it runs.
            var command = $"$env:ProgramFiles = '{programFiles}'\r\n$env:PSModulePath = '{modulePath}'\r\n{launch.Command.Replace(findDocuments, $"'{documents}'")}";
            launch.Start.ArgumentList[^1] = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        }

        using var process = Process.Start(launch.Start)!;
        await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token);
        return process.ExitCode;
    }
}
