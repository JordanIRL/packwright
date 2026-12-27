using System.Diagnostics;
using System.Management.Automation;
using System.Text;

namespace Packwright.Core.Tests;

/// <summary>Runs PowerShell a test wrote or generated.</summary>
internal static class PowerShellRunner
{
    /// <summary>The value of an expression as text, in this process.</summary>
    internal static string EvaluatePowerShellExpression(string expression, string setup = "")
    {
        using var ps = PowerShell.Create();
        ps.AddScript("$ErrorActionPreference = 'Stop'\n" + setup + "\n" + expression);
        var results = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join(Environment.NewLine, ps.Streams.Error.Select(e => e.ToString())));
        return Assert.Single(results)?.BaseObject?.ToString() ?? string.Empty;
    }

    /// <summary>Runs a script file in Windows PowerShell 5.1, as devices do.</summary>
    internal static (int ExitCode, string StdOut, string StdErr) RunWindowsPowerShell(string scriptPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\WindowsPowerShell\v1.0\powershell.exe"),
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(60_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            Assert.Fail("Windows PowerShell timed out after 60 seconds.");
        }

        return (proc.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
    }
}
