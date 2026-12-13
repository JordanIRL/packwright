using System.Text;
using System.Xml.Linq;

namespace Packwright.Core.Packaging;

/// <summary>
/// Creates Windows Sandbox configurations that run the package in a clean, disposable Windows instance and
/// copy the toolkit logs back to the host.
/// </summary>
public static class SandboxConfig
{
    public const string SandboxPackageFolder = @"C:\Package";
    public const string SandboxToolsFolder = @"C:\Packwright";

    public static void Write(string packageDir, string sandboxDir)
    {
        Directory.CreateDirectory(sandboxDir);
        Directory.CreateDirectory(Path.Combine(sandboxDir, "Logs"));
        File.WriteAllText(Path.Combine(sandboxDir, "Run-Test.ps1"), RunnerScript(), new UTF8Encoding(true));
        foreach (var (file, mode) in new[] { ("Test-Install.wsb", "Install"), ("Test-InstallUninstall.wsb", "InstallUninstall"), ("Test-Interactive.wsb", "Interactive") })
        {
            File.WriteAllText(Path.Combine(sandboxDir, file), Wsb(packageDir, sandboxDir, mode), new UTF8Encoding(false));
        }
    }

    public static string Wsb(string packageDir, string sandboxDir, string mode)
    {
        var doc = new XElement("Configuration",
            new XElement("VGpu", "Enable"),
            new XElement("Networking", "Enable"),
            new XElement("MappedFolders",
                new XElement("MappedFolder",
                    new XElement("HostFolder", ToWindowsPath(packageDir)),
                    new XElement("SandboxFolder", SandboxPackageFolder),
                    new XElement("ReadOnly", "true")),
                new XElement("MappedFolder",
                    new XElement("HostFolder", ToWindowsPath(sandboxDir)),
                    new XElement("SandboxFolder", SandboxToolsFolder),
                    new XElement("ReadOnly", "false"))),
            new XElement("LogonCommand",
                new XElement("Command", $"powershell.exe -ExecutionPolicy Bypass -NoProfile -File {SandboxToolsFolder}\\Run-Test.ps1 -Mode {mode}")));
        return doc.ToString();
    }

    private static string ToWindowsPath(string path) => OperatingSystem.IsWindows() ? Path.GetFullPath(path) : path;

    public static string RunnerScript() =>
        """
        <#
        .SYNOPSIS
        Runs a PSAppDeployToolkit package inside Windows Sandbox and copies the logs back to the host.

        .PARAMETER Mode
        Install: silent install. InstallUninstall: silent install followed by a silent uninstall.
        Interactive: install showing every dialog, as a user would see it.
        #>
        [CmdletBinding()]
        param
        (
            [ValidateSet('Install', 'InstallUninstall', 'Interactive')]
            [System.String]$Mode = 'Install'
        )

        $package = 'C:\Package\Invoke-AppDeployToolkit.exe'
        $logTarget = Join-Path -Path $PSScriptRoot -ChildPath "Logs\$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        $null = New-Item -Path $logTarget -ItemType Directory -Force
        $results = [System.Collections.Generic.List[System.Object]]::new()

        function Invoke-Deployment([System.String]$DeploymentType, [System.String]$DeployMode)
        {
            Write-Host "Running $DeploymentType ($DeployMode)..." -ForegroundColor Cyan
            $start = Get-Date
            $process = Start-Process -FilePath $package -ArgumentList "-DeploymentType $DeploymentType -DeployMode $DeployMode" -Wait -PassThru
            $results.Add([pscustomobject]@{ Deployment = $DeploymentType; Mode = $DeployMode; ExitCode = $process.ExitCode; Duration = '{0:mm\:ss}' -f ((Get-Date) - $start) })
        }

        switch ($Mode)
        {
            'Install' { Invoke-Deployment -DeploymentType Install -DeployMode Silent }
            'InstallUninstall' { Invoke-Deployment -DeploymentType Install -DeployMode Silent; Invoke-Deployment -DeploymentType Uninstall -DeployMode Silent }
            'Interactive' { Invoke-Deployment -DeploymentType Install -DeployMode Interactive }
        }

        foreach ($folder in "$env:WinDir\Logs\Software", "$env:ProgramData\Logs\Software")
        {
            if (Test-Path -LiteralPath $folder)
            {
                Copy-Item -Path "$folder\*" -Destination $logTarget -Recurse -Force
            }
        }

        $results | Format-Table -AutoSize | Out-String | Write-Host
        $results | ConvertTo-Json | Set-Content -Path (Join-Path -Path $logTarget -ChildPath 'Results.json')
        Write-Host "Logs copied to $logTarget" -ForegroundColor Green
        Read-Host -Prompt 'Press Enter to close'
        """;
}
