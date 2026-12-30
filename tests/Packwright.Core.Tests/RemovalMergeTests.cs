using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Validation;
using static Packwright.Core.Tests.RemovalRemediationTests;

namespace Packwright.Core.Tests;

/// <summary>What one removal remediation keeps from several installers of an app.</summary>
public class RemovalMergeTests
{
    private const string InnoSwitches = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART";
    private const string BundleSwitches = "/uninstall /quiet /norestart";
    private const string Machine = @"Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    private static PackageProject Project(InstallerFramework framework, string switches, string version, string file = "setup.exe", string entryKey = "") =>
        ProjectFactory.CreateForRemovalFromInstaller(file, new InstallerAnalysis
        {
            Kind = InstallerKind.Exe, Framework = framework, FileName = file, ProductName = "Contoso Brake", ProductVersion = version, CompanyName = "Contoso",
            SilentInstallArgs = switches, SilentUninstallArgs = switches,
            Entry = entryKey.Length > 0 ? new DeclaredEntry { Key = entryKey, DisplayName = "Contoso Brake", DisplayVersion = version } : null,
        });

    [Fact]
    public void EachKindOfUninstallerGetsItsOwnSwitchesFromAMergedRemediation()
    {
        var inno = Project(InstallerFramework.InnoSetup, InnoSwitches, "3.0");
        var plan = RemovalPlan.Merge([
            RemovalPlan.For(inno),
            RemovalPlan.For(Project(InstallerFramework.WixBurn, BundleSwitches, "2.0")),
            RemovalPlan.For(Project(InstallerFramework.Nsis, "/S", "1.0")),
        ]);
        var rule = Assert.Single(plan.Names);
        Assert.Equal(InnoSwitches, rule.Arguments);
        Assert.Equal([BundleSwitches, "/S"], rule.OtherArguments);

        var script = RemovalRemediation.RemediationScript(inno, plan);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        using var ps = Shell(script);
        var calls = Run(ps, """
            $ErrorActionPreference = 'Stop'
            $elevated = $true
            $calls = [System.Collections.Generic.List[string]]::new()
            function Test-MachineExecutable { $true }
            function Test-Path($LiteralPath, $PathType) { return $PathType -eq 'Leaf' }
            function Start-Uninstaller($FilePath, $Arguments) { $calls.Add("$FilePath|$Arguments"); return 0 }
            function Uninstall([string]$UninstallString, [string]$BundleCachePath) {
                $null = Invoke-Uninstall ([pscustomobject]@{
                    Key = 'Registry::Brake'; Code = 'Brake'; Name = 'Contoso Brake'; Hive = $null; Msi = $false
                    QuietUninstallString = ''; UninstallString = $UninstallString; BundleCachePath = $BundleCachePath; Rule = $nameRules[0]
                })
            }
            Uninstall '"C:\Brake\unins000.exe"'
            Uninstall '"C:\Brake\uninstall.exe"'
            Uninstall '"C:\ProgramData\Package Cache\{1}\brake.exe" /modify' 'C:\ProgramData\Package Cache\{1}\brake.exe'
            Uninstall '"C:\Brake\setup.exe" /uninstall'
            $calls
            """);

        Assert.Equal(
            [
                $@"C:\Brake\unins000.exe|{InnoSwitches}",
                @"C:\Brake\uninstall.exe|/S",
                $@"C:\ProgramData\Package Cache\{{1}}\brake.exe|{BundleSwitches}",
                $@"C:\Brake\setup.exe|{BundleSwitches}",
            ],
            calls);
    }

    [Fact]
    public void ARemediationWithOneSetOfSwitchesHasNoOthers()
    {
        var project = Project(InstallerFramework.InnoSetup, InnoSwitches, "3.0");
        var plan = RemovalPlan.Merge([RemovalPlan.For(project), RemovalPlan.For(Project(InstallerFramework.InnoSetup, InnoSwitches, "2.0"))]);

        Assert.Null(Assert.Single(plan.Names).OtherArguments);
        Assert.DoesNotContain("OtherArguments =", RemovalRemediation.DetectionScript(project, plan), StringComparison.Ordinal);
    }

    [Fact]
    public void CopiesWithoutAPublisherAreFoundByTheKeyOfEachMergedInstaller()
    {
        var project = Project(InstallerFramework.Nsis, "/S", "2.0", entryKey: "ContosoBrake2");
        var plan = RemovalPlan.Merge([RemovalPlan.For(project), RemovalPlan.For(Project(InstallerFramework.Nsis, "/S", "1.0", entryKey: "Contoso Brake"))]);
        Assert.Equal(["ContosoBrake2", "Contoso Brake"], plan.EntryKeys);

        using var ps = Shell(RemovalRemediation.DetectionScript(project, plan));
        ps.Runspace.SessionStateProxy.SetVariable("keys", new[] { "ContosoBrake2", "Contoso Brake", "Another Brake" }
            .Select(id => new FakeKey(Machine, id, new() { ["DisplayName"] = "Contoso Brake" })).ToArray());
        Assert.Equal(["ContosoBrake2", "Contoso Brake"], Run(ps, $$"""
            $registry['{{Machine}}'] = $keys
            (Get-InstalledCopy -Hives @()).Code
            """));
    }

    [Fact]
    public void EveryMergedBundlesCachedInstallerCanRunTheUninstall()
    {
        var project = Project(InstallerFramework.WixBurn, BundleSwitches, "2.0", "BrakeSetup.exe");
        var plan = RemovalPlan.Merge([RemovalPlan.For(project), RemovalPlan.For(Project(InstallerFramework.WixBurn, BundleSwitches, "1.0", "Brake-old.exe"))]);
        Assert.Equal(["BrakeSetup.exe", "Brake-old.exe"], plan.BundleFiles);

        using var ps = Shell(RemovalRemediation.RemediationScript(project, plan));
        var call = Assert.Single(Run(ps, """
            $ErrorActionPreference = 'Stop'
            $elevated = $true
            $calls = [System.Collections.Generic.List[string]]::new()
            function Test-MachineExecutable { $true }
            function Test-Path($LiteralPath, $PathType) { return $LiteralPath -like '*\Brake-old.exe' }
            function Start-Uninstaller($FilePath, $Arguments) { $calls.Add("$FilePath|$Arguments"); return 0 }
            $null = Invoke-Uninstall ([pscustomobject]@{
                Key = 'Registry::Brake'; Code = '{abcdef01-2222-3333-4444-123456789abc}'; Name = 'Contoso Brake'; Hive = $null; Msi = $false
                QuietUninstallString = ''; UninstallString = ''; BundleCachePath = ''; Rule = $nameRules[0]
            })
            $calls
            """));
        Assert.EndsWith($@"\Package Cache\{{abcdef01-2222-3333-4444-123456789abc}}\Brake-old.exe|{BundleSwitches}", call, StringComparison.Ordinal);
    }
}
