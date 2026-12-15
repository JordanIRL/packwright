using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Text;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class RemovalRemediationTests
{
    private const string ProfilePath = @"C:\Users\avery";
    private const string UserRoot = @"Registry::HKEY_USERS\S-1-5-21-1000";
    private const string UserUninstall = UserRoot + @"\Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string MachineUninstall = @"Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    private static TestReport CitrixReport() => TestReport.Read(Path.Combine(TestPaths.Fixtures, "Results", "citrix-workspace-lifecycle.json"))!;

    private static PackageProject Exe()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "FabrikamNotes.exe" });
        return project;
    }

    [Fact]
    public void AnExeIsFoundByTheNamesItsUninstallAndDetectionUse()
    {
        var project = Exe();
        var uninstall = Assert.Single(project.Uninstall.Main);

        var plan = RemovalPlan.For(project);

        Assert.True(plan.CanFind);
        Assert.Equal("Fabrikam Notes", plan.AppName);
        Assert.Equal(RemovalScope.InstalledByUsers, plan.Scope);
        Assert.Equal("Remove Fabrikam Notes installed by users", plan.DisplayName);
        Assert.All(plan.Names, rule =>
        {
            Assert.Equal("Fabrikam", rule.Publisher);
            Assert.Equal(uninstall.Get("ArgumentList"), rule.Arguments);
        });
        Assert.Contains(plan.Names, rule => rule.Pattern == "Fabrikam Notes" && rule.Type == "EXE");
        Assert.Contains(plan.Names, rule => rule.Pattern == "^Fabrikam Notes.*$" && rule.Label == "named like Fabrikam Notes*");
        Assert.Empty(plan.ProductCodes);
        Assert.Equal(["FabrikamNotes"], plan.Processes);
    }

    [Fact]
    public void AnMsiIsFoundByItsProductCodeAndEveryVersionByItsUpgradeCode()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);

        var plan = RemovalPlan.For(project);

        Assert.Equal(["{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}"], plan.ProductCodes);
        Assert.Equal(["D4C3B2A1F6E5B8A4C9D0E1F2A3B4C5D6"], plan.UpgradeCodes);
        var name = Assert.Single(plan.Names);
        Assert.Equal("^Contoso Agent.*$", name.Pattern);
        Assert.Equal("Contoso", name.Publisher);
        Assert.Equal("MSI", name.Type);
        Assert.Null(name.Arguments);

        using var ps = Shell(RemovalRemediation.DetectionScript(project, plan));
        Assert.Equal("{1A2B3C4D-5E6F-4A8B-9C0D-1E2F3A4B5C6D}", Run(ps, "ConvertFrom-PackedGuid 'D4C3B2A1F6E5B8A4C9D0E1F2A3B4C5D6'").Single());
        Assert.Empty(Run(ps, "ConvertFrom-PackedGuid 'not a code'"));
    }

    [Fact]
    public void WhatTheLatestTestFoundIsRemovedToo()
    {
        var project = new PackageProject();
        project.App.Vendor = "Citrix Systems";
        project.App.Name = "Workspace";
        project.Intune.RemovalScope = RemovalScope.Everywhere;
        var report = CitrixReport();
        var analysis = LeftoverAnalysis.Analyze(report, project.App.Name, project.App.Vendor);
        var cleanup = Assert.Single(analysis.Group(LeftoverGroupKind.LeftBehind)!.Fix);

        var plan = RemovalPlan.For(project, report);

        Assert.Same(report, plan.Test);
        Assert.Contains(plan.Names, rule => rule.Label == "named Zoom VDI Plugin Management(64bit)");
        Assert.Contains(plan.Names, rule => rule.Label == "named Microsoft Teams VDI Citrix plugin");
        Assert.DoesNotContain(plan.Names, rule => rule.Label.Contains("Runtime", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(Ps.SplitList(cleanup.Get("Folders")), plan.Cleanup.Folders);
        Assert.Equal(Ps.SplitList(cleanup.Get("EmptyFolders")), plan.Cleanup.EmptyFolders);
        Assert.NotEmpty(plan.Cleanup.EmptyFolders);
        Assert.Contains(plan.Summary(), line => line.StartsWith("Then deletes what the uninstall leaves behind:", StringComparison.Ordinal));

        var script = RemovalRemediation.RemediationScript(project, plan);
        Assert.Contains("$envProgramData = [System.Environment]::GetFolderPath('CommonApplicationData')", script);
        Assert.Contains("function Remove-EmptyLeftover", script);
    }

    [Fact]
    public void TheLatestFinishedLifecycleTestIsUsed()
    {
        var sandbox = TestPaths.NewTempDirectory();
        void Write(string folder, string scenario, string finished, bool uninstalled)
        {
            var dir = Directory.CreateDirectory(Path.Combine(sandbox, "Results", folder)).FullName;
            var checks = uninstalled ? """[{ "id": "uninstall-apps", "title": "Removed", "status": "passed" }]""" : "[]";
            File.WriteAllText(Path.Combine(dir, "results.json"),
                $$"""{ "scenario": "{{scenario}}", "appName": "{{folder}}", "finished": "{{finished}}", "runs": [], "checks": {{checks}}, "leftovers": [] }""");
        }

        Write("older", "Lifecycle", "2026-12-01T10:00:00Z", uninstalled: true);
        Write("newest", "Lifecycle", "2026-12-03T10:00:00Z", uninstalled: true);
        Write("interactive", "Interactive", "2026-12-04T10:00:00Z", uninstalled: false);

        Assert.Equal("newest", RemovalPlan.LatestTest(sandbox)?.AppName);
        Assert.Null(RemovalPlan.LatestTest(Path.Combine(sandbox, "missing")));
    }

    [Fact]
    public void CleanupItemsThatNeedTheToolkitAreLeftOut()
    {
        var project = Exe();
        project.Uninstall.Post.Add(new Step("remove-leftovers", new Dictionary<string, string>
        {
            ["Folders"] = "$envProgramFiles\\Fabrikam\n$($adtSession.DirFiles)\\Temp\n$envUnknownFolder\\Fabrikam",
            ["UserKeys"] = "HKCU\\Software\\Fabrikam\nHKCU:\\Software\\Fabrikam Notes",
            ["ProfilePaths"] = "\\AppData\\Roaming\\Fabrikam",
            ["Tasks"] = "Fabrikam\\Update",
        }));

        var plan = RemovalPlan.For(project);

        Assert.Equal(["$envProgramFiles\\Fabrikam"], plan.Cleanup.Folders);
        Assert.Equal(["$($adtSession.DirFiles)\\Temp", "$envUnknownFolder\\Fabrikam"], plan.LeftOut);
        Assert.Equal(["Software\\Fabrikam", "Software\\Fabrikam Notes"], plan.Cleanup.UserKeys);
        Assert.Equal(["AppData\\Roaming\\Fabrikam"], plan.Cleanup.ProfilePaths);
        Assert.Equal(["\\Fabrikam\\Update"], plan.Cleanup.Tasks);
    }

    [Fact]
    public void WithNothingToLookForThereIsNoRemediation()
    {
        var project = new PackageProject();
        project.App.Name = "Tool";

        var plan = RemovalPlan.For(project);

        Assert.False(plan.CanFind);
    }

    [Fact]
    public void ShortOrEmptyNamesAreNotUsed()
    {
        var project = new PackageProject();
        project.Uninstall.Main.Add(new Step("uninstall-app", new Dictionary<string, string> { ["Name"] = "Go\nAB" }));

        Assert.False(RemovalPlan.For(project).CanFind);
    }

    [Theory]
    [InlineData(RemovalScope.InstalledByUsers)]
    [InlineData(RemovalScope.Everywhere)]
    public void EveryScriptIsValidPowerShellInAscii(RemovalScope scope)
    {
        foreach (var project in new[] { Exe(), ProjectFactory.CreateFromInstaller(TestPaths.Msi) })
        {
            project.App.Name += " Pro\u00ae";
            project.App.Vendor = "Z\u00fcrich Soft";
            project.Intune.RemovalScope = scope;
            var plan = RemovalPlan.For(project, CitrixReport());
            foreach (var script in new[] { RemovalRemediation.DetectionScript(project, plan), RemovalRemediation.RemediationScript(project, plan), RemovalRemediation.PublishScript(project, plan) })
            {
                Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
                Assert.All(script, c => Assert.True(c < 128, $"Not ASCII: {c}"));
                Assert.DoesNotContain("\n", script.Replace("\r\n", string.Empty));
            }
        }
    }

    [Fact]
    public void NamesOutsideAsciiStillReadTheSame()
    {
        var name = "Z\u00fcrich Notes\u2122 \U0001F4DD";
        var literal = RemovalRemediation.Lit(name);
        Assert.All(literal, c => Assert.True(c < 128));

        using var ps = Shell(string.Empty);
        Assert.Equal(name, Run(ps, literal).Single());
        Assert.Equal("Zurich Notes? ??", RemovalRemediation.Ascii(name));
    }

    [Fact]
    public void FilesHaveNoByteOrderMark()
    {
        var folder = TestPaths.NewTempDirectory();
        var project = Exe();

        RemovalRemediation.WriteTo(folder, project, RemovalPlan.For(project));

        Assert.Equal(
            [RemovalRemediation.DetectionFile, RemovalRemediation.PublishFile, RemovalRemediation.ReadmeFile, RemovalRemediation.RemediationFile],
            Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var file in Directory.GetFiles(folder))
        {
            Assert.NotEqual(0xEF, File.ReadAllBytes(file)[0]);
        }
    }

    [Fact]
    public void CopiesPeopleInstalledAreFoundInTheirProfileOnly()
    {
        var project = Exe();
        var plan = RemovalPlan.For(project);
        using var ps = Shell(RemovalRemediation.DetectionScript(project, plan));
        Registry(ps,
            Key(MachineUninstall, "Fabrikam Notes", "Fabrikam Notes 5.2.0", "Fabrikam Inc."),
            Key(UserUninstall, "FabrikamNotesUser", "Fabrikam Notes", "Fabrikam Inc.", uninstall: ProfilePath + @"\AppData\Local\Programs\Fabrikam Notes\Uninstall Fabrikam Notes.exe"),
            Key(UserUninstall, "OtherNotes", "Fabrikam Notes Viewer", "Someone Else"),
            Key(UserUninstall, "NoPublisher", "Fabrikam Notes Beta", string.Empty),
            Key(UserUninstall, "Unrelated", "Contoso Notes", "Contoso"));

        var found = Run(ps, "Get-InstalledCopy -Hives @($hive) | ForEach-Object { $_.Code }");

        Assert.Equal(["FabrikamNotesUser", "NoPublisher"], found);
        Assert.Equal(["/S"], Run(ps, "@(Get-InstalledCopy -Hives @($hive))[0].Rule.Arguments"));
    }

    [Fact]
    public void EveryCopyIncludesTheOnesInstalledForThePc()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Intune.RemovalScope = RemovalScope.Everywhere;
        var plan = RemovalPlan.For(project);
        using var ps = Shell(RemovalRemediation.DetectionScript(project, plan));
        Registry(ps,
            Key(MachineUninstall, "{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", "Something Renamed", "Nobody", msi: true),
            Key(MachineUninstall, "{11111111-2222-3333-4444-555555555555}", "Contoso Agent 2.3.0 (x64)", "Contoso Ltd.", msi: true),
            Key(MachineUninstall, "ContosoAgentExe", "Contoso Agent Portable", "Contoso Ltd."),
            Key(UserUninstall, "{22222222-2222-3333-4444-555555555555}", "Contoso Agent 2.5.0 (x64)", "Contoso Ltd.", msi: true));

        var found = Run(ps, "Get-InstalledCopy -Hives @($hive) | ForEach-Object { '{0} {1}' -f $_.Code, [bool]$_.Hive }");

        // An MSI rule leaves out the EXE entry with a similar name.
        Assert.Equal(
            ["{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B} False", "{11111111-2222-3333-4444-555555555555} False", "{22222222-2222-3333-4444-555555555555} True"],
            found);
    }

    [Fact]
    public void UninstallCommandsAreSplitLikeWindowsDoes()
    {
        var project = Exe();
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        string Split(string command) => Run(ps, $"Split-Command {RemovalRemediation.Lit(command)} | ForEach-Object {{ $_.FilePath + '|' + $_.Arguments }}").Single();

        Assert.Equal(@"C:\Program Files\Fabrikam\uninst.exe|/x /y", Split("\"C:\\Program Files\\Fabrikam\\uninst.exe\" /x /y"));
        Assert.Equal(@"C:\Program Files\Fabrikam\uninst.exe|/x", Split(@"C:\Program Files\Fabrikam\uninst.exe /x"));
        Assert.Equal(@"C:\Program Files\Fabrikam\uninst.exe|", Split(@"C:\Program Files\Fabrikam\uninst.exe"));
        Assert.Equal(@"C:\Users\avery\AppData\Local\slack\Update.exe|--uninstall", Split("\"C:\\Users\\avery\\AppData\\Local\\slack\\Update.exe\" --uninstall"));
        Assert.Equal("MsiExec.exe|/X{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", Split("MsiExec.exe /X{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}"));
    }

    [Fact]
    public void TheUninstallRunsWithTheSwitchesThePackageUses()
    {
        var project = Exe();
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));
        Run(ps, """
            function Start-Uninstaller([System.String]$FilePath, [System.String]$Arguments) { "$FilePath|$Arguments" }
            function Test-Path { $true }
            """);

        string? Uninstall(string msi, string code, string quiet, string command, string rule) => Run(ps,
            $"Invoke-Uninstall -Copy ([pscustomobject]@{{ Msi = {msi}; Code = '{code}'; QuietUninstallString = {RemovalRemediation.Lit(quiet)}; UninstallString = {RemovalRemediation.Lit(command)}; Rule = {rule}; Hive = $null }})").SingleOrDefault();

        // The package's switches replace the uninstaller's own, as the toolkit's uninstall does.
        Assert.Equal(@"C:\Program Files\Fabrikam Notes\uninst.exe|/S",
            Uninstall("$false", "FabrikamNotes", "", "\"C:\\Program Files\\Fabrikam Notes\\uninst.exe\" /currentuser", "@{ Arguments = '/S'; AdditionalArguments = '' }"));

        // Without switches of its own, the quiet command runs as it is, with any extra arguments after it.
        Assert.Equal(@"C:\Tools\un.exe|/quiet /norestart",
            Uninstall("$false", "Tools", "\"C:\\Tools\\un.exe\" /quiet", "\"C:\\Tools\\un.exe\"", "@{ Arguments = $null; AdditionalArguments = '/norestart' }"));

        // Windows Installer entries, and EXE entries that hand over to it, uninstall by product code.
        Assert.EndsWith(@"\System32\msiexec.exe|/x {6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B} /qn /norestart REBOOT=ReallySuppress",
            Uninstall("$true", "{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", "", "MsiExec.exe /X{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", "$null"));
        Assert.EndsWith(@"\System32\msiexec.exe|/x {6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B} /qn /norestart REBOOT=ReallySuppress",
            Uninstall("$false", "Bundle", "", "MsiExec.exe /I{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", "$null"));

        Assert.Null(Uninstall("$false", "Nothing", "", "", "$null"));
    }

    [Theory]
    [InlineData(@"C:\Users\avery\AppData\Local\Programs\Fabrikam Notes", true)]
    [InlineData(@"C:\Users\avery\AppData\Local\slack", true)]
    [InlineData(@"C:\Users\avery\AppData\Roaming\Zoom\bin", true)]
    [InlineData(@"C:\Users\avery\AppData\Local\Programs", false)]
    [InlineData(@"C:\Users\avery\AppData\Local\Microsoft", false)]
    [InlineData(@"C:\Users\avery\AppData\Local", false)]
    [InlineData(@"C:\Users\avery\Documents\Tools", false)]
    [InlineData(@"C:\Users\avery", false)]
    [InlineData(@"C:\Users\avery\AppData\Local\..\..\..\Windows", false)]
    [InlineData(@"C:\Users\blake\AppData\Local\Programs\Fabrikam Notes", false)]
    [InlineData(@"C:\Program Files\Fabrikam", false)]
    public void OnlyTheAppsOwnFolderInAProfileIsDeleted(string folder, bool own)
    {
        var project = Exe();
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        Assert.Equal(own.ToString(), Run(ps, $"Test-UserFolder -Folder {RemovalRemediation.Lit(folder)} -ProfilePath '{ProfilePath}'").Single());
    }

    [Fact]
    public void PathsInAUsersEntryMeanThatUsersFolders()
    {
        var project = Exe();
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        Assert.Equal(@"C:\Users\avery\AppData\Local\Programs\Fabrikam Notes\uninst.exe",
            Run(ps, @"Expand-CopyPath -Path '%LOCALAPPDATA%\Programs\Fabrikam Notes\uninst.exe' -Hive $hive").Single());
        Assert.Equal(@"C:\Users\avery\AppData\Roaming\Fabrikam", Run(ps, @"Expand-CopyPath -Path '%APPDATA%\Fabrikam' -Hive $hive").Single());
        Assert.Empty(Run(ps, @"Expand-CopyPath -Path '%TEMP%\Fabrikam' -Hive $hive"));
        Assert.Equal(@"C:\Users\avery\AppData\Local\Programs\Fabrikam Notes", Run(ps,
            @"Get-AppFolder ([pscustomobject]@{ InstallLocation = ''; QuietUninstallString = ''; UninstallString = '""%LOCALAPPDATA%\Programs\Fabrikam Notes\Uninstall Fabrikam Notes.exe"" /currentuser'; Hive = $hive })").Single());
    }

    [Fact]
    public void ThePublishScriptAddsAnUnassignedSystemPackage()
    {
        var project = Exe();
        project.Intune.Developer = "Packaging team";

        var script = RemovalRemediation.PublishScript(project, RemovalPlan.For(project));

        Assert.Contains("'DeviceManagementScripts.ReadWrite.All'", script);
        Assert.Contains("displayName = 'Remove Fabrikam Notes installed by users'", script);
        Assert.Contains("publisher = 'Packaging team'", script);
        Assert.Contains("runAsAccount = 'system'", script);
        Assert.Contains("runAs32Bit = $false", script);
        Assert.Contains("detectionScriptContent = Get-ScriptContent 'Detect.ps1'", script);
        Assert.Contains("remediationScriptContent = Get-ScriptContent 'Remediate.ps1'", script);
        Assert.DoesNotContain("/assign", script);
    }

    [Fact]
    public void TheReadmeWarnsWhenThePackageItselfInstallsForTheUser()
    {
        var project = Exe();
        project.Intune.InstallExperience = "user";

        var readme = RemovalRemediation.Readme(project, RemovalPlan.For(project));

        Assert.Contains("Don't assign the", readme);
        Assert.Contains("No full lifecycle test has run yet.", readme);
    }

    [Fact]
    public void TheSettingIsLeftOutOfTheProjectFileWhileOff()
    {
        var project = Exe();
        var before = ProjectFingerprint.Compute(project);

        Assert.DoesNotContain("removal", ProjectSerializer.Serialize(project), StringComparison.OrdinalIgnoreCase);

        project.Intune.BuildRemovalRemediation = true;
        project.Intune.RemovalScope = RemovalScope.Everywhere;
        var json = ProjectSerializer.Serialize(project);
        Assert.Contains("\"buildRemovalRemediation\": true", json);
        Assert.Contains("\"removalScope\": \"everywhere\"", json);
        Assert.NotEqual(before, ProjectFingerprint.Compute(project));

        var loaded = ProjectSerializer.Deserialize(json);
        Assert.True(loaded.Intune.BuildRemovalRemediation);
        Assert.Equal(RemovalScope.Everywhere, loaded.Intune.RemovalScope);
    }

    [Fact]
    public async Task BuildsWriteTheRemediationOnlyWhileItIsOn()
    {
        var output = TestPaths.NewTempDirectory();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var options = new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = output };
        var folder = Path.Combine(output, RemovalRemediation.FolderName);

        var off = await PackageBuilder.BuildAsync(project, options);
        Assert.Empty(off.RemediationPath);
        Assert.False(Directory.Exists(folder));

        project.Intune.BuildRemovalRemediation = true;
        var on = await PackageBuilder.BuildAsync(project, options);
        Assert.Equal(folder, on.RemediationPath);
        Assert.True(File.Exists(Path.Combine(folder, RemovalRemediation.DetectionFile)));
        Assert.True(File.Exists(Path.Combine(folder, RemovalRemediation.RemediationFile)));
        Assert.Contains("Wrote the removal remediation", on.Log);

        project.Intune.BuildRemovalRemediation = false;
        await PackageBuilder.BuildAsync(project, options);
        Assert.False(Directory.Exists(folder));
        Assert.Empty(Directory.GetDirectories(output, ".packwright-*"));
    }

    [Fact]
    public async Task ABuildSaysWhyItHasNoRemediation()
    {
        var output = TestPaths.NewTempDirectory();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Intune.BuildRemovalRemediation = true;
        project.Detection.Rules.Clear();
        project.Uninstall.Main.Clear();
        project.Files[0].Analysis!.UpgradeCode = string.Empty;
        project.Files[0].Analysis!.ProductCode = string.Empty;
        project.Files[0].Analysis!.ProductName = string.Empty;

        var result = await PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = output });

        Assert.Contains(RemovalPlan.CantFindMessage, result.Warnings);
        Assert.False(Directory.Exists(Path.Combine(output, RemovalRemediation.FolderName)));
    }

    // ------------------------------------------------------------------ running the scripts' own functions

    /// <summary>A PowerShell session with the script's functions and settings, a signed-in user and a stand-in registry.</summary>
    private static PowerShell Shell(string script)
    {
        var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        var ast = Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
        var definitions = new StringBuilder();
        var settings = true;
        foreach (var statement in ast.EndBlock.Statements)
        {
            // Settings and functions only: nothing that runs the removal or exits.
            if (statement is AssignmentStatementAst { Left.Extent.Text: "$ErrorActionPreference" })
            {
                settings = false;
            }
            else if (statement is FunctionDefinitionAst || (settings && statement is AssignmentStatementAst))
            {
                definitions.AppendLine(statement.Extent.Text);
            }
        }

        definitions.AppendLine("""
            function Join-Path([System.String]$Path, [System.String]$ChildPath) { $Path.TrimEnd('\') + '\' + $ChildPath.TrimStart('\') }
            function Get-ChildItem([System.String]$LiteralPath) { if ($registry.Contains($LiteralPath)) { $registry[$LiteralPath] } }
            function Get-Item([System.String]$LiteralPath) { $null }
            function Write-Log([System.String]$Message) { }
            function Split-Path([System.String]$Path, [System.Management.Automation.SwitchParameter]$Parent) { $Path.Substring(0, $Path.LastIndexOf('\')) }
            """);
        definitions.AppendLine($"$hive = [pscustomobject]@{{ Sid = 'S-1-5-21-1000'; ProfilePath = '{ProfilePath}'; Root = '{UserRoot}'; Loaded = $false }}");
        definitions.AppendLine("$registry = @{}");
        Run(ps, definitions.ToString());
        return ps;
    }

    private static List<string> Run(PowerShell ps, string script)
    {
        ps.Commands.Clear();
        ps.Streams.Error.Clear();
        ps.AddScript(script, useLocalScope: false);
        var output = ps.Invoke().Where(o => o is not null).Select(o => o.ToString()).ToList();
        Assert.Empty(ps.Streams.Error.Select(e => e.ToString()));
        return output;
    }

    private static void Registry(PowerShell ps, params FakeKey[] keys)
    {
        var value = ps.Runspace.SessionStateProxy.GetVariable("registry");
        var registry = (System.Collections.Hashtable)(value is PSObject wrapped ? wrapped.BaseObject : value);
        foreach (var group in keys.GroupBy(k => k.Parent))
        {
            registry[group.Key] = group.ToArray();
        }
    }

    private static FakeKey Key(string parent, string id, string name, string publisher, bool msi = false, string uninstall = "") => new(parent, id, new Dictionary<string, object?>
    {
        ["DisplayName"] = name,
        ["Publisher"] = publisher,
        ["DisplayVersion"] = "1.0",
        ["WindowsInstaller"] = msi ? 1 : 0,
        ["UninstallString"] = uninstall,
    });

    /// <summary>Stands in for a registry key under Uninstall, with the members the scripts use.</summary>
    public sealed class FakeKey(string parent, string id, Dictionary<string, object?> values)
    {
        public string Parent { get; } = parent;

        public string PSChildName { get; } = id;

        public string PSPath => Parent + "\\" + PSChildName;

        public object? GetValue(string name) => values.TryGetValue(name, out var value) ? value : null;
    }
}
