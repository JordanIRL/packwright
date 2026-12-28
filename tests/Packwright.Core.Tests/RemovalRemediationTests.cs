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
    private const string UserUninstall32 = UserRoot + @"\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string MachineUninstall = @"Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string MachineUninstall32 = @"Registry::HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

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
        Assert.Equal("Notes", plan.AppName);
        Assert.Equal(RemovalScope.Everywhere, plan.Scope);
        Assert.Equal("Remove Notes", plan.DisplayName);
        var rule = Assert.Single(plan.Names);
        Assert.Equal(string.Empty, rule.Type);
        Assert.Equal(uninstall.Get("ArgumentList"), rule.Arguments);
        Assert.Matches(rule.Publisher, "Fabrikam Inc.");
        Assert.DoesNotMatch(rule.Publisher, "Fabrikam Partner Corp.");
        Assert.Matches(rule.Pattern, "Fabrikam Notes");
        Assert.Matches(rule.Pattern, "Fabrikam Notes 2.0 (x64)");
        Assert.DoesNotMatch(rule.Pattern, "Fabrikam Notes Helper");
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
        Assert.Matches(name.Pattern, "Contoso Agent 1.0 (x86)");
        Assert.Matches(name.Pattern, "Contoso Agent 5.3 (x64)");
        Assert.DoesNotMatch(name.Pattern, "Contoso Agent Viewer");
        Assert.Matches(name.Publisher, "Contoso Ltd.");
        Assert.DoesNotMatch(name.Publisher, "Other Contoso");
        Assert.Equal(string.Empty, name.Type);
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
        var report = LeftoverTests.CitrixReport();
        var analysis = LeftoverAnalysis.Analyze(report, project.App.Name, project.App.Vendor);
        var cleanup = Assert.Single(analysis.Group(LeftoverGroupKind.LeftBehind)!.Fix, s => s.Type == "remove-leftovers");

        var plan = RemovalPlan.For(project, report);

        Assert.Same(report, plan.Test);
        Assert.Contains(plan.Names, rule => rule.Label == "named Zoom VDI Plugin Management");
        Assert.Contains(plan.Names, rule => System.Text.RegularExpressions.Regex.IsMatch("Citrix Workspace 2507 (x64)", rule.Pattern));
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
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        void Write(string folder, string scenario, string finished, bool uninstalled)
        {
            var dir = Directory.CreateDirectory(Path.Combine(sandbox, "Results", folder)).FullName;
            var checks = uninstalled ? """[{ "id": "uninstall-apps", "title": "Removed", "status": "passed" }]""" : "[]";
            File.WriteAllText(Path.Combine(dir, "results.json"),
                $$"""{ "scenario": "{{scenario}}", "appName": "{{folder}}", "finished": "{{finished}}", "runs": [], "checks": {{checks}}, "leftovers": [] }""");
        }

        Write("Contoso Agent 2.2.0", "Lifecycle", "2026-12-01T10:00:00Z", uninstalled: true);
        Write("Contoso Agent 2.3.0", "Lifecycle", "2026-12-03T10:00:00Z", uninstalled: true);
        Write("Contoso Agent 2.4.1", "Interactive", "2026-12-04T10:00:00Z", uninstalled: false);
        Write("Contoso Agent Viewer 1.0", "Lifecycle", "2026-12-05T10:00:00Z", uninstalled: true);

        Assert.Equal("Contoso Agent 2.3.0", RemovalPlan.LatestTest(sandbox, project)?.AppName);
        Assert.Null(RemovalPlan.LatestTest(Path.Combine(sandbox, "missing"), project));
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
    public void BundleCacheCleanupUsesOnlyTheInstalledBundlesOwnDirectory()
    {
        const string tested = "{1f7e69ba-caec-435a-aa8b-c3b008e0aacf}";
        const string installed = "{AAAABBBB-1111-2222-3333-444455556666}";
        var project = Exe();
        project.Uninstall.Post.Add(new Step("remove-leftovers", new Dictionary<string, string>
        {
            ["Folders"] = $"$envProgramData\\Package Cache\\{tested}\n$envProgramFiles\\Fabrikam",
            ["Files"] = $@"C:\ProgramData\Package Cache\{tested}\bootstrapper.exe",
            ["EmptyFolders"] = $@"%ProgramData%\Package Cache\{tested}",
        }));

        var plan = RemovalPlan.For(project);
        Assert.Equal(["$envProgramFiles\\Fabrikam"], plan.Cleanup.Folders);
        Assert.Empty(plan.Cleanup.Files);
        Assert.Empty(plan.Cleanup.EmptyFolders);
        var script = RemovalRemediation.RemediationScript(project, plan);
        Assert.DoesNotContain(tested, script, StringComparison.OrdinalIgnoreCase);
        using var ps = Shell(script);
        var folders = Run(ps, $$"""
            Get-BundleFolder ([pscustomobject]@{ Code = '{{installed}}'; Msi = $false; Hive = $null })
            Get-BundleFolder ([pscustomobject]@{ Code = '{{installed}}'; Msi = $true; Hive = $null })
            Get-BundleFolder ([pscustomobject]@{ Code = '{{installed}}'; Msi = $false; Hive = $hive })
            Get-BundleFolder ([pscustomobject]@{ Code = '..\Other'; Msi = $false; Hive = $null })
            """);
        Assert.EndsWith($@"\Package Cache\{installed}", Assert.Single(folders));
    }

    [Fact]
    public void AnAppTitleAloneIsNotEnoughToIdentifyAnInstallation()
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
            var plan = RemovalPlan.For(project, LeftoverTests.CitrixReport());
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
        project.Intune.RemovalScope = RemovalScope.InstalledByUsers;
        var plan = RemovalPlan.For(project);
        using var ps = Shell(RemovalRemediation.DetectionScript(project, plan));
        Registry(ps,
            Key(MachineUninstall, "Fabrikam Notes", "Fabrikam Notes 5.2.0", "Fabrikam Inc."),
            Key(UserUninstall, "FabrikamNotesUser", "Fabrikam Notes", "Fabrikam Inc.", uninstall: ProfilePath + @"\AppData\Local\Programs\Fabrikam Notes\Uninstall Fabrikam Notes.exe"),
            Key(UserUninstall, "OtherNotes", "Fabrikam Notes Viewer", "Someone Else"),
            Key(UserUninstall, "NoPublisher", "Fabrikam Notes", string.Empty),
            Key(UserUninstall32, "User32", "Fabrikam Notes 3.0", "Fabrikam Inc."),
            Key(UserUninstall, "Unrelated", "Contoso Notes", "Contoso"));

        var found = Run(ps, "Get-InstalledCopy -Hives @($hive) | ForEach-Object { $_.Code }");

        Assert.Equal(["FabrikamNotesUser", "User32"], found);
        Assert.Equal(["/S"], Run(ps, "@(Get-InstalledCopy -Hives @($hive))[0].Rule.Arguments"));
    }

    [Fact]
    public void EveryCopyIncludesWhatWasRegisteredForTheSystemAccountAndAppsThatWriteNoPublisher()
    {
        const string systemUninstall = @"Registry::HKEY_USERS\S-1-5-18\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        var project = Exe();
        project.Files[0].Analysis!.Entry = new DeclaredEntry { Key = "Fabrikam Notes", DisplayName = "Fabrikam Notes 5.2.0", DisplayVersion = "5.2.0" };
        FakeKey[] installed =
        [
            Key(systemUninstall, "{9b3415f5-afcc-46ea-9954-a8000df10f86}", "Fabrikam Notes 5.2.0", "Fabrikam Inc."),
            Key(MachineUninstall, "Fabrikam Notes", "Fabrikam Notes 5.2.0", string.Empty),
            Key(MachineUninstall, "Other Notes", "Fabrikam Notes 5.2.0", string.Empty),
        ];
        string[] Found(RemovalScope scope)
        {
            project.Intune.RemovalScope = scope;
            using var ps = Shell(RemovalRemediation.DetectionScript(project, RemovalPlan.For(project)));
            Registry(ps, installed);
            return Run(ps, "Get-InstalledCopy -Hives @($hive) | ForEach-Object { '{0} {1}' -f $_.Code, [bool]$_.Hive }").Select(o => o.ToString()!).ToArray();
        }

        Assert.Equal(["Fabrikam Notes False", "{9b3415f5-afcc-46ea-9954-a8000df10f86} False"], Found(RemovalScope.Everywhere));
        Assert.Empty(Found(RemovalScope.InstalledByUsers));
    }

    [Fact]
    public void EveryCopyIncludesTheOnesInstalledForThePc()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var plan = RemovalPlan.For(project);
        using var ps = Shell(RemovalRemediation.DetectionScript(project, plan));
        Registry(ps,
            Key(MachineUninstall, "{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", "Something Renamed", "Nobody", msi: true),
            Key(MachineUninstall, "{11111111-2222-3333-4444-555555555555}", "Contoso Agent 2.3.0 (x64)", "Contoso Ltd.", msi: true),
            Key(MachineUninstall, "ContosoAgentExe", "Contoso Agent 2.3.0 (x64)", "Contoso Ltd."),
            Key(UserUninstall, "{22222222-2222-3333-4444-555555555555}", "Contoso Agent 2.5.0 (x64)", "Contoso Ltd.", msi: true));

        var found = Run(ps, "Get-InstalledCopy -Hives @($hive) | ForEach-Object { '{0} {1}' -f $_.Code, [bool]$_.Hive }");

        // Cross-format name matching removes both MSI and EXE copies from the same publisher.
        Assert.Equal(
            ["{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B} False", "{11111111-2222-3333-4444-555555555555} False", "ContosoAgentExe False", "{22222222-2222-3333-4444-555555555555} True"],
            found);
    }

    [Fact]
    public void GlobalSecureAccessMatchesItsBundleAndShortNameAcrossVersionsWithoutMatchingSiblingProducts()
    {
        const string product = "Global Secure Access Client Installer";
        const string publisher = "Microsoft Corporation";
        const string switches = "/uninstall /quiet /norestart";
        var project = new PackageProject();
        var installer = new InstallerAnalysis
        {
            FileName = "GlobalSecureAccessInstaller.exe", Kind = InstallerKind.Exe, Framework = InstallerFramework.WixBurn,
            ProductName = product, ProductVersion = "2.35.136", Manufacturer = publisher, SilentUninstallArgs = switches,
        };
        ProjectFactory.AddInstaller(project, installer.FileName, installer, populateMetadata: true);
        var report = new TestReport
        {
            Checks = [new() { Id = "uninstall-apps" }],
            Apps = [new() { Name = product + " 2.35.136 (x64)", Version = "2.35.136", Publisher = publisher, Msi = false, Removed = true }],
        };
        var plan = RemovalPlan.For(project, report);
        foreach (var script in new[] { RemovalRemediation.DetectionScript(project, plan), RemovalRemediation.RemediationScript(project, plan) })
        {
            using var ps = Shell(script);
            Registry(ps,
                Key(MachineUninstall, "tested", report.Apps[0].Name, publisher),
                Key(MachineUninstall, "older", product + " 1.0.0 (x64)", publisher),
                Key(MachineUninstall32, "newer", product + " 3.0.0 (x86)", publisher),
                Key(UserUninstall, "prefixed", "Microsoft " + product + " 2.35.136 (ARM64)", "Microsoft"),
                Key(UserUninstall32, "short", "Global Secure Access Client", publisher),
                Key(UserUninstall, "helper", "Global Secure Access Client Helper", publisher),
                Key(MachineUninstall, "installerHelper", product + " Helper", publisher),
                Key(MachineUninstall, "missingPublisher", report.Apps[0].Name, ""),
                Key(MachineUninstall, "otherPublisher", report.Apps[0].Name, "Microsoft Partner Corp."),
                Key(MachineUninstall, "msi", "Global Secure Access Client", publisher, msi: true),
                Key(MachineUninstall, "runtime", "Microsoft Windows Desktop Runtime 10.0.9 (x64)", publisher));

            var matches = Run(ps, "Get-InstalledCopy @($hive) | ForEach-Object { $_.Code + '|' + $_.Rule.Arguments }");
            Assert.Equal([$"tested|{switches}", $"older|{switches}", $"msi|{switches}", $"newer|{switches}", $"prefixed|{switches}", $"short|{switches}"], matches);
            Assert.Empty(Run(ps, "$scanProblems"));
        }
    }

    [Fact]
    public void ARegistrationMissingItsPublisherNeedsASignedInstallerForTheSameProductAndPublisher()
    {
        var project = Exe();
        using var ps = Shell(RemovalRemediation.DetectionScript(project, RemovalPlan.For(project)));
        Registry(ps,
            Key(MachineUninstall, "matching", "Fabrikam Notes", "", uninstall: @"C:\Tools\matching.exe"),
            Key(MachineUninstall, "unsigned", "Fabrikam Notes", "", uninstall: @"C:\Tools\unsigned.exe"),
            Key(MachineUninstall, "differentPublisher", "Fabrikam Notes", "", uninstall: @"C:\Tools\other.exe"),
            Key(MachineUninstall, "differentProduct", "Fabrikam Notes", "", uninstall: @"C:\Tools\viewer.exe"),
            Key(MachineUninstall, "conflictingPublisher", "Fabrikam Notes", "Contoso", uninstall: @"C:\Tools\matching.exe"),
            Key(UserUninstall, "user", "Fabrikam Notes", "", uninstall: @"%LOCALAPPDATA%\Notes\setup.exe"),
            Key(UserUninstall, "wrongProfile", "Fabrikam Notes", "", uninstall: @"C:\Users\blake\AppData\Local\Notes\setup.exe"));
        var matches = Run(ps, """
            function Get-Item([string]$LiteralPath, $ErrorAction) {
                $name = if ($LiteralPath -like '*viewer.exe') { 'Fabrikam Notes Viewer' }
                    elseif ($LiteralPath -like '*setup.exe') { 'Fabrikam Notes Installer' }
                    else { 'Fabrikam Notes' }
                [pscustomobject]@{ VersionInfo = @{ ProductName = $name } }
            }
            function Get-AuthenticodeSignature([string]$LiteralPath, $ErrorAction) {
                $status = if ($LiteralPath -like '*unsigned.exe') { 'NotSigned' } else { 'Valid' }
                $name = if ($LiteralPath -like '*other.exe') { 'Contoso' } else { 'Fabrikam Corp.' }
                $signer = [pscustomobject]@{ Name = $name }
                $signer.PSObject.Methods.Add([System.Management.Automation.PSScriptMethod]::new('GetNameInfo', { $this.Name }))
                [pscustomobject]@{ Status = $status; SignerCertificate = $signer }
            }
            Get-InstalledCopy @($hive) | ForEach-Object { $_.Code }
            """);
        Assert.Equal(["matching", "user"], matches);
        Assert.Empty(Run(ps, "$scanProblems"));
    }

    [Fact]
    public void BothScriptsFindOlderAndNewerVersionsByNameAndUseEachExesOwnUninstaller()
    {
        var project = Exe();
        project.App.Version = "5.2.0";
        var step = Assert.Single(project.Uninstall.Main);
        step.Set("NameMatch", "Exact");
        step.Set("Name", "Fabrikam Notes v5.2.0 (x64)");
        var rule = Assert.Single(project.Detection.Rules);
        rule.DisplayName = "Fabrikam Notes v5.2.0 (x64)";
        rule.MinimumVersion = "5.2.0";
        var test = new TestReport
        {
            Checks = [new() { Id = "uninstall-apps" }],
            Apps = [new() { Name = rule.DisplayName, Version = "5.2.0", Publisher = "Fabrikam", Msi = false, Removed = true }],
        };
        var plan = RemovalPlan.For(project, test);
        var remove = RemovalRemediation.RemediationScript(project, plan);
        foreach (var script in new[] { RemovalRemediation.DetectionScript(project, plan), remove })
        {
            using var ps = Shell(script);
            Registry(ps,
                Key(MachineUninstall, "current", rule.DisplayName, "Fabrikam", uninstall: @"C:\Tools\5\remove.exe", version: "5.2.0"),
                Key(MachineUninstall32, "older", "Fabrikam Notes 2.0 (x86)", "Fabrikam Ltd", uninstall: @"C:\Tools\2\remove.exe", version: "2.0"),
                Key(UserUninstall, "newer", "Fabrikam Notes version 9.0", "Fabrikam", uninstall: @"%LOCALAPPDATA%\Notes\remove.exe", version: "9.0"),
                Key(UserUninstall32, "stable", "Fabrikam Notes", "Fabrikam", uninstall: @"C:\Tools\1\remove.exe"),
                Key(UserUninstall, "sibling", "Fabrikam Notes Viewer 1.0", "Fabrikam"),
                Key(UserUninstall, "unrelated", "Fabrikam Notes 2.0", "Another vendor"));
            Assert.Equal(["current", "older", "newer", "stable"], Run(ps, "Get-InstalledCopy @($hive) | ForEach-Object { $_.Code }"));
            if (script == remove)
            {
                Assert.Equal([@"C:\Tools\5\remove.exe|/S", @"C:\Tools\2\remove.exe|/S", ProfilePath + @"\AppData\Local\Notes\remove.exe|/S",
                    @"C:\Tools\1\remove.exe|/S", "4 removed, 0 failed"], SimulateRemoval(ps, remove));
            }
        }

        Assert.Equal("5.2.0", rule.MinimumVersion);
        Assert.Equal("Fabrikam Notes v5.2.0 (x64)", step.Get("Name"));
    }

    [Fact]
    public void RelatedMsisWithDifferentNamesAreUninstalledByTheirOwnProductCodes()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var plan = RemovalPlan.For(project);
        var script = RemovalRemediation.RemediationScript(project, plan);
        using var ps = Shell(script);
        const string older = "{AAAABBBB-1111-2222-3333-444455556666}";
        const string newer = "{CCCCDDDD-1111-2222-3333-444455556666}";
        var upgrade = Assert.Single(plan.UpgradeCodes);
        Registry(ps,
            new FakeKey(@"Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Installer\UpgradeCodes", upgrade,
                new() { [RemovalPlan.PackGuid(Guid.Parse(older))] = "" }),
            new FakeKey(UserRoot + @"\Software\Microsoft\Installer\UpgradeCodes", upgrade,
                new() { [RemovalPlan.PackGuid(Guid.Parse(newer))] = "" }),
            Key(MachineUninstall, older, "Old branding", "Contoso", msi: true),
            Key(MachineUninstall, newer, "Registered only by a user", "Contoso", msi: true),
            Key(UserUninstall, older, "Registered only on the machine", "Contoso", msi: true),
            Key(MachineUninstall, "{00000000-1111-2222-3333-444455556666}", "Unrelated app", "Contoso", msi: true),
            Key(UserUninstall, newer, "New branding", "Contoso", msi: true));

        var commands = SimulateRemoval(ps, script);
        Assert.Collection(commands,
            cmd => Assert.EndsWith($@"\msiexec.exe|/x {older} /qn /norestart REBOOT=ReallySuppress", cmd),
            cmd => Assert.EndsWith($@"\msiexec.exe|/x {newer} /qn /norestart REBOOT=ReallySuppress", cmd),
            summary => Assert.Equal("2 removed, 0 failed", summary));
    }

    [Fact]
    public void OnlyTheSelectedPackedMsiContributesItsUpgradeCode()
    {
        var project = Exe();
        var main = new PackedMsi { ProductCode = Guid.NewGuid().ToString("B"), UpgradeCode = Guid.NewGuid().ToString("B"), ProductName = "Fabrikam Notes" };
        var other = new PackedMsi { ProductCode = Guid.NewGuid().ToString("B"), UpgradeCode = Guid.NewGuid().ToString("B"), ProductName = "Shared runtime" };
        project.Files[0].Analysis!.Options = new() { Msis = [main, other] };
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.Msi, ProductCode = main.ProductCode });

        var plan = RemovalPlan.For(project);

        Assert.Equal([RemovalPlan.PackGuid(Guid.Parse(main.UpgradeCode))], plan.UpgradeCodes);
        Assert.DoesNotContain(plan.Names, r => r.Label.Contains("Shared runtime"));
    }

    [Fact]
    public void TheTestAloneCanIdentifyOtherVersionsWithoutMatchingSiblingProducts()
    {
        var project = new PackageProject();
        project.App.Name = "Notes";
        var report = new TestReport
        {
            Checks = [new() { Id = "uninstall-apps" }],
            Apps = [new() { Name = "Fabrikam Notes 5.2", Version = "5.2.0", Publisher = "Fabrikam Ltd", Msi = false, Removed = true }],
        };
        var plan = RemovalPlan.For(project, report);
        using var ps = Shell(RemovalRemediation.DetectionScript(project, plan));
        Registry(ps,
            Key(MachineUninstall, "older", "Fabrikam Notes 3.0", "Fabrikam"),
            Key(UserUninstall, "newer", "Fabrikam Notes 8.0", "Fabrikam"),
            Key(UserUninstall, "sibling", "Fabrikam Notes Plugin", "Fabrikam"),
            Key(UserUninstall, "wrongPublisher", "Fabrikam Notes 3.0", "Contoso"));

        Assert.Equal(["older", "newer"], Run(ps, "Get-InstalledCopy @($hive) | ForEach-Object { $_.Code }"));
    }

    [Theory]
    [InlineData("Fabrikam Notes 5.2*")]
    [InlineData("Fabrikam Notes 5.2.*")]
    [InlineData("Fabrikam Notes 5.*")]
    public void WildcardsOnAReleaseDoNotMatchOtherFabrikamProducts(string name)
    {
        var project = new PackageProject();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = name, MinimumVersion = "5.2.0" });
        var rule = Assert.Single(RemovalPlan.For(project).Names);
        Assert.Matches(rule.Pattern, "Fabrikam Notes 1.0");
        Assert.Matches(rule.Pattern, "Fabrikam Notes 6.0 (x64)");
        Assert.DoesNotMatch(rule.Pattern, "Fabrikam Notes Backup");
    }

    [Fact]
    public void VersionedDetectionAloneKeepsTheEditionAndProductNumber()
    {
        var project = new PackageProject();
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.UninstallEntry, DisplayName = "Contoso 365 3.2 Pro", MinimumVersion = "3.2", PublisherFilter = "Contoso*",
        });
        var plan = RemovalPlan.For(project);
        using var ps = Shell(RemovalRemediation.DetectionScript(project, plan));
        Registry(ps,
            Key(MachineUninstall, "older", "Contoso 365 1.0 Pro", "Contoso Ltd"),
            Key(MachineUninstall, "newer", "Contoso 365 4.1 Pro", "Contoso"),
            Key(MachineUninstall, "wrongEdition", "Contoso 365 3.2 Basic", "Contoso"),
            Key(MachineUninstall, "wrongProduct", "Contoso 101 3.2 Pro", "Contoso"));
        Assert.Equal(["older", "newer"], Run(ps, "Get-InstalledCopy @() | ForEach-Object { $_.Code }"));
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
            function Start-Uninstaller([string]$FilePath, [string]$Arguments) { $calls.Add("$FilePath|$Arguments"); 0 }
            function Test-Path { $true }
            function Test-MachineExecutable { $true }
            """);

        string? Uninstall(string msi, string code, string quiet, string command, string rule) => Run(ps,
            $$"""
            $calls = [System.Collections.Generic.List[string]]::new()
            $null = Invoke-Uninstall -Copy ([pscustomobject]@{
                Msi = {{msi}}; Code = '{{code}}'; QuietUninstallString = {{RemovalRemediation.Lit(quiet)}}
                UninstallString = {{RemovalRemediation.Lit(command)}}; Rule = {{rule}}; Hive = $null
            })
            $calls
            """).SingleOrDefault();

        // Context-critical flags such as /currentuser are preserved alongside the package's silent switches.
        var currentUserCall = Uninstall("$false", "FabrikamNotes", "", "\"C:\\Program Files\\Fabrikam Notes\\uninst.exe\" /currentuser", "@{ Arguments = '/S'; AdditionalArguments = '' }");
        Assert.NotNull(currentUserCall);
        Assert.StartsWith(@"C:\Program Files\Fabrikam Notes\uninst.exe|", currentUserCall);
        var currentUserArgs = currentUserCall![(@"C:\Program Files\Fabrikam Notes\uninst.exe|".Length)..];
        Assert.Contains("/currentuser", currentUserArgs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/S", currentUserArgs, StringComparison.Ordinal);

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
        Assert.Contains("displayName = 'Remove Notes'", script);
        Assert.Contains("all matching versions", script);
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
        project.Intune.RemovalScope = RemovalScope.InstalledByUsers;

        var readme = RemovalRemediation.Readme(project, RemovalPlan.For(project));

        Assert.Contains("Don't assign the", readme);
        Assert.Contains("No full lifecycle test has run yet.", readme);
    }

    [Theory]
    [InlineData("{}", RemovalScope.Everywhere)]
    [InlineData("""{"buildRemovalRemediation":false}""", RemovalScope.Everywhere)]
    [InlineData("""{"buildRemovalRemediation":true}""", RemovalScope.InstalledByUsers)]
    [InlineData("""{"removalScope":"everywhere","buildRemovalRemediation":true}""", RemovalScope.Everywhere)]
    [InlineData("""{"removalScope":"installedByUsers"}""", RemovalScope.InstalledByUsers)]
    public void OlderProjectsKeepTheScopeOfEnabledRemediationsAndDropTheSwitch(string settings, RemovalScope scope)
    {
        var project = ProjectSerializer.Deserialize($$"""{"intune":{{settings}}}""");
        Assert.Equal(scope, project.Intune.RemovalScope);
        Assert.DoesNotContain("buildRemovalRemediation", ProjectSerializer.Serialize(project));
        Assert.Equal(scope, ProjectSerializer.Snapshot(project).Intune.RemovalScope);
    }

    [Fact]
    public void ChangingTheRemovalScopeRequiresARebuild()
    {
        var project = Exe();
        var before = ProjectFingerprint.Compute(project);
        project.Intune.RemovalScope = RemovalScope.InstalledByUsers;
        Assert.NotEqual(before, ProjectFingerprint.Compute(project));
    }

    [Fact]
    public async Task EveryBuildWritesTheScriptsAndRefreshesTheScopeWithoutRemovingOtherFiles()
    {
        var output = TestPaths.NewTempDirectory();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var options = new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = output };
        var folder = Path.Combine(output, RemovalRemediation.FolderName);

        var first = await PackageBuilder.BuildAsync(project, options);
        Assert.Equal(folder, first.RemediationPath);
        var detect = Path.Combine(folder, RemovalRemediation.DetectionFile);
        var remove = Path.Combine(folder, RemovalRemediation.RemediationFile);
        Assert.Contains("$scope = 'All'", File.ReadAllText(detect));
        Assert.Contains("$scope = 'All'", File.ReadAllText(remove));
        Assert.True(File.Exists(Path.Combine(folder, RemovalRemediation.PublishFile)));
        Assert.Contains("all matching versions", File.ReadAllText(Path.Combine(folder, RemovalRemediation.ReadmeFile)));
        Assert.Contains("Wrote the removal remediation for all versions", first.Log);

        var notes = Path.Combine(folder, "notes.txt");
        File.WriteAllText(notes, "Keep");
        project.Intune.RemovalScope = RemovalScope.InstalledByUsers;
        await PackageBuilder.BuildAsync(project, options);
        Assert.Contains("$scope = 'User'", File.ReadAllText(detect));
        Assert.Contains("$scope = 'User'", File.ReadAllText(remove));
        Assert.Equal("Keep", File.ReadAllText(notes));
        Assert.Empty(Directory.GetDirectories(output, ".packwright-*"));
    }

    [Fact]
    public async Task WithoutAnIdentifierBuildsStillWriteScriptsThatStopBeforeRemovalOrPublication()
    {
        var output = TestPaths.NewTempDirectory();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules.Clear();
        project.Uninstall.Main.Clear();
        project.Files[0].Analysis!.UpgradeCode = string.Empty;
        project.Files[0].Analysis!.ProductCode = string.Empty;
        project.Files[0].Analysis!.ProductName = string.Empty;

        var result = await PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = output });

        Assert.Contains(RemovalPlan.CantFindMessage, result.Warnings);
        Assert.Equal(4, Directory.GetFiles(result.RemediationPath).Length);
        foreach (var file in Directory.GetFiles(result.RemediationPath, "*.ps1"))
        {
            var script = File.ReadAllText(file);
            var ast = Parser.ParseInput(script, out _, out var errors);
            Assert.Empty(errors);
            Assert.IsType<ThrowStatementAst>(ast.EndBlock.Statements[0]);
            Assert.Contains(RemovalPlan.CantFindMessage, script);
        }
    }

    // ------------------------------------------------------------------ running the scripts' own functions

    /// <summary>A PowerShell session with the script's functions and settings, a signed-in user and a stand-in registry.</summary>
    internal static PowerShell Shell(string script)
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
            function Get-ChildItem([string]$LiteralPath, $ErrorAction) { if ($registry.Contains($LiteralPath)) { $registry[$LiteralPath] } }
            function Get-Item([string]$LiteralPath, $ErrorAction, [switch]$Force) {
                if ($LiteralPath -match '\\UpgradeCodes\\') {
                    $parent = Split-Path $LiteralPath -Parent
                    $registry[$parent] | Where-Object { $_.PSPath -eq $LiteralPath }
                }
            }
            function Write-Log([System.String]$Message) { }
            function Split-Path([System.String]$Path, [System.Management.Automation.SwitchParameter]$Parent) { $Path.Substring(0, $Path.LastIndexOf('\')) }
            function Start-Process { throw 'Unexpected process launch' }
            function Stop-Process { throw 'Unexpected process termination' }
            function Remove-Item { throw 'Unexpected deletion' }
            function Invoke-ProfileRemoval { throw 'Unexpected profile task' }
            """);
        definitions.AppendLine($"$hive = [pscustomobject]@{{ Sid = 'S-1-5-21-1000'; ProfilePath = '{ProfilePath}'; Root = '{UserRoot}'; Loaded = $false }}");
        definitions.AppendLine("$registry = @{}");
        Run(ps, definitions.ToString());
        return ps;
    }

    // Exercise the generated loop and command selection without launching, stopping or deleting anything.
    private static List<string> SimulateRemoval(PowerShell ps, string script)
    {
        var body = Parser.ParseInput(script, out _, out _).EndBlock.Statements.OfType<TryStatementAst>().Single();
        return Run(ps, $$"""
            $hives = @($hive)
            $removed = $failed = $machineRemoved = $machineFailed = 0
            $ProfileOwner = $null
            $CleanupOnly = $false
            $elevated = $true
            $calls = [System.Collections.Generic.List[string]]::new()
            function Stop-AppProcess { }
            function Start-Sleep { }
            function Test-MachineExecutable { $true }
            function Test-Path([string]$LiteralPath, [string]$PathType, $ErrorAction) {
                if ($PathType -eq 'Leaf') { return $true }
                foreach ($keys in $registry.Values) {
                    if ($keys.PSPath -contains $LiteralPath) { return $true }
                }
                return $false
            }
            function Start-Uninstaller([string]$FilePath, [string]$Arguments) {
                if ($Copy.Hive -and ($elevated -or $ProfileOwner -ne $Copy.Hive.Sid)) { throw 'Wrong account' }
                $calls.Add("$FilePath|$Arguments")
                foreach ($parent in @($registry.Keys)) {
                    $registry[$parent] = @($registry[$parent] | Where-Object { $_.PSPath -ne $Copy.Key })
                }
                return 0
            }
            function Invoke-ProfileRemoval($Hive, [switch]$CleanupOnly) {
                if ($CleanupOnly) { return $true }
                $scope = 'User'
                $ProfileOwner = $Hive.Sid
                $elevated = $false
                foreach ($profileCopy in @(Get-InstalledCopy -Hives @($Hive))) {
                    if (!(Remove-Copy -Copy $profileCopy)) { return $false }
                }
                return @(Get-InstalledCopy -Hives @($Hive)).Count -eq 0
            }
            function Remove-Leftover { }
            function Remove-EmptyDirectory { }
            function Remove-Shortcut { }
            function Remove-StartupEntry { }
            function Remove-MachineLeftover { }
            function Remove-ProfileLeftover { }
            function Test-ProfileLeftover { $false }
            function Remove-EmptyLeftover { }
            function Dismount-UserHive { }
            {{body.Extent.Text}}
            if ($scanProblems.Count -or $cleanupProblems.Count) { throw "$scanProblems $cleanupProblems" }
            if ($remaining.Count) { throw "Still installed: $($remaining.Name)" }
            $calls
            "$removed removed, $failed failed"
            """);
    }

    internal static List<string> Run(PowerShell ps, string script)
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

    [Fact]
    public void StandaloneExportWritesValidScriptsWithoutAToolkitAndRejectsUnidentifiableProjects()
    {
        var work = TestPaths.NewTempDirectory();
        try
        {
            var blank = ProjectFactory.CreateForRemoval("Packaging team", "Contoso");
            Assert.True(blank.RemediationOnly);
            Assert.Contains(ProjectValidator.Validate(blank), i => i.Severity == IssueSeverity.Error && i.Message.Contains("app name", StringComparison.OrdinalIgnoreCase));
            Assert.Throws<InvalidOperationException>(() => RemovalRemediation.Export(Path.Combine(work, "empty"), blank));

            blank.App.Vendor = "Fabrikam";
            blank.App.Name = "Notes";
            blank.Intune.RemovalScope = RemovalScope.InstalledByUsers;
            blank.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "FabrikamNotes" });
            blank.Uninstall.Main.Add(Catalog.StepCatalog.Create("uninstall-app", new Dictionary<string, string>
            {
                ["Name"] = "Fabrikam Notes",
                ["ArgumentList"] = "/S",
            }));
            blank.Uninstall.Post.Add(Catalog.StepCatalog.Create("remove-leftovers", new Dictionary<string, string>
            {
                ["ProfilePaths"] = @"AppData\Roaming\Fabrikam Notes",
            }));

            Assert.Empty(ProjectValidator.Validate(blank));

            var target = Path.Combine(work, "Remediation");
            Assert.False(RemovalRemediation.HasExistingFiles(target));
            var exported = RemovalRemediation.Export(target, blank);
            Assert.Equal(target, exported);
            Assert.True(RemovalRemediation.HasExistingFiles(target));

            foreach (var file in RemovalRemediation.OutputFiles)
            {
                var full = Path.Combine(target, file);
                Assert.True(File.Exists(full), $"Expected {file} to be written.");
                if (file.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.Empty(ScriptAnalyzer.SyntaxErrors(File.ReadAllText(full)));
                }
            }

            var detect = File.ReadAllText(Path.Combine(target, RemovalRemediation.DetectionFile));
            var readme = File.ReadAllText(Path.Combine(target, RemovalRemediation.ReadmeFile));
            Assert.DoesNotContain("Built from .", detect, StringComparison.Ordinal);
            Assert.DoesNotContain("No full lifecycle test has run yet", readme, StringComparison.Ordinal);
            Assert.DoesNotContain("The package installs for the signed-in user", readme, StringComparison.Ordinal);
            Assert.Contains("Fabrikam Notes", readme, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
    }

    [Fact]
    public void StandardPackageSerializationOmitsRemediationOnlyFlagAndRemediationProjectsRoundTrip()
    {
        var standard = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var standardJson = ProjectSerializer.Serialize(standard);
        Assert.DoesNotContain("remediationOnly", standardJson, StringComparison.OrdinalIgnoreCase);

        var removal = ProjectFactory.CreateForRemoval("Packaging team", "Contoso");
        removal.App.Vendor = "Contoso";
        removal.App.Name = "Agent";
        var removalJson = ProjectSerializer.Serialize(removal);
        Assert.Contains("\"remediationOnly\": true", removalJson, StringComparison.Ordinal);

        var reloaded = ProjectSerializer.Deserialize(removalJson);
        Assert.True(reloaded.RemediationOnly);
        Assert.Equal("Contoso", reloaded.App.Vendor);
        Assert.Equal("Agent", reloaded.App.Name);
    }

    [Fact]
    public void DelayedIntuneSyncIsDisabledByDefaultAndCanBeEnabled()
    {
        var project = Exe();
        Assert.False(project.Intune.RestartIntuneAfterRemoval);

        var disabledPlan = RemovalPlan.For(project);
        var disabledScript = RemovalRemediation.RemediationScript(project, disabledPlan);
        var disabledReadme = RemovalRemediation.Readme(project, disabledPlan);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(disabledScript));
        Assert.DoesNotContain("Register-IntuneSyncTask", disabledScript);
        Assert.DoesNotContain("Invoke-IntuneSyncTask", disabledScript);
        Assert.DoesNotContain("SyncIntuneTask", disabledScript);
        Assert.DoesNotContain("stops IntuneManagementExtension", disabledReadme);
        Assert.DoesNotContain(disabledPlan.Summary(), line => line.Contains("Intune check-in", StringComparison.OrdinalIgnoreCase));

        var before = ProjectFingerprint.Compute(project);
        project.Intune.RestartIntuneAfterRemoval = true;
        Assert.NotEqual(before, ProjectFingerprint.Compute(project));

        var enabledPlan = RemovalPlan.For(project);
        var enabledScript = RemovalRemediation.RemediationScript(project, enabledPlan);
        var enabledReadme = RemovalRemediation.Readme(project, enabledPlan);

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(enabledScript));
        Assert.All(enabledScript, c => Assert.True(c < 128));
        Assert.Contains("param([string]$ProfileOwner, [switch]$CleanupOnly, [string]$SyncIntuneTask, [string]$SyncPolicyId, [string]$SyncSinceUtc)", enabledScript);
        Assert.Contains("function Register-IntuneSyncTask", enabledScript);
        Assert.Contains("function Invoke-IntuneSyncTask", enabledScript);
        Assert.Contains("function Get-RemediationReportWaitReason", enabledScript);
        Assert.Contains("function Get-IntuneBusyReason", enabledScript);
        Assert.Contains("function Reset-IntuneWin32Reevaluation", enabledScript);
        Assert.Contains("function Remove-IntuneSyncArtifact", enabledScript);
        Assert.Contains("if (!$ProfileOwner -and $removed -gt 0)", enabledScript);
        Assert.Contains(@"SOFTWARE\Microsoft\IntuneManagementExtension\Win32Apps", enabledScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IntuneManagementExtension", enabledReadme);
        Assert.Contains(enabledPlan.Summary(), line => line.Contains("Intune check-in", StringComparison.OrdinalIgnoreCase));

        // Register-IntuneSyncTask must only be called AFTER the verification gate exits on incomplete removal.
        var gateIndex = enabledScript.IndexOf("exit 1", StringComparison.Ordinal);
        var triggerIndex = enabledScript.IndexOf("if (!$ProfileOwner -and $removed -gt 0)", StringComparison.Ordinal);
        Assert.True(gateIndex > 0 && triggerIndex > gateIndex, "Sync trigger must run only after verification gate.");

        // Round-trip & backward compatibility: explicit true stays true; legacy JSON omitting it defaults safely to false.
        var roundTripped = ProjectSerializer.Deserialize(ProjectSerializer.Serialize(project));
        Assert.True(roundTripped.Intune.RestartIntuneAfterRemoval);
        var legacy = ProjectSerializer.Deserialize("""{"intune":{"removalScope":"everywhere"}}""");
        Assert.False(legacy.Intune.RestartIntuneAfterRemoval);
    }

    [Fact]
    public void DelayedIntuneSyncWaitsForActiveOperationsResetsWhileStoppedRecoversAndCleansUp()
    {
        var project = Exe();
        project.Intune.RestartIntuneAfterRemoval = true;
        var script = RemovalRemediation.RemediationScript(project, RemovalPlan.For(project));
        using var ps = Shell(script);
        const string validTask = "Packwright-ImeSync-0123456789abcdef0123456789abcdef";

        var results = Run(ps, $$"""
            $elevated = $true
            $ProfileOwner = $null
            $logs = [System.Collections.Generic.List[string]]::new()
            function Write-Log([System.String]$Message) { $logs.Add($Message) }
            function Start-Sleep { }

            $events = [System.Collections.Generic.List[string]]::new()
            $cleaned = [System.Collections.Generic.List[string]]::new()
            $serviceStatus = 'Running'
            $throwOnStop = $false
            $busyQueue = [System.Collections.Generic.Queue[object]]::new()

            function Get-Service([string]$Name, $ErrorAction) {
                if ($null -eq $serviceStatus) { return $null }
                [pscustomobject]@{ Status = $serviceStatus }
            }
            function Stop-Service([string]$Name, [switch]$Force, $ErrorAction) {
                $script:events.Add('stop')
                $script:serviceStatus = 'Stopped'
                if ($script:throwOnStop) {
                    throw 'Service stop timed out'
                }
            }
            function Reset-IntuneWin32Reevaluation {
                $script:events.Add("reset:$script:serviceStatus")
                return 1
            }
            function Start-Service([string]$Name, $ErrorAction) {
                $script:events.Add('start')
                $script:serviceStatus = 'Running'
            }
            function Get-RemediationReportWaitReason { return $null }
            function Get-IntuneBusyReason {
                if ($script:busyQueue.Count -gt 0) { return $script:busyQueue.Dequeue() }
                return $null
            }
            function Remove-IntuneSyncArtifact([string]$TaskName, $RootFolder) {
                $script:cleaned.Add($TaskName)
            }

            # 1. Idle immediately -> stops, resets while stopped, starts, and cleans up.
            Invoke-IntuneSyncTask -TaskName '{{validTask}}' -MaxWaitSeconds 5 -PollSeconds 0
            "idle:$($events -join '>')|$($cleaned.Count)"

            # 2. Busy twice then idle -> waits, then stops/resets/starts and cleans up.
            $events.Clear(); $cleaned.Clear()
            $busyQueue.Enqueue('AgentExecutor is running')
            $busyQueue.Enqueue('Windows Installer is busy')
            Invoke-IntuneSyncTask -TaskName '{{validTask}}' -MaxWaitSeconds 5 -PollSeconds 0
            "busyThenIdle:$($events -join '>')|$($cleaned.Count)"

            # 3. Stays busy past MaxWaitSeconds -> skips restart, still cleans up.
            $events.Clear(); $cleaned.Clear()
            function Get-IntuneBusyReason { return 'AgentExecutor is running' }
            Invoke-IntuneSyncTask -TaskName '{{validTask}}' -MaxWaitSeconds 0 -PollSeconds 0
            "timeout:$($events -join '>')|$($cleaned.Count)"

            # 4. Stop fails leaving service stopped -> recovers via Start-Service, still cleans up.
            $events.Clear(); $cleaned.Clear(); $throwOnStop = $true
            function Get-IntuneBusyReason { return $null }
            Invoke-IntuneSyncTask -TaskName '{{validTask}}' -MaxWaitSeconds 5 -PollSeconds 0
            "recover:$($events -join '>')|$serviceStatus|$($cleaned.Count)"

            # 5. Service absent -> skips restart, still cleans up.
            $events.Clear(); $cleaned.Clear(); $throwOnStop = $false; $serviceStatus = $null
            Invoke-IntuneSyncTask -TaskName '{{validTask}}' -MaxWaitSeconds 5 -PollSeconds 0
            "missing:$($events -join '>')|$($cleaned.Count)"

            # 6. Invalid task name -> ignored completely.
            $events.Clear(); $cleaned.Clear(); $serviceStatus = 'Running'
            Invoke-IntuneSyncTask -TaskName 'SomeOtherTask' -MaxWaitSeconds 5 -PollSeconds 0
            "invalid:$($events -join '>')|$($cleaned.Count)"
            """);

        Assert.Equal(
            [
                "idle:stop>reset:Stopped>start|1",
                "busyThenIdle:stop>reset:Stopped>start|1",
                "timeout:|1",
                "recover:stop>start|Running|1",
                "missing:|1",
                "invalid:|0",
            ],
            results);
    }

    [Fact]
    public void DelayedIntuneSyncTimesKeepColonsWhateverTheDevicesTimeSeparator()
    {
        var project = Exe();
        project.Intune.RestartIntuneAfterRemoval = true;
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));
        const string validTask = "Packwright-ImeSync-0123456789abcdef0123456789abcdef";

        var results = Run(ps, $$"""
            $previous = [System.Threading.Thread]::CurrentThread.CurrentCulture
            $culture = [System.Globalization.CultureInfo]::InvariantCulture.Clone()
            $culture.DateTimeFormat.TimeSeparator = '.'
            [System.Threading.Thread]::CurrentThread.CurrentCulture = $culture
            try
            {
                $utc = [datetime]::SpecifyKind([datetime]::new(2026, 12, 18, 10, 15, 30), [System.DateTimeKind]::Utc)
                "device:$($utc.ToString('HH:mm'))"
                $text = ConvertTo-IntuneSyncTimeText -Utc $utc
                "text:$text"

                $elevated = $true
                $ProfileOwner = $null
                function Write-Log([System.String]$Message) { }
                function Start-Sleep { }
                function Get-Service([string]$Name, $ErrorAction) { [pscustomobject]@{ Status = 'Running' } }
                function Stop-Service([string]$Name, [switch]$Force, $ErrorAction) { }
                function Start-Service([string]$Name, $ErrorAction) { }
                function Reset-IntuneWin32Reevaluation { 0 }
                function Get-IntuneBusyReason { $null }
                function Remove-IntuneSyncArtifact([string]$TaskName, $RootFolder) { }
                function Get-RemediationReportWaitReason([string]$PolicyId, $SinceUtc) { $script:seenSince = $SinceUtc; $null }

                Invoke-IntuneSyncTask -TaskName '{{validTask}}' -SinceUtc $text -MaxWaitSeconds 5 -PollSeconds 0
                "since:$(($script:seenSince -is [datetime]) -and $script:seenSince -eq $utc -and $script:seenSince.Kind -eq 'Utc')"
            }
            finally
            {
                [System.Threading.Thread]::CurrentThread.CurrentCulture = $previous
            }
            """);

        Assert.Equal(["device:10.15", "text:2026-12-18T10:15:30Z", "since:True"], results);
    }

    [Fact]
    public void RemediationReportWaitRespectsImeDelayedPolicyResultUploadBeforeRestarting()
    {
        var work = TestPaths.NewTempDirectory();
        var logPath = Path.Combine(work, "HealthScripts.log");
        const string policyId = "a28891cb-f87b-4bb2-924d-8184a5a3d611";
        const string otherPolicyId = "49a328d5-75a2-4a91-b0b3-d3f8dec4ed2b";
        var project = Exe();
        project.Intune.RestartIntuneAfterRemoval = true;
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        var nowLocal = DateTime.Now;
        var sinceUtc = nowLocal.AddSeconds(-60).ToUniversalTime();
        string CmLine(DateTime localTime, string msg) =>
            $"<![LOG[{msg}]LOG]!><time=\"{localTime:HH:mm:ss}.0000000\" date=\"{localTime.Month}-{localTime.Day}-{localTime.Year}\" component=\"HealthScripts\" context=\"\" type=\"1\" thread=\"9\" file=\"\">";

        // 1. Empty / missing log within fallback window -> waits.
        var noLog = Run(ps, $"[string](Get-RemediationReportWaitReason -PolicyId '{policyId}' -SinceUtc ([datetime]::Parse('{sinceUtc:o}').ToUniversalTime()) -MinFallbackSeconds 210 -SettleSeconds 0 -HealthLogPath {RemovalRemediation.Lit(logPath)})");
        Assert.Contains("still be reporting", noLog.Single());

        // 2. Post-detection finished and IME queued a 108s random report delay; another policy stopped in the meantime -> MUST keep waiting.
        File.WriteAllLines(logPath,
        [
            CmLine(nowLocal.AddSeconds(-48), $"[HS] the post detection script result for {policyId} is True"),
            CmLine(nowLocal.AddSeconds(-48), "[ODPR] starting to send report"),
            CmLine(nowLocal.AddSeconds(-48), "Policy Result workload is delayed for 108 secs"),
            CmLine(nowLocal.AddSeconds(-30), $"data in request = [{{\"PolicyId\":\"{otherPolicyId}\",\"Result\":3}}]"),
            CmLine(nowLocal.AddSeconds(-30), "[HS] Runner----------------------------------------------------- policy poller stopped. ----------------------------------------------------- "),
        ]);
        var delayed = Run(ps, $"[string](Get-RemediationReportWaitReason -PolicyId '{policyId}' -SinceUtc ([datetime]::Parse('{sinceUtc:o}').ToUniversalTime()) -MinFallbackSeconds 210 -SettleSeconds 0 -HealthLogPath {RemovalRemediation.Lit(logPath)})");
        Assert.Contains("delayed 108s", delayed.Single());

        // 3. Our policy's report is sent and policy poller stops -> immediately ready (with SettleSeconds 0) and settles when SettleSeconds > 0.
        File.AppendAllLines(logPath,
        [
            CmLine(nowLocal.AddSeconds(-2), "[HS] sending results to service.."),
            CmLine(nowLocal.AddSeconds(-2), $"data in request = [{{\"PolicyId\":\"{policyId}\",\"Result\":4,\"RemediationStatus\":1}}]"),
            CmLine(nowLocal.AddSeconds(-2), "[HS] Saving policy results for user: bf3cd73e-39e9-44d0-84ca-4555738ef4d7"),
            CmLine(nowLocal.AddSeconds(-2), "[HS] Runner----------------------------------------------------- policy poller stopped. ----------------------------------------------------- "),
        ]);
        var settling = Run(ps, $"[string](Get-RemediationReportWaitReason -PolicyId '{policyId}' -SinceUtc ([datetime]::Parse('{sinceUtc:o}').ToUniversalTime()) -MinFallbackSeconds 210 -SettleSeconds 15 -HealthLogPath {RemovalRemediation.Lit(logPath)})");
        Assert.Contains("finishing remediation reporting", settling.Single());

        var ready = Run(ps, $"[string](Get-RemediationReportWaitReason -PolicyId '{policyId}' -SinceUtc ([datetime]::Parse('{sinceUtc:o}').ToUniversalTime()) -MinFallbackSeconds 210 -SettleSeconds 0 -HealthLogPath {RemovalRemediation.Lit(logPath)})");
        Assert.Equal(string.Empty, ready.Single());
    }

    [Fact]
    public void ResetIntuneWin32ReevaluationClearsMatchedSubgraphWithSlashHashAndNeverWipesUnmatchedApps()
    {
        var work = TestPaths.NewTempDirectory();
        var testRegRoot = $@"Software\PackwrightTests\ImeSync_{Guid.NewGuid():N}";
        const string userScope = "bf3cd73e-39e9-44d0-84ca-4555738ef4d7";
        const string citrixId = "5aebf22d-5389-427e-b2a2-a47f3947287a";
        const string edgeId = "1ce8262d-aa2f-41b3-85a5-b25c3780198f";
        const string failedId = "9e36db01-0b4a-4b19-8865-fffd69c17009";
        const string citrixHash = "gFP45+1KdsgVQt1/1snrKsW+5rz68DLYqN1VLEoU9j4=";
        const string edgeHash = "7JyQ7RKBbZiOTbe9l9/lMldqnUpTOIdJKgysKawt2I8=";
        const string failedHash = "fGSMejJi/zyTP1WmKmZzJPlkv9uRURrvHSYabNhCXG4=";

        var project = new PackageProject();
        project.App.Vendor = "Citrix Systems";
        project.App.Name = "Citrix Workspace";
        project.Intune.RestartIntuneAfterRemoval = true;
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Citrix Workspace*" });

        var script = RemovalRemediation.RemediationScript(project, RemovalPlan.For(project));

        using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Registry64);
        try
        {
            void SeedRegistry()
            {
                baseKey.DeleteSubKeyTree(testRegRoot, throwOnMissingSubKey: false);
                using var root = baseKey.CreateSubKey(testRegRoot);
                using (var grs = root.CreateSubKey($@"{userScope}\GRS"))
                {
                    using (var k = grs.CreateSubKey(citrixHash))
                    {
                        k.SetValue("SubgraphEvaluationTimeUTC", "12/18/2026 01:57:30");
                        k.SetValue(citrixId, "12/18/2026 01:57:30");
                    }

                    using (var k = grs.CreateSubKey(edgeHash))
                    {
                        k.SetValue("SubgraphEvaluationTimeUTC", "12/18/2026 01:36:13");
                    }

                    using (var k = grs.CreateSubKey(failedHash))
                    {
                        k.SetValue("SubgraphEvaluationTimeUTC", "12/18/2026 02:01:46");
                        k.SetValue(failedId, "12/18/2026 02:01:46");
                    }
                }

                using (var rep = root.CreateSubKey($@"Reporting\{userScope}\{failedId}"))
                {
                    rep.SetValue("ReportingState", """{"EnforcementState":5000,"EnforcementErrorCode":-2147023293}""");
                }
            }

            // 1. Targeted reset via AppWorkload.log -> clears ONLY Citrix's subgraph (handling '/' in the hash key), leaving Edge and failed app intact.
            SeedRegistry();
            File.WriteAllText(Path.Combine(work, "AppWorkload.log"),
                $$"""
                <![LOG[Get policies = [{"Id":"{{edgeId}}","Name":"Microsoft Edge for Windows 10 and later","Version":1},{"Id":"{{citrixId}}","Name":"Citrix Workspace 26.10.0.31","Version":1},{"Id":"{{failedId}}","Name":"Other Failing App","Version":1}]]LOG]!><time="02:16:21.0000000" date="12-18-2026" component="AppWorkload" context="" type="1" thread="10" file="">
                <![LOG[[Win32App][GRSManager] App with id: {{citrixId}} has no recorded GRS value which will be treated as expired.
                Hash = {{citrixHash}}]LOG]!><time="02:16:21.5596149" date="12-18-2026" component="AppWorkload" context="" type="1" thread="10" file="">
                """);

            using var ps = Shell(script);
            var targetedCount = Run(ps, $"Reset-IntuneWin32Reevaluation -RegistryHive ([Microsoft.Win32.RegistryHive]::CurrentUser) -SubKeyPath {RemovalRemediation.Lit(testRegRoot)} -LogDirectory {RemovalRemediation.Lit(work)}");
            Assert.Equal(["1"], targetedCount);

            using (var grs = baseKey.OpenSubKey($@"{testRegRoot}\{userScope}\GRS")!)
            {
                using var citrixKey = grs.OpenSubKey(citrixHash)!;
                Assert.Null(citrixKey.GetValue("SubgraphEvaluationTimeUTC"));
                Assert.Null(citrixKey.GetValue(citrixId));

                using var edgeKey = grs.OpenSubKey(edgeHash)!;
                Assert.Equal("12/18/2026 01:36:13", edgeKey.GetValue("SubgraphEvaluationTimeUTC"));

                using var failedKey = grs.OpenSubKey(failedHash)!;
                Assert.Equal("12/18/2026 02:01:46", failedKey.GetValue("SubgraphEvaluationTimeUTC"));
                Assert.Equal("12/18/2026 02:01:46", failedKey.GetValue(failedId));
            }

            // 2. Empty log dir (no matched apps) -> never wipes unrelated or failed subgraphs.
            SeedRegistry();
            var emptyLogs = Directory.CreateDirectory(Path.Combine(work, "empty")).FullName;
            var fallbackCount = Run(ps, $"Reset-IntuneWin32Reevaluation -RegistryHive ([Microsoft.Win32.RegistryHive]::CurrentUser) -SubKeyPath {RemovalRemediation.Lit(testRegRoot)} -LogDirectory {RemovalRemediation.Lit(emptyLogs)}");
            Assert.Equal(["0"], fallbackCount);

            using (var grs = baseKey.OpenSubKey($@"{testRegRoot}\{userScope}\GRS")!)
            {
                using var citrixKey = grs.OpenSubKey(citrixHash)!;
                Assert.Equal("12/18/2026 01:57:30", citrixKey.GetValue("SubgraphEvaluationTimeUTC"));
                Assert.Equal("12/18/2026 01:57:30", citrixKey.GetValue(citrixId));

                using var edgeKey = grs.OpenSubKey(edgeHash)!;
                Assert.Equal("12/18/2026 01:36:13", edgeKey.GetValue("SubgraphEvaluationTimeUTC"));

                using var failedKey = grs.OpenSubKey(failedHash)!;
                Assert.Equal("12/18/2026 02:01:46", failedKey.GetValue("SubgraphEvaluationTimeUTC"));
                Assert.Equal("12/18/2026 02:01:46", failedKey.GetValue(failedId));
            }
        }
        finally
        {
            baseKey.DeleteSubKeyTree(testRegRoot, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void GetIntuneBusyReasonDetectsActiveAgentExecutorAndAppDeployments()
    {
        var project = Exe();
        project.Intune.RestartIntuneAfterRemoval = true;
        var script = RemovalRemediation.RemediationScript(project, RemovalPlan.For(project));
        Assert.Contains("'Global\\_MSIExecute'", script, StringComparison.Ordinal);

        // Isolate the mutex check from any real Windows Installer activity on the host machine.
        var testMutexName = $"Local\\PackwrightTestMsi_{Guid.NewGuid():N}";
        using var ps = Shell(script.Replace("'Global\\_MSIExecute'", $"'{testMutexName}'", StringComparison.Ordinal));

        var results = Run(ps, """
            $runningProcesses = @()
            function Get-Process([string]$Name, $ErrorAction) {
                if ($runningProcesses -contains $Name) { [pscustomobject]@{ Name = $Name } }
            }
            function Get-CimInstance { $null }
            function Test-Path { $false }

            $runningProcesses = @('AgentExecutor')
            "agent:$(Get-IntuneBusyReason)"

            $runningProcesses = @('Invoke-AppDeployToolkit')
            "adt:$(Get-IntuneBusyReason)"

            $runningProcesses = @()
            "idle:$([string](Get-IntuneBusyReason))"
            """);

        using (new Mutex(initiallyOwned: false, name: testMutexName))
        {
            results.AddRange(Run(ps, "\"msi:$([string](Get-IntuneBusyReason))\""));
        }

        results.AddRange(Run(ps, "\"afterMsi:$([string](Get-IntuneBusyReason))\""));

        Assert.Equal(
            [
                "agent:AgentExecutor is running",
                "adt:an app deployment is running",
                "idle:",
                "msi:Windows Installer is busy",
                "afterMsi:",
            ],
            results);
    }

    [Fact]
    public void RegisterIntuneSyncTaskSkipsSafelyWhenServiceIsAbsentOrInProfileContext()
    {
        var project = Exe();
        project.Intune.RestartIntuneAfterRemoval = true;
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        var results = Run(ps, """
            $elevated = $true
            $ProfileOwner = $null
            $logs = [System.Collections.Generic.List[string]]::new()
            $serviceChecked = 0
            function Write-Log([System.String]$Message) { $logs.Add($Message) }
            function Get-Service([string]$Name, $ErrorAction) { $script:serviceChecked++; return $null }

            Register-IntuneSyncTask
            "noService:$serviceChecked,$($logs.Count)"

            # Inside a per-user profile child run, Register-IntuneSyncTask must never run.
            $serviceChecked = 0; $logs.Clear()
            $ProfileOwner = 'S-1-5-21-1000'
            Register-IntuneSyncTask
            "profile:$serviceChecked,$($logs.Count)"
            """);

        Assert.Equal(["noService:1,1", "profile:0,0"], results);
    }

    [Fact]
    public void EnterpriseReleaseSuffixesPublisherAliasesAndKnownProcessesAreMatched()
    {
        var citrix = ProjectFactory.CreateForRemoval();
        citrix.App.Vendor = "Citrix Systems";
        citrix.App.Name = "Citrix Workspace";
        citrix.Uninstall.Main.Add(Catalog.StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = "Citrix Workspace 2402 LTSR CU2",
            ["ArgumentList"] = "/silent /uninstall",
        }));

        var citrixPlan = RemovalPlan.For(citrix);
        var citrixRule = Assert.Single(citrixPlan.Names);
        Assert.Matches(citrixRule.Pattern, "Citrix Workspace 2402 LTSR CU2");
        Assert.Matches(citrixRule.Pattern, "Citrix Workspace 2402 LTSR CU3 (x64)");
        Assert.Matches(citrixRule.Pattern, "Citrix Workspace 2503 CR");
        Assert.Matches(citrixRule.Pattern, "Citrix Workspace LTSR");
        Assert.Matches(citrixRule.Pattern, "Citrix Workspace 26.10.0");
        Assert.DoesNotMatch(citrixRule.Pattern, "Citrix Workspace Helper");
        Assert.Matches(citrixRule.Publisher, "Citrix Systems, Inc.");
        Assert.Matches(citrixRule.Publisher, "Cloud Software Group, Inc.");
        Assert.Matches(citrixRule.Publisher, "Citrix");
        Assert.Contains("SelfService", citrixPlan.Processes);
        Assert.Contains("wfica32", citrixPlan.Processes);

        var nord = ProjectFactory.CreateForRemoval();
        nord.App.Vendor = "NordPass Team";
        nord.App.Name = "NordPass";
        nord.Uninstall.Main.Add(Catalog.StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = "NordPass",
            ["ArgumentList"] = "/S",
        }));

        var nordPlan = RemovalPlan.For(nord);
        Assert.Contains(nordPlan.Names, r => System.Text.RegularExpressions.Regex.IsMatch("NordPass 7.13.7", r.Pattern));
        Assert.Contains(nordPlan.Names, r => System.Text.RegularExpressions.Regex.IsMatch("NordPass Password Manager 7.13.7", r.Pattern));
        var nordRule = nordPlan.Names[0];
        Assert.Matches(nordRule.Publisher, "NordPass Team");
        Assert.Matches(nordRule.Publisher, "Nord Security UAB");
        Assert.Matches(nordRule.Publisher, "NordSec B.V.");
        Assert.Contains("NordPass", nordPlan.Processes);
    }

    [Fact]
    public void DisplayNamePatternHandlesEsrLtsEditionTrademarksWildcardsAndYymmReleases()
    {
        var project = ProjectFactory.CreateForRemoval();
        project.App.Vendor = "Mozilla";
        project.App.Name = "Firefox";
        project.Uninstall.Main.Add(Catalog.StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = "Mozilla Firefox\n7-Zip\nAdobe® Acrobat® Reader\nCitrix Workspace*",
        }));

        var plan = RemovalPlan.For(project);
        Assert.Contains(plan.Names, r => System.Text.RegularExpressions.Regex.IsMatch("Mozilla Firefox 128.0 ESR (x64 en-US)", r.Pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            && System.Text.RegularExpressions.Regex.IsMatch("Firefox 130.0", r.Pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        Assert.Contains(plan.Names, r => System.Text.RegularExpressions.Regex.IsMatch("7-Zip 24.08 (x64 edition)", r.Pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        Assert.Contains(plan.Names, r => System.Text.RegularExpressions.Regex.IsMatch("Adobe Acrobat Reader 24.0", r.Pattern)
            && System.Text.RegularExpressions.Regex.IsMatch("Adobe\u00AE Acrobat\u00AE Reader", r.Pattern));
        Assert.Contains(plan.Names, r => System.Text.RegularExpressions.Regex.IsMatch("Citrix Workspace Custom Build", r.Pattern));

        // Year-month 2402 is treated as a release even without App.Version, while SQL Server 2012 keeps 2012.
        var manual = ProjectFactory.CreateForRemoval();
        manual.App.Name = "Citrix Workspace";
        manual.Uninstall.Main.Add(Catalog.StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = "Citrix Workspace 2402\nSQL Server 2012",
        }));
        var manualPlan = RemovalPlan.For(manual);
        Assert.Contains(manualPlan.Names, r => System.Text.RegularExpressions.Regex.IsMatch("Citrix Workspace 2507", r.Pattern));
        var sqlRule = Assert.Single(manualPlan.Names, r => r.Label.Contains("SQL Server", StringComparison.Ordinal));
        Assert.Matches(sqlRule.Pattern, "SQL Server 2012");
        Assert.DoesNotMatch(sqlRule.Pattern, "SQL Server 2019");
    }

    [Fact]
    public void CustomApplicationTypeStillNarrowsMatchingWhileRemediationOnlyIgnoresHiddenDetectionRules()
    {
        var project = ProjectFactory.CreateForRemoval();
        project.App.Vendor = "Fabrikam";
        project.App.Name = "Notes";
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Ghost App*" });
        project.Uninstall.Main.Add(Catalog.StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = "Fabrikam Notes",
            ["ApplicationType"] = "MSI",
        }));

        var plan = RemovalPlan.For(project);
        var rule = Assert.Single(plan.Names);
        Assert.Equal("MSI", rule.Type);
        Assert.DoesNotContain(plan.Names, r => r.Label.Contains("Ghost App", StringComparison.Ordinal));
    }

    [Fact]
    public void MsixPackagesAndPublishedIntuneAppIdsAreIncludedInRemovalPlan()
    {
        var project = ProjectFactory.CreateForRemoval();
        project.App.Name = "Contoso Store App";
        project.Uninstall.Main.Add(Catalog.StepCatalog.Create("msix-remove", new Dictionary<string, string>
        {
            ["PackageName"] = "Contoso.StoreApp",
        }));
        project.Publishing.History.Add(new PublishedApp { AppId = "5AEBF22D-5389-427E-B2A2-A47F3947287A" });
        project.Publishing.History.Add(new PublishedApp { AppId = "not-a-guid" });

        var plan = RemovalPlan.For(project);
        Assert.True(plan.CanFind);
        Assert.Equal(["Contoso.StoreApp"], plan.MsixPackages);
        var readme = RemovalRemediation.Readme(project, plan);
        Assert.Contains("MSIX packages pending removal", readme);
        Assert.DoesNotContain(IntuneArtifacts.ScopeTagPermission, readme);
        Assert.Equal(["5aebf22d-5389-427e-b2a2-a47f3947287a"], plan.IntuneAppIds);
        Assert.Contains(plan.Summary(), line => line.Contains("Contoso.StoreApp", StringComparison.Ordinal));
    }

    [Fact]
    public void CleanupNormalisesEnvPathsPreservesLiteralDollarNamesAndRedirectsHkcuRegistryKeys()
    {
        var project = Exe();
        project.Uninstall.Post.Add(new Step("remove-leftovers", new Dictionary<string, string>
        {
            ["Folders"] = "$env:ProgramData/Fabrikam\n%ProgramFiles%/Fabrikam Notes",
            ["RegistryKeys"] = "HKCU/Software/Fabrikam/PerUser\nHKLM/Software/Fabrikam/$Config",
            ["Services"] = "MSSQL$SQLEXPRESS",
            ["Tasks"] = "Fabrikam/NightlyTask",
        }));

        var plan = RemovalPlan.For(project);
        Assert.Contains(@"$envProgramData\Fabrikam", plan.Cleanup.Folders);
        Assert.Contains(@"$envProgramFiles\Fabrikam Notes", plan.Cleanup.Folders);
        Assert.Contains(@"HKLM:\Software\Fabrikam\$Config", plan.Cleanup.RegistryKeys);
        Assert.DoesNotContain(plan.Cleanup.RegistryKeys, k => k.Contains("PerUser", StringComparison.Ordinal));
        Assert.Contains(@"Software\Fabrikam\PerUser", plan.Cleanup.UserKeys);
        Assert.Contains("MSSQL$SQLEXPRESS", plan.Cleanup.Services);
        Assert.Contains(@"\Fabrikam\NightlyTask", plan.Cleanup.Tasks);
        Assert.Empty(plan.LeftOut);
    }

    [Fact]
    public void EmbeddedPrimaryMsisInInstallShieldBundlesContributeUpgradeCodesWithoutPullingRuntimes()
    {
        var project = ProjectFactory.CreateEmpty();
        var analysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe,
            Framework = InstallerFramework.InstallShieldMsi,
            ContainsMsi = true,
            ProductName = "Contoso Agent",
            Manufacturer = "Contoso Corp.",
            SilentInstallArgs = "/s /v\"/qn\"",
            SilentUninstallArgs = "/s /x /v\"/qn\"",
        };
        var appMsi = new PackedMsi { ProductCode = Guid.NewGuid().ToString("B"), UpgradeCode = Guid.NewGuid().ToString("B"), ProductName = "Contoso Agent", Manufacturer = "Contoso Corp." };
        var runtimeMsi = new PackedMsi { ProductCode = Guid.NewGuid().ToString("B"), UpgradeCode = Guid.NewGuid().ToString("B"), ProductName = "Microsoft Visual C++ 2022 Redistributable", Manufacturer = "Microsoft" };
        analysis.Options = new OptionFinding { Msis = [appMsi, runtimeMsi] };
        ProjectFactory.AddInstaller(project, "setup.exe", analysis, populateMetadata: true);

        var plan = RemovalPlan.For(project);
        Assert.Contains(appMsi.ProductCode.ToUpperInvariant(), plan.ProductCodes);
        Assert.Contains(RemovalPlan.PackGuid(Guid.Parse(appMsi.UpgradeCode)), plan.UpgradeCodes);
        Assert.DoesNotContain(runtimeMsi.ProductCode.ToUpperInvariant(), plan.ProductCodes);
    }

    [Fact]
    public void RemediationLibraryAndIntunePublisherIsolatePublishedScriptIdsByScope()
    {
        var root = TestPaths.NewTempDirectory();
        var project = Exe();
        project.Intune.RemovalScope = RemovalScope.InstalledByUsers;
        var userPlan = RemovalPlan.For(project);
        var userBuilt = TestPaths.NewTempDirectory();
        RemovalRemediation.WriteTo(userBuilt, project, userPlan);
        var userPub = new PublishedRemediation
        {
            TenantId = "tenant-1",
            ScriptId = "11111111-2222-3333-4444-555555555555",
            DisplayName = userPlan.DisplayName,
            Scope = nameof(RemovalScope.InstalledByUsers),
            PublishedAt = DateTimeOffset.UtcNow,
        };
        project.Publishing.Remediations.Add(userPub);
        var userFolder = RemediationLibrary.Save(root, userBuilt, userPlan, published: [userPub])!;

        project.Intune.RemovalScope = RemovalScope.Everywhere;
        var allPlan = RemovalPlan.For(project);
        var allBuilt = TestPaths.NewTempDirectory();
        RemovalRemediation.WriteTo(allBuilt, project, allPlan);
        var allFolder = RemediationLibrary.Save(root, allBuilt, allPlan, published: project.Publishing.Remediations)!;

        Assert.NotEqual(userFolder, allFolder);
        Assert.EndsWith(" (User profiles)", userFolder);
        Assert.Empty(RemediationLibrary.ReadRecord(allFolder).Published);
        Assert.Single(RemediationLibrary.ReadRecord(userFolder).Published);
        Assert.Empty(IntunePublisher.RemediationParameters(project));

        project.Intune.RemovalScope = RemovalScope.InstalledByUsers;
        var userParams = IntunePublisher.RemediationParameters(project);
        Assert.Equal([("UpdateScriptId", userPub.ScriptId)], userParams);
    }

    [Fact]
    public void IsSameAppMatchesSinglePartAndPrereleaseVersionsWithoutMatchingSiblingApps()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        Assert.True(RemovalPlan.IsSameApp("Contoso Agent 2402", project));
        Assert.True(RemovalPlan.IsSameApp("Contoso Agent 2.4.1-beta", project));
        Assert.True(RemovalPlan.IsSameApp("Contoso Agent 2402 LTSR", project));
        Assert.False(RemovalPlan.IsSameApp("Contoso Agent Viewer 2402", project));
    }

    private static FakeKey Key(string parent, string id, string name, string publisher, bool msi = false, string uninstall = "", string version = "1.0") => new(parent, id, new Dictionary<string, object?>
    {
        ["DisplayName"] = name,
        ["Publisher"] = publisher,
        ["DisplayVersion"] = version,
        ["WindowsInstaller"] = msi ? 1 : 0,
        ["UninstallString"] = uninstall,
    });

    /// <summary>Stands in for a registry key under Uninstall, with the members the scripts use.</summary>
    public sealed class FakeKey(string parent, string id, Dictionary<string, object?> values) : IDisposable
    {
        public string Parent { get; } = parent;

        public string PSChildName { get; } = id;

        public string PSPath => Parent + "\\" + PSChildName;

        public string[] GetValueNames() => values.Keys.ToArray();

        public object? GetValue(string name) => values.TryGetValue(name, out var value) ? value : null;

        public object? GetValue(string name, object? defaultValue, Microsoft.Win32.RegistryValueOptions options) => GetValue(name) ?? defaultValue;

        public void Dispose()
        {
        }
    }
}
