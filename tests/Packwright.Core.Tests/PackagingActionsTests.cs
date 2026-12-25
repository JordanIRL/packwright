using System.Management.Automation;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class PackagingActionsTests
{
    private const string Header = "Windows Registry Editor Version 5.00\n\n[HKEY_CURRENT_USER\\Software\\Contoso]\n";
    private static string Emit(Step step) => string.Join("\n", StepEmitter.Emit(step));

    [Fact]
    public void RegistryExportPreservesTypesEscapingAndScope()
    {
        var data = Header + """
            @="C:\\Folder\\File \"quoted\""
            "Flag"=dword:ffffffff
            "Data"=hex:ff,01,\
              0a
            "Wide"=hex(b):01,00,00,00,01,00,00,00
            "List"=hex(7):41,00,3b,00,42,00,00,00,43,00,00,00,00,00
            "Expand"=hex(2):25,00,41,00,25,00,00,00
            [HKEY_LOCAL_MACHINE\Software\Contoso]
            "Empty"=""
            """;
        var entries = RegistryImport.Parse(data);
        Assert.Equal(7, entries.Count);
        Assert.Equal("(Default)", entries[0].Name);
        Assert.Equal("C:\\Folder\\File \"quoted\"", entries[0].Value);
        Assert.Equal("-1", entries[1].Value);
        Assert.Contains("0xFF, 0x01, 0x0A", Emit(entries[2].ToStep(false)));
        Assert.Equal("4294967297", entries[3].Value);
        Assert.Contains("([string[]]@('A;B', 'C'))", Emit(entries[4].ToStep(true)));
        Assert.Equal("%A%", entries[5].Value);
        Assert.Contains("-Value ''", Emit(entries[6].ToStep(true)));
        Assert.Equal("set-reg", entries[6].ToStep(true).Type);
        foreach (var e in entries)
        {
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(Emit(e.ToStep(true))));
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(Emit(e.ToStep(true, true))));
        }
    }

    [Theory]
    [InlineData("[-HKEY_LOCAL_MACHINE\\Software\\Company]")]
    [InlineData("\"Bad\"=-")]
    [InlineData("\"Bad\"=dword:fffffffffff")]
    [InlineData("\"Bad\"=hex:aa,gg")]
    [InlineData("\"Bad\"=hex(7):aa,ff")]
    [InlineData("\"Bad\"=hex:01,\\")]
    [InlineData("\"Bad\"=\"unclosed")]
    public void InvalidOrDestructiveExportsFailBeforeInsertingSteps(string invalid)
    {
        Assert.Throws<FormatException>(() => RegistryImport.Parse(Header + "\"Good\"=\"ok\"\n" + invalid));
    }

    [Fact]
    public void RegistryTextNeverExpandsPowerShellEvenAfterSaving()
    {
        var project = ProjectFactory.CreateEmpty();
        var entry = Assert.Single(RegistryImport.Parse(Header + "\"$(throw 1)\"=\"$(throw 2)\""));
        project.Install.Post.Add(entry.ToStep(false));
        project.Uninstall.Post.Add(entry.ToStep(false, true));
        var reopened = ProjectSerializer.Deserialize(ProjectSerializer.Serialize(project));
        var script = Emit(reopened.Install.Post.Single()) + "\n" + Emit(reopened.Uninstall.Post.Single());
        Assert.Contains("'$(throw 2)'", script);
        using var ps = PowerShell.Create();
        var output = ps.AddScript("function Set-ADTRegistryKey {param($Name,$Value) $Value}\nfunction Remove-ADTRegistryKey {param($Name) $Name}\n" + script).Invoke();
        Assert.False(ps.HadErrors);
        Assert.Equal(["$(throw 2)", "$(throw 1)"], output.Select(o => o.ToString()));
    }

    [Fact]
    public void ReadsAdvertisedAndDirectShortcutsWithoutRunningAnInstaller()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".msi");
        try
        {
            using var ps = PowerShell.Create();
            ps.AddScript("""
                param($path)
                $ErrorActionPreference = 'Stop'
                $installer = New-Object -ComObject WindowsInstaller.Installer
                $db = $installer.OpenDatabase($path, 3)
                try {
                function Query($sql) {
                    $view = $db.OpenView($sql)
                    try { $view.Execute() }
                    finally { $view.Close(); [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view) }
                }
                Query 'CREATE TABLE `File` (`File` CHAR(72) NOT NULL, `Component_` CHAR(72), `FileName` CHAR(255), `FileSize` LONG PRIMARY KEY `File`)'
                Query 'CREATE TABLE `Component` (`Component` CHAR(72) NOT NULL, `ComponentId` CHAR(38), `Directory_` CHAR(72), `Attributes` SHORT, `Condition` CHAR(255), `KeyPath` CHAR(72) PRIMARY KEY `Component`)'
                Query 'CREATE TABLE `Shortcut` (`Shortcut` CHAR(72) NOT NULL, `Directory_` CHAR(72), `Name` CHAR(72), `Component_` CHAR(72), `Target` CHAR(255) PRIMARY KEY `Shortcut`)'
                Query "INSERT INTO ``File`` (``File``,``Component_``,``FileName``,``FileSize``) VALUES ('file1','c1','FILE1~1.EXE|One.exe',42)"
                Query "INSERT INTO ``File`` (``File``,``Component_``,``FileName``,``FileSize``) VALUES ('file2','c2','Two.exe',43)"
                Query "INSERT INTO ``Component`` (``Component``,``ComponentId``,``Directory_``,``Attributes``,``Condition``,``KeyPath``) VALUES ('c1','id','dir',0,'condition','file1')"
                Query "INSERT INTO ``Shortcut`` (``Shortcut``,``Directory_``,``Name``,``Component_``,``Target``) VALUES ('a','dir','one','c1','MainFeature')"
                Query "INSERT INTO ``Shortcut`` (``Shortcut``,``Directory_``,``Name``,``Component_``,``Target``) VALUES ('b','dir','two','c2','[#file2]')"
                $db.Commit()
                } finally {
                    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($db)
                    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
                }
                """).AddArgument(path).Invoke();
            Assert.False(ps.HadErrors, string.Join("\n", ps.Streams.Error));
            Assert.Equal(["One.exe", "Two.exe"], MsiReader.Open(path).ShortcutPrograms.OrderBy(x => x));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SuggestionsDeduplicateSourcesProtectSystemProcessesAndRespectExclusions()
    {
        var project = ProjectFactory.CreateEmpty();
        project.Files.Add(new PackageFile { Analysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Msi, ShortcutPrograms = ["tool.exe", "Explorer.exe", "java.exe", "Exclude.exe", "worker.exe"],
            InstalledApp = new InstalledAppRecord { MainFile = @"C:\Contoso\Tool.exe" },
        }});
        project.Experience.RemovalExclusions = "exclude.EXE";
        var suggestions = ProcessSuggestions.For(project);
        Assert.Equal(["Tool", "worker"], suggestions.Select(p => p.Name));
        Assert.Empty(project.Experience.ProcessesToClose);
        project.Experience.ProcessesToClose.Add(new() { Name = "TOOL" });
        Assert.Equal("worker", Assert.Single(ProcessSuggestions.For(project)).Name);
    }

    [Fact]
    public void ExclusionsOverrideKnownDefaultsManualNamesAndFolderMatches()
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Citrix Workspace";
        project.App.Vendor = "Citrix Systems";
        project.Uninstall.Main.Add(new Step("uninstall-app", new Dictionary<string, string> { ["Name"] = "Citrix Workspace" }));
        project.Experience.ProcessesToClose.Add(new() { Name = "other" });
        project.Experience.RemovalExclusions = "Receiver.exe, OTHER";
        var plan = RemovalPlan.For(project);
        Assert.Contains("CDViewer", plan.Processes);
        Assert.DoesNotContain("Receiver", plan.Processes);
        Assert.DoesNotContain("other", plan.Processes);
        var script = RemovalRemediation.RemediationScript(project, plan);
        Assert.Contains("'Receiver', 'OTHER'", script);
        var settings = script.Split('\n').Where(line => line.StartsWith("$protectedProcesses = ", StringComparison.Ordinal)
            || line.StartsWith("$processNames = ", StringComparison.Ordinal));
        var function = script[script.IndexOf("function Stop-AppProcess(", StringComparison.Ordinal)..script.IndexOf("function Start-Uninstaller(", StringComparison.Ordinal)];
        using var ps = PowerShell.Create();
        var stopped = ps.AddScript($$"""
            {{string.Join("\n", settings)}}
            {{function}}
            function Get-Process {
                [pscustomobject]@{Id=-1; ProcessName='Receiver'; Path='C:\Citrix\Receiver.exe'}
                [pscustomobject]@{Id=-2; ProcessName='other'; Path='C:\Citrix\other.exe'}
                [pscustomobject]@{Id=-3; ProcessName='msiexec'; Path='C:\Citrix\msiexec.exe'}
                [pscustomobject]@{Id=-4; ProcessName='CDViewer'; Path='C:\Citrix\CDViewer.exe'}
            }
            function Stop-Process { param($Id) $Id }
            Stop-AppProcess -Folder 'C:\Citrix'
            """).Invoke();
        Assert.False(ps.HadErrors);
        Assert.Equal(-4, Assert.Single(stopped).BaseObject);
    }

    private static Step Rule()
    {
        var rule = StepCatalog.Create("firewall-set");
        rule.Set("RuleName", "Contoso Agent");
        rule.Set("Program", @"C:\Contoso\Agent.exe");
        rule.Set("Port", "443");
        return rule;
    }

    [Fact]
    public void FirewallStepsCreateUpdateAndRemoveOnlyOwnedRulesUsingMockCommands()
    {
        var rule = Rule();
        var create = Emit(rule);
        rule.Set("Direction", "Outbound");
        var update = Emit(rule);
        var remove = StepCatalog.Create("firewall-remove");
        remove.Set("RuleName", rule.Get("RuleName"));
        var delete = Emit(remove);
        using var ps = PowerShell.Create();
        var result = ps.AddScript($$"""
            $ErrorActionPreference = 'Stop'
            function Get-NetFirewallRule { $script:stored }
            function New-NetFirewallRule { param($Name,$Group,$LocalPort,$RemotePort)
                $script:stored = [pscustomobject]@{Name=$Name;Group=$Group}
                $script:created = "$LocalPort-$RemotePort"
            }
            function Set-NetFirewallRule { param($LocalPort,$RemotePort) "updated $LocalPort-$RemotePort" }
            function Remove-NetFirewallRule { $script:stored = $null; 'removed' }
            {{create}}
            $script:created
            {{update}}
            {{delete}}
            {{delete}}
            $script:stored = [pscustomobject]@{Name='Packwright.Contoso Agent';Group='Someone else'}
            try {
                {{delete}}
            } catch { 'refused' }
            """).Invoke();
        Assert.False(ps.HadErrors);
        Assert.Equal(["443-Any", "updated Any-443", "removed", "refused"], result.Select(o => o.ToString()));
    }

    [Fact]
    public void RegistryFileReadsUtf16()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, Header + "\"Name\"=\"Café\"", System.Text.Encoding.Unicode);
            Assert.Equal("Café", Assert.Single(RegistryImport.Read(path)).Value);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FirewallRequiresSystem()
    {
        var project = ProjectFactory.CreateEmpty();
        var step = Rule();
        project.Install.Post.Add(step);
        project.Intune.InstallExperience = "user";
        Assert.Contains(ProjectValidator.Validate(project, false), i => i.Step == step && i.Message.Contains("System installation"));
    }

    [Theory]
    [InlineData("Port", "0")]
    [InlineData("Port", "65536")]
    [InlineData("RuleName", "*")]
    [InlineData("Program", "Any")]
    [InlineData("Profile", "All")]
    public void InvalidFirewallRulesBlockBuild(string field, string value)
    {
        var rule = Rule();
        rule.Set(field, value);
        var project = ProjectFactory.CreateEmpty();
        project.Install.Post.Add(rule);
        Assert.Contains(ProjectValidator.Validate(project, false), i => i.Step == rule && i.Severity == IssueSeverity.Error);
    }
}
