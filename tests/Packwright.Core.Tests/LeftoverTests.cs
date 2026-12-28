using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using Microsoft.Win32;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class LeftoverTests
{
    internal static TestReport CitrixReport()
    {
        var report = TestReport.Read(Path.Combine(TestPaths.Fixtures, "Results", "citrix-workspace-lifecycle.json"));
        Assert.NotNull(report);
        return report!;
    }

    private static TestReport Report(params string[] leftovers) => new()
    {
        Scenario = "Lifecycle",
        AppName = "Contoso Agent",
        Leftovers = [.. leftovers],
        Checks = [new TestCheck { Id = "uninstall-leftovers", Status = "warning", Detail = $"{leftovers.Length} items remain" }],
    };

    private static List<string> Lines(Step step, string key) => Ps.SplitList(step.Get(key)).ToList();

    [Fact]
    public void CitrixLeftoversAreSortedByCause()
    {
        var analysis = LeftoverAnalysis.Analyze(CitrixReport(), "Citrix Workspace", "Citrix Systems");

        Assert.Equal(92, analysis.Total);
        Assert.Empty(analysis.Ignored.Items);
        Assert.Equal(
            [@"C:\Program Files\Citrix", @"C:\ProgramData\Citrix", @"C:\ProgramData\deviceTRUST", @"HKLM\SOFTWARE\Citrix", @"HKLM\SOFTWARE\WOW6432Node\Citrix"],
            analysis.Group(LeftoverGroupKind.LeftBehind)!.Items.Where(i => i.Kind != LeftoverItemKind.App).Select(i => i.Text));
        Assert.Equal(["Zoom VDI Plugin Management(64bit)", "Microsoft Teams VDI Citrix plugin"], analysis.StillInstalledApps);
        Assert.Equal(3, analysis.KeptApps.Count);
        Assert.Contains("Microsoft Windows Desktop Runtime 10.0.9 (x64)", analysis.KeptApps);

        // Zoom's files, service and task go with Zoom, and every Package Cache folder with a runtime.
        var zoom = analysis.Group(LeftoverGroupKind.LeftBehind)!.Items.First(i => i.Kind == LeftoverItemKind.App);
        Assert.Contains("ZoomVDIPluginManagement", zoom.Detail);
        Assert.Contains("and 3 more", zoom.Detail);
        var kept = analysis.Group(LeftoverGroupKind.Kept)!;
        Assert.Equal(3, kept.Items.Count);
        Assert.Contains(kept.Items, i => i.Detail.Contains(@"C:\Program Files\dotnet") && i.Detail.Contains("Package Cache"));
        Assert.False(kept.HasFix);

        Assert.StartsWith("Citrix Workspace leaves 5 things behind and 2 apps it installed are still installed.", analysis.Summary);
    }

    [Fact]
    public void CitrixCleanupLeavesTheVendorFoldersUntilTheyAreEmpty()
    {
        var analysis = LeftoverAnalysis.Analyze(CitrixReport(), "Citrix Workspace", "Citrix Systems");
        var fix = analysis.Group(LeftoverGroupKind.LeftBehind)!.Fix;
        var step = fix[^1];

        Assert.Equal("remove-leftovers", step.Type);
        Assert.True(step.ContinueOnError);
        Assert.Equal(
            [@"$envProgramFiles\Citrix\Citrix Workspace 26.10.0.31", @"$envProgramFiles\Citrix\ICA Client", @"$envProgramFiles\Citrix\Logs", @"$envProgramFiles\Citrix\Secure Access Endpoint Analysis", @"$envProgramData\deviceTRUST"],
            Lines(step, "Folders"));
        Assert.Equal([@"$envProgramFiles\Citrix\CitrixPluginInstallInfo.json", @"$envProgramFiles\Citrix\ClientInfo.json"], Lines(step, "Files"));
        Assert.Equal([@"$envProgramFiles\Citrix", @"$envProgramData\Citrix"], Lines(step, "EmptyFolders"));
        Assert.Contains(@"HKLM:\SOFTWARE\Citrix\ICA Client", Lines(step, "RegistryKeys"));
        Assert.Contains(@"HKLM:\SOFTWARE\WOW6432Node\Citrix\Install", Lines(step, "RegistryKeys"));
        Assert.Equal([@"HKLM:\SOFTWARE\Citrix", @"HKLM:\SOFTWARE\WOW6432Node\Citrix"], Lines(step, "EmptyKeys"));

        // Both plug-ins have a file in ICA Client, so they go before it does.
        var uninstalls = fix.SkipLast(1).ToList();
        Assert.Equal(2, uninstalls.Count);
        Assert.Null(analysis.Group(LeftoverGroupKind.StillInstalled));
        Assert.All(uninstalls, s => Assert.Equal("Exact", s.Get("NameMatch")));
        Assert.Equal("Zoom VDI Plugin Management(64bit)", uninstalls[0].Get("Name"));
    }

    [Fact]
    public void CitrixChecksAreRewrittenInPlainWords()
    {
        var report = CitrixReport();

        var leftovers = report.Checks.Single(c => c.Id == "uninstall-leftovers");
        Assert.Equal("warning", leftovers.Status);
        Assert.StartsWith("5 things are left behind and 2 apps the install added are still there.", leftovers.Detail);

        // Zoom and the Teams plug-in are real leftovers; the runtimes aren't.
        var apps = report.Checks.Single(c => c.Id == "uninstall-apps");
        Assert.Equal("warning", apps.Status);
        Assert.StartsWith("Still listed: Zoom VDI Plugin Management(64bit), Microsoft Teams VDI Citrix plugin.", apps.Detail);
        Assert.Contains("shared runtimes", apps.Detail);

        // Reading the rewritten checks again gives the same answer.
        var again = LeftoverAnalysis.Analyze(report, "Citrix Workspace", "Citrix Systems");
        Assert.Equal(2, again.StillInstalledApps.Count);
        Assert.Equal(5, again.LeftBehindCount);
    }

    [Fact]
    public void WindowsToolkitAndTestChangesAreIgnored()
    {
        var report = Report(
            @"C:\ProgramData\Logs\",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\PSAppDeployToolkit",
            "Service: CDPUserSvc_1a2b3",
            @"Scheduled task: \Microsoft\Windows\UpdateOrchestrator\Schedule Scan",
            @"C:\Program Files (x86)\Microsoft\EdgeCore\",
            @"C:\Users\WDAGUtilityAccount\AppData\Local\D3DSCache\",
            @"C:\Program Files\WindowsApps\Microsoft.WindowsAppRuntime.1.6_6000.0.0_x64__8wekyb3d8bbwe\",
            @"C:\ProgramData\Package Cache\.unverified\",
            @"C:\Users\WDAGUtilityAccount\AppData\Local\Contoso\",
            @"C:\Users\WDAGUtilityAccount\AppData\Local\Contoso\cache.db",
            @"HKEY_CURRENT_USER\Software\Contoso",
            @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Contoso Agent.lnk",
            @"C:\Users\WDAGUtilityAccount\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Contoso Tray.lnk",
            @"C:\ProgramData\Microsoft\Windows Defender\Scans\");

        var analysis = LeftoverAnalysis.Analyze(report, "Contoso Agent", "Contoso Ltd");

        Assert.Equal(9, analysis.Ignored.Items.Count);
        Assert.Contains(analysis.Ignored.Items, i => i.Detail == "PSAppDeployToolkit's own settings");
        var group = analysis.Group(LeftoverGroupKind.LeftBehind)!;
        Assert.Equal(4, group.Items.Count);
        Assert.Contains("every profile", group.Explanation);
        var step = Assert.Single(group.Fix);
        Assert.Equal([@"AppData\Local\Contoso\cache.db", @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Contoso Tray.lnk"], Lines(step, "ProfilePaths"));
        Assert.Equal([@"AppData\Local\Contoso"], Lines(step, "EmptyProfilePaths"));
        Assert.Empty(Lines(step, "UserKeys"));
        Assert.Equal([@"HKCU\Software\Contoso"], Lines(step, "ChildlessUserKeys"));
        Assert.Equal([@"$envCommonStartMenuPrograms\Contoso Agent.lnk"], Lines(step, "Files"));
        Assert.Empty(Lines(step, "Folders"));
    }

    [Fact]
    public void IntuneDiagnosticsToolkitLogsAreIgnoredAsToolkitLogs()
    {
        var report = Report(
            @"C:\ProgramData\Microsoft\IntuneManagementExtension\Logs\",
            @"C:\ProgramData\Microsoft\IntuneManagementExtension\Logs\Contoso_Agent_2.4.1_EN_01_PSAppDeployToolkit_Install.log");

        var analysis = LeftoverAnalysis.Analyze(report, "Contoso Agent", "Contoso Ltd");

        Assert.Equal(0, analysis.LeftBehindCount);
        Assert.Equal(2, analysis.Ignored.Items.Count);
        Assert.All(analysis.Ignored.Items, i => Assert.Equal("PSAppDeployToolkit's logs", i.Detail));
    }

    [Fact]
    public void FoldersThatManyAppsShareStayOutOfTheCleanup()
    {
        // The Citrix Workspace test found these. On a real PC, other apps have their notification icons and IDs in them.
        const string local = @"C:\Users\WDAGUtilityAccount\AppData\Local";
        var report = Report($@"{local}\ToastNotificationManagerCompat\", $@"{local}\ToastNotificationManagerCompat\Apps\", $@"{local}\Sentry\",
            $@"{local}\Sentry\0A1B2C\", $@"{local}\CtxUnleashClient\", $@"{local}\CtxUnleashClient\FeatureFlags.json");
        var project = new PackageProject();
        project.App.Name = "Citrix Workspace";
        project.App.Vendor = "Citrix Systems";

        var analysis = LeftoverAnalysis.Analyze(report, project.App.Name, project.App.Vendor);

        Assert.Equal(3, analysis.Ignored.Items.Count);
        Assert.All(analysis.Ignored.Items, i => Assert.Equal("Many apps keep their own files in here", i.Detail));
        var step = Assert.Single(analysis.Group(LeftoverGroupKind.LeftBehind)!.Fix);
        Assert.Equal([@"AppData\Local\CtxUnleashClient", @"AppData\Local\Sentry\0A1B2C"], Lines(step, "ProfilePaths"));

        analysis.ApplyLeftBehind(project);
        Assert.Equal([@"AppData\Local\CtxUnleashClient", @"AppData\Local\Sentry\0A1B2C"], RemovalPlan.For(project).Cleanup.ProfilePaths);
    }

    [Theory]
    [InlineData("ProfilePaths", @"AppData\Local\ToastNotificationManagerCompat", true)]
    [InlineData("ProfilePaths", @"AppData\Local\ToastNotificationManagerCompat\Apps\", true)]
    [InlineData("ProfilePaths", "AppData/Local/Sentry", true)]
    [InlineData("Folders", @"$envLocalAppData\Sentry", true)]
    [InlineData("ProfilePaths", @"AppData\Local\ToastNotificationManagerCompat\Apps\Citrix.Workspace.App", false)]
    [InlineData("ProfilePaths", @"AppData\Local\SentryOne", false)]
    [InlineData("EmptyProfilePaths", @"AppData\Local\Sentry", false)]
    public void ASavedCleanupThatDeletesAFolderManyAppsShareIsPointedOut(string field, string path, bool isShared)
    {
        var project = new PackageProject();
        project.App.Name = "Citrix Workspace";
        project.App.Vendor = "Citrix Systems";
        var step = new Step("remove-leftovers");
        step.Set(field, path);
        project.Uninstall.Post.Add(step);

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false).Where(i => i.Step == step && i.Message.Contains("many apps")).ToList();

        Assert.Equal(isShared ? 1 : 0, issues.Count);
        Assert.All(issues, i => Assert.Equal(IssueSeverity.Warning, i.Severity));
        Assert.All(issues, i => Assert.Contains(path, i.Message));
    }

    [Fact]
    public void NothingLeftBehindPasses()
    {
        var report = Report(@"C:\ProgramData\Logs\", "Service: OneSyncSvc_4f2a1");

        LeftoverAnalysis.Annotate(report);

        var check = report.Checks.Single();
        Assert.Equal("passed", check.Status);
        Assert.Equal("Uninstall leaves nothing behind", check.Title);
        Assert.Contains("2 changes Windows or the test made were ignored", check.Detail);
    }

    [Fact]
    public void RecordedAppsMatchPackageCacheAndInstallFolders()
    {
        var report = Report(
            @"C:\Program Files\Fabrikam Sync\",
            @"C:\Program Files\Fabrikam Sync\sync.exe",
            @"C:\ProgramData\Package Cache\{11111111-2222-3333-4444-555555555555}v4.2.0\",
            @"C:\ProgramData\Package Cache\{11111111-2222-3333-4444-555555555555}v4.2.0\FabrikamSync.msi",
            @"C:\Program Files\Contoso\",
            "Service: ContosoUpdater",
            @"Scheduled task: \Contoso\Update");
        report.Apps =
        [
            new TestApp { Key = "Contoso Agent", Name = "Contoso Agent", Version = "2.4.1", Publisher = "Contoso Ltd", Removed = true },
            new TestApp { Key = "{11111111-2222-3333-4444-555555555555}", Name = "Fabrikam Sync Client", Version = "4.2.0", Msi = true, InstallLocation = @"C:\Program Files\Fabrikam Sync\", Removed = false },
        ];

        var analysis = LeftoverAnalysis.Analyze(report, "Contoso Agent");

        Assert.Equal(["Fabrikam Sync Client"], analysis.StillInstalledApps);
        var still = analysis.Group(LeftoverGroupKind.StillInstalled)!;
        Assert.Contains("Package Cache", still.Items[0].Detail);
        Assert.Equal("MSI", still.Fix[0].Get("ApplicationType"));

        var step = Assert.Single(analysis.Group(LeftoverGroupKind.LeftBehind)!.Fix);
        Assert.Empty(Lines(step, "Folders"));
        Assert.Equal([@"$envProgramFiles\Contoso"], Lines(step, "EmptyFolders"));
        Assert.Equal(["ContosoUpdater"], Lines(step, "Services"));
        Assert.Equal([@"\Contoso\Update"], Lines(step, "Tasks"));
    }

    [Theory]
    [InlineData("Palo Alto Networks", "GlobalProtect", "Palo Alto Networks")]
    [InlineData("Palo Alto Networks", "GlobalProtect", "PaloAltoNetworks")]
    [InlineData("SAP SE", "SAP Business Client", "SAP")]
    [InlineData("SAP", "Business Client", "SAP")]
    [InlineData("HP Inc.", "HP Support Assistant", "HP")]
    [InlineData("", "HP Support Assistant", "HP")]
    [InlineData("Müller GmbH", "Zeichner", "Müller")]
    [InlineData("Яндекс", "Браузер", "Яндекс")]
    [InlineData("Foxit Software Inc.", "Foxit PDF Editor", "Foxit Software")]
    [InlineData("Contoso Ltd", "Agent", "Contoso")]
    public void AVendorsSharedFolderIsOnlyDeletedOnceItIsEmpty(string vendor, string app, string folder)
    {
        string[] shared = [$@"C:\Program Files (x86)\{folder}\", $@"C:\Users\WDAGUtilityAccount\AppData\Local\{folder}\", $@"HKEY_LOCAL_MACHINE\SOFTWARE\{folder}", $@"HKEY_CURRENT_USER\Software\{folder}"];
        foreach (var inside in new[] { @"\Tool 7", null })
        {
            var report = Report([.. shared, .. inside is null ? [] : shared.Select(s => s.TrimEnd('\\') + inside + (s.EndsWith('\\') ? "\\" : string.Empty))]);

            var step = Assert.Single(LeftoverAnalysis.Analyze(report, app, vendor).Group(LeftoverGroupKind.LeftBehind)!.Fix);

            // Everything else the vendor makes can be in these folders on a real PC, whatever the sandbox had in them.
            Assert.Equal([$@"$envProgramFilesX86\{folder}"], Lines(step, "EmptyFolders"));
            Assert.Equal([$@"AppData\Local\{folder}"], Lines(step, "EmptyProfilePaths"));

            // A key without others in it goes with its values, unless a real PC has other keys there.
            Assert.Equal([$@"HKLM:\SOFTWARE\{folder}"], Lines(step, inside is null ? "ChildlessKeys" : "EmptyKeys"));
            Assert.Equal([$@"HKCU\Software\{folder}"], Lines(step, inside is null ? "ChildlessUserKeys" : "EmptyUserKeys"));
            Assert.Equal(inside is null ? [] : [$@"$envProgramFilesX86\{folder}{inside}"], Lines(step, "Folders"));
            Assert.Equal(inside is null ? [] : [$@"AppData\Local\{folder}{inside}"], Lines(step, "ProfilePaths"));
            Assert.Equal(inside is null ? [] : [$@"HKLM:\SOFTWARE\{folder}{inside}"], Lines(step, "RegistryKeys"));
            Assert.Equal(inside is null ? [] : [$@"HKCU\Software\{folder}{inside}"], Lines(step, "UserKeys"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OtherAppsInAVendorsFoldersSurviveTheCleanup(bool isRemediation)
    {
        // Two people had the app. One of them also has another one from the same vendor.
        using var work = TestPaths.Temp();
        string Profile(string name) => Path.Combine(work, name);
        foreach (var name in new[] { "Alex", "Sam" })
        {
            Directory.CreateDirectory(Path.Combine(Profile(name), "AppData", "Local", "Palo Alto Networks", "GlobalProtect"));
        }

        var other = Path.Combine(Profile("Sam"), "AppData", "Local", "Palo Alto Networks", "Cortex");
        Directory.CreateDirectory(other);
        var project = new PackageProject();
        project.App.Name = "GlobalProtect";
        project.App.Vendor = "Palo Alto Networks";
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "GlobalProtect" });
        LeftoverAnalysis.Analyze(Report(@"C:\Users\WDAGUtilityAccount\AppData\Local\Palo Alto Networks\", @"C:\Users\WDAGUtilityAccount\AppData\Local\Palo Alto Networks\GlobalProtect\",
            @"HKEY_CURRENT_USER\Software\Palo Alto Networks", @"HKEY_CURRENT_USER\Software\Palo Alto Networks\GlobalProtect"), project.App.Name, project.App.Vendor).ApplyLeftBehind(project);

        var remediation = RemovalRemediation.RemediationScript(project, RemovalPlan.For(project));
        using var ps = isRemediation ? RemovalRemediationTests.Shell(remediation) : System.Management.Automation.PowerShell.Create();
        var lists = remediation.Split("\r\n").Where(l => l.StartsWith("$profileLeftovers =") || l.StartsWith("$userKeyLeftovers =") || l.StartsWith("$sharedProfileFolders =") || l.StartsWith("$sharedUserKeys =")).ToList();
        Assert.Equal(4, lists.Count);
        var run = isRemediation
            ? string.Join("\n", lists) + "\n" + """
                $cleanupProblems = [System.Collections.Generic.List[string]]::new()
                function Get-ChildItem { Microsoft.PowerShell.Management\Get-ChildItem @args }
                function Remove-Item { Microsoft.PowerShell.Management\Remove-Item @args }
                $removed = @($profiles | ForEach-Object { $hive = $_; Remove-ProfileLeftover -Hive ([pscustomobject]@{ ProfilePath = $hive; Root = "Reg:\$([System.IO.Path]::GetFileName($hive))" }) })
                if ($cleanupProblems.Count) { throw "$cleanupProblems" }
                """
            : """
                function Get-ADTUserProfiles { $profiles | ForEach-Object { [pscustomobject]@{ ProfilePath = $_ } } }
                function Remove-ADTFile($LiteralPath, [switch]$Recurse) { Remove-Item -LiteralPath $LiteralPath -Recurse:$Recurse }
                function Remove-ADTFolder($LiteralPath) { Remove-Item -LiteralPath $LiteralPath -Recurse }
                function Invoke-ADTAllUsersRegistryAction([scriptblock]$ScriptBlock) { 'Alex', 'Sam' | ForEach-Object { [pscustomobject]@{ SID = $_ } } | ForEach-Object $ScriptBlock }
                function Convert-ADTRegistryPath($Key, $SID) { "Reg:\$SID\$($Key.Substring(5))" }
                function Remove-ADTRegistryKey($LiteralPath, $SID, [switch]$Recurse) { Remove-Key (Convert-ADTRegistryPath -Key $LiteralPath -SID $SID) }
                """ + "\n" + string.Join("\n", StepEmitter.Emit(Assert.Single(project.Uninstall.Post)).Where(l => !l.Contains("Write-ADTLogEntry")).Select(l => l == "catch" ? "catch { throw }\nif ($false)" : l));
        ps.AddScript($$"""
            $ErrorActionPreference = 'Stop'
            $profiles = '{{Profile("Alex")}}', '{{Profile("Sam")}}'
            $keys = [System.Collections.Generic.List[string]]@('Reg:\Alex\Software\Palo Alto Networks', 'Reg:\Alex\Software\Palo Alto Networks\GlobalProtect',
                'Reg:\Sam\Software\Palo Alto Networks', 'Reg:\Sam\Software\Palo Alto Networks\GlobalProtect', 'Reg:\Sam\Software\Palo Alto Networks\Cortex')
            function Remove-Key($Path) { $null = $keys.RemoveAll([Predicate[string]]{ param($k) $k -eq $Path -or $k.StartsWith("$Path\") }) }
            function Test-Path([Parameter(Position = 0)]$LiteralPath, $PathType) {
                if ($LiteralPath -like 'Reg:*') { return $keys.Contains($LiteralPath) }
                Microsoft.PowerShell.Management\Test-Path @PSBoundParameters
            }
            function Get-Item($LiteralPath) {
                if ($LiteralPath -notlike 'Reg:*') { return Microsoft.PowerShell.Management\Get-Item -LiteralPath $LiteralPath -Force }
                if ($keys.Contains($LiteralPath)) { $open.Add($LiteralPath); [OpenKey]::new($LiteralPath, @($keys | Where-Object { $_.StartsWith("$LiteralPath\") }).Count, $open) }
            }
            class OpenKey : System.IDisposable
            {
                [string]$Path; [int]$SubKeyCount; [int]$ValueCount = 0; hidden [System.Collections.Generic.List[string]]$Open
                OpenKey([string]$path, [int]$count, [System.Collections.Generic.List[string]]$open) { $this.Path = $path; $this.SubKeyCount = $count; $this.Open = $open }
                [void] Close() { $null = $this.Open.Remove($this.Path) }
                [void] Dispose() { $this.Close() }
            }
            $open = [System.Collections.Generic.List[string]]::new()
            """ + "\n" + (isRemediation ? "$realRemoveLeftover = ${function:Remove-Leftover}\nfunction Remove-Leftover($Path) { if ($Path -like 'Reg:*') { Remove-Key $Path } else { & $realRemoveLeftover -Path $Path } }\n" : string.Empty) + run + "\n$keys\n\"open: $($open.Count)\"");
        var keys = ps.Invoke<string>();

        // The registry of someone who isn't signed in can't be unloaded while a key in it is open.
        Assert.Empty(ps.Streams.Error);
        Assert.Equal([@"Reg:\Sam\Software\Palo Alto Networks", @"Reg:\Sam\Software\Palo Alto Networks\Cortex", "open: 0"], keys);
        Assert.True(Directory.Exists(other));
        Assert.False(Directory.Exists(Path.Combine(other, "..", "GlobalProtect")));
        Assert.True(Directory.Exists(Path.Combine(Profile("Alex"), "AppData", "Local")));
        Assert.False(Directory.Exists(Path.Combine(Profile("Alex"), "AppData", "Local", "Palo Alto Networks")));
    }

    [Fact]
    public void TheAppsOwnFolderIsStillDeletedWithEverythingInIt()
    {
        var report = Report(@"C:\Program Files\Zoom Workplace\", @"C:\Program Files\Fabrikam Notes\", @"C:\Program Files\Fabrikam Notes\Data\");

        Assert.Equal([@"$envProgramFiles\Fabrikam Notes", @"$envProgramFiles\Zoom Workplace"],
            Lines(Assert.Single(LeftoverAnalysis.Analyze(report, "Zoom Workplace", "Zoom Video Communications, Inc.").Group(LeftoverGroupKind.LeftBehind)!.Fix), "Folders"));
    }

    [Fact]
    public void AnAppCalledLikeItsVendorKeepsAFolderOfItsOwn()
    {
        // Notepad++ by Notepad++ Team: nobody else uses a folder with exactly that name.
        var report = Report(@"C:\Users\WDAGUtilityAccount\AppData\Roaming\Notepad++\", @"C:\Users\WDAGUtilityAccount\AppData\Roaming\Notepad++\config.xml", @"C:\Program Files\Notepad++\", @"C:\Program Files\Notepad++\plugins\");
        var step = Assert.Single(LeftoverAnalysis.Analyze(report, "Notepad++", "Notepad++ Team").Group(LeftoverGroupKind.LeftBehind)!.Fix);
        Assert.Equal([@"AppData\Roaming\Notepad++"], Lines(step, "ProfilePaths"));
        Assert.Equal([@"$envProgramFiles\Notepad++"], Lines(step, "Folders"));

        // The people behind one app don't have others in its folder.
        foreach (var (app, vendor) in new[] { ("Audacity", "Audacity Team"), ("GIMP", "The GIMP Team"), ("Wireshark", "The Wireshark developer community") })
        {
            step = Assert.Single(LeftoverAnalysis.Analyze(Report([$@"C:\Program Files\{app}\"]), app, vendor).Group(LeftoverGroupKind.LeftBehind)!.Fix);
            Assert.Equal([$@"$envProgramFiles\{app}"], Lines(step, "Folders"));
        }

        // F-Secure and Check Point make other apps too.
        foreach (var (app, vendor) in new[] { ("F-Secure", "F-Secure Corporation"), ("Check Point", "Check Point Software Technologies"), ("Yahoo!", "Yahoo! Inc.") })
        {
            foreach (var inside in new[] { @"\Total\", @"\" })
            {
                step = Assert.Single(LeftoverAnalysis.Analyze(Report([$@"C:\Program Files\{app}\", $@"C:\Program Files\{app}{inside}"]), app, vendor).Group(LeftoverGroupKind.LeftBehind)!.Fix);
                Assert.Equal([$@"$envProgramFiles\{app}"], Lines(step, "EmptyFolders"));
                Assert.DoesNotContain($@"$envProgramFiles\{app}", Lines(step, "Folders"));
            }
        }

        // Zoom by Zoom can hold Zoom Rooms too.
        report = Report(@"C:\Program Files\Zoom\", @"C:\Program Files\Zoom\bin\");
        step = Assert.Single(LeftoverAnalysis.Analyze(report, "Zoom", "Zoom Video Communications, Inc.").Group(LeftoverGroupKind.LeftBehind)!.Fix);
        Assert.Equal([@"$envProgramFiles\Zoom\bin"], Lines(step, "Folders"));
        Assert.Equal([@"$envProgramFiles\Zoom"], Lines(step, "EmptyFolders"));
    }

    [Fact]
    public void DollarSignsInUninstallArgumentsReachTheRemediationAsText()
    {
        var project = new PackageProject();
        project.App.Name = "Pay$lip";
        project.App.Vendor = "Contoso";
        project.Uninstall.Main.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = "Pay`$lip", ["NameMatch"] = "Exact", ["ArgumentList"] = "/S /A=Pa`$sword", ["AdditionalArgumentList"] = "/B=Pa`$sword",
        }));

        var script = RemovalRemediation.RemediationScript(project, RemovalPlan.For(project));

        Assert.Contains("Arguments = '/S /A=Pa$sword'; AdditionalArguments = '/B=Pa$sword'", script);
        Assert.Contains(@"Pay\$lip", script);
        Assert.DoesNotContain("`$lip", script);
    }

    [Fact]
    public void DollarSignsInLeftoverNamesStayAsTheyAre()
    {
        var report = Report("Service: MSSQL$CONTOSO", @"C:\Program Files\Tool $data\", @"HKEY_LOCAL_MACHINE\SOFTWARE\Tool\MSSQL$CONTOSO");
        var project = new PackageProject();
        project.App.Name = "Tool";
        LeftoverAnalysis.Analyze(report, "Tool", "Contoso").ApplyLeftBehind(project);

        var script = string.Join("\n", StepEmitter.Emit(Assert.Single(project.Uninstall.Post)));

        Assert.Contains("Get-Service -Name 'MSSQL$CONTOSO'", script);
        Assert.Contains("\"$envProgramFiles\\Tool `$data\"", script);
        Assert.Contains(@"'HKLM:\SOFTWARE\Tool\MSSQL$CONTOSO'", script);
        var plan = RemovalPlan.For(project);
        Assert.Equal(["MSSQL$CONTOSO"], plan.Cleanup.Services);
        Assert.Equal([@"HKLM:\SOFTWARE\Tool\MSSQL$CONTOSO"], plan.Cleanup.RegistryKeys);
        Assert.Contains("\"$envProgramFiles\\Tool `$data\"", RemovalRemediation.RemediationScript(project, plan));
    }

    [Fact]
    public void ACleanupThatDeletesTheVendorsFolderIsPointedOut()
    {
        var project = new PackageProject();
        project.App.Name = "GlobalProtect";
        project.App.Vendor = "Palo Alto Networks";
        var step = new Step("remove-leftovers");
        step.Set("Folders", "$envProgramFiles\\Palo Alto Networks\\GlobalProtect\n$envProgramFiles\\Palo Alto Networks");
        project.Uninstall.Post.Add(step);

        var issue = Assert.Single(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Step == step);
        Assert.Equal(IssueSeverity.Warning, issue.Severity);
        Assert.Contains(@"$envProgramFiles\Palo Alto Networks, where other apps", issue.Message);

        step.Set("Folders", "$envProgramFiles\\Palo Alto Networks\\GlobalProtect");
        step.Set("EmptyFolders", "$envProgramFiles\\Palo Alto Networks");
        Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Step == step);
    }

    [Fact]
    public void CleanupStepWritesValidToolkitCode()
    {
        var step = StepCatalog.Create("remove-leftovers", new Dictionary<string, string>
        {
            ["Folders"] = "$envProgramFiles\\Contoso\\Agent\nC:\\ProgramData\\Contoso",
            ["Files"] = "$envCommonDesktop\\Contoso.lnk",
            ["RegistryKeys"] = "HKLM\\SOFTWARE\\Contoso\\Agent\nHKEY_LOCAL_MACHINE\\SOFTWARE\\WOW6432Node\\Contoso",
            ["ProfilePaths"] = "AppData\\Roaming\\Contoso\nDesktop\\Contoso.lnk",
            ["UserKeys"] = "HKCU\\Software\\Contoso",
            ["EmptyFolders"] = "$envProgramFiles\\Contoso",
            ["EmptyKeys"] = "HKLM:\\SOFTWARE\\Contoso",
            ["EmptyProfilePaths"] = "AppData\\Local\\Contoso",
            ["EmptyUserKeys"] = "HKCU\\Software\\Contoso",
            ["Services"] = "ContosoUpdater",
            ["Tasks"] = "\\Contoso\\Update\nContosoLogon",
        });
        step.ContinueOnError = true;

        var script = string.Join("\n", StepEmitter.Emit(step));

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Empty(ScriptAnalyzer.Analyze(script));
        Assert.Contains("Clean up leftovers: 2 folders, 1 file, 2 registry keys, 1 service, 2 scheduled tasks and 3 items in each user's profile", script);
        Assert.Contains("'HKLM:\\SOFTWARE\\WOW6432Node\\Contoso'", script);
        Assert.Contains("Get-ScheduledTask -TaskPath ([System.Management.Automation.WildcardPattern]::Escape('\\Contoso\\')) -TaskName ([System.Management.Automation.WildcardPattern]::Escape('Update'))", script);
        Assert.Contains("Get-ScheduledTask -TaskPath ([System.Management.Automation.WildcardPattern]::Escape('\\')) -TaskName ([System.Management.Automation.WildcardPattern]::Escape('ContosoLogon'))", script);
        Assert.Contains("foreach ($userProfile in Get-ADTUserProfiles)", script);
        Assert.Contains("Remove-ADTRegistryKey -LiteralPath $leftover -SID $_.SID -Recurse", script);
        Assert.Contains("\"$envProgramFiles\\Contoso\\Agent\"", script);

        // The whole package script still checks out with the step in Post-Uninstall.
        var project = new PackageProject();
        project.App.Name = "Contoso Agent";
        project.Uninstall.Post.Add(step);
        var full = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.Analyze(full));
    }

    [Fact]
    public void FixesAreAddedOnceWithUninstallsFirst()
    {
        var report = WithApps([@"C:\Program Files\Contoso Agent\"],
            new TestApp { Key = "{2B3C4D5E-6F7A-4B8C-9D0E-1F2A3B4C5D6E}", Name = "Fabrikam Viewer", Msi = true, Removed = false },
            new TestApp { Key = "Notes", Name = "Fabrikam Notes", Msi = false, Removed = false });
        var analysis = LeftoverAnalysis.Analyze(report, "Contoso Agent", "Contoso Ltd");
        var project = new PackageProject();
        var cleanup = analysis.Group(LeftoverGroupKind.LeftBehind)!;
        var others = analysis.Group(LeftoverGroupKind.StillInstalled)!;

        Assert.Equal(1, LeftoverAnalysis.Apply(cleanup, project));
        Assert.True(LeftoverAnalysis.IsApplied(cleanup, project));
        Assert.False(LeftoverAnalysis.IsApplied(others, project));
        Assert.Equal(2, LeftoverAnalysis.Apply(others, project));
        Assert.Equal(0, LeftoverAnalysis.Apply(others, project));
        Assert.Equal(0, LeftoverAnalysis.Apply(cleanup, project));

        Assert.Equal(["uninstall-app", "uninstall-app", "remove-leftovers"], project.Uninstall.Post.Select(s => s.Type));
        Assert.All(project.Uninstall.Post.Where(s => s.Type == "uninstall-app"), s => Assert.Equal(s.Get("ApplicationType") != "MSI", s.GetBool("WaitUntilRemoved")));
        Assert.Empty(ScriptAnalyzer.Analyze(ScriptGenerator.Generate(project)));
    }

    [Fact]
    public void PlugInsAreUninstalledWithTheCleanupThatDeletesTheirFiles()
    {
        var analysis = LeftoverAnalysis.Analyze(CitrixReport(), "Citrix Workspace", "Citrix Systems");
        var group = analysis.Group(LeftoverGroupKind.LeftBehind)!;
        var project = new PackageProject();

        // 16 folders, files and keys, and 2 plug-ins.
        Assert.Equal(18, analysis.ApplyLeftBehind(project));

        Assert.Equal(["uninstall-app", "uninstall-app", "remove-leftovers"], project.Uninstall.Post.Select(s => s.Type));
        Assert.Contains(@"$envProgramData\deviceTRUST", Lines(project.Uninstall.Post[2], "Folders"));
        Assert.All(project.Uninstall.Post.Take(2), s => Assert.EndsWith("Keep it with the cleanup, which can delete files it needs.", s.Note));
        Assert.True(LeftoverAnalysis.IsApplied(group, project));
        Assert.Equal(0, analysis.ApplyLeftBehind(project));
        Assert.Empty(ScriptAnalyzer.Analyze(ScriptGenerator.Generate(project)));

        // One button adds both, and says so.
        var byHand = new PackageProject();
        Assert.Equal(3, LeftoverAnalysis.Apply(group, byHand));
        Assert.Equal(project.Uninstall.Post.Select(s => s.Get("Name")), byHand.Uninstall.Post.Select(s => s.Get("Name")));
        Assert.Contains("Zoom VDI Plugin Management(64bit) and Microsoft Teams VDI Citrix plugin are still installed", group.Explanation);
        Assert.StartsWith("Adds steps that uninstall Zoom VDI Plugin Management(64bit) and Microsoft Teams VDI Citrix plugin and one Clean up leftovers step", group.FixDescription);

        // Without the plug-ins' step, the cleanup doesn't count as added.
        byHand.Uninstall.Post.RemoveAt(0);
        Assert.False(LeftoverAnalysis.IsApplied(group, byHand));
    }

    [Fact]
    public void OtherAppsTheInstallAddedStayAChoice()
    {
        // Its records say it has nothing in the folders that the cleanup deletes.
        var report = WithApps([@"C:\Program Files\Contoso Agent\"],
            new TestApp { Key = "{2B3C4D5E-6F7A-4B8C-9D0E-1F2A3B4C5D6E}", Name = "Fabrikam Viewer", Msi = true, Removed = false, Folders = [@"C:\Program Files\Fabrikam Viewer", @"C:\Program Files\Contoso Agent 2"] });
        var analysis = LeftoverAnalysis.Analyze(report, "Contoso Agent", "Contoso Ltd");
        var project = new PackageProject();

        Assert.Equal(1, analysis.ApplyLeftBehind(project));

        Assert.Equal("remove-leftovers", Assert.Single(project.Uninstall.Post).Type);
        Assert.Equal("Fabrikam Viewer", Assert.Single(analysis.Group(LeftoverGroupKind.StillInstalled)!.Items).Text);
        Assert.DoesNotContain("Fabrikam", analysis.Group(LeftoverGroupKind.LeftBehind)!.Explanation);

        // A plug-in with nothing to lose isn't uninstalled because of a shortcut.
        analysis = LeftoverAnalysis.Analyze(WithApps([@"C:\Users\Public\Desktop\Contoso Agent.lnk"], new TestApp { Name = "Fabrikam Plug-in", Removed = false }), "Contoso Agent", "Contoso Ltd");
        Assert.NotNull(analysis.Group(LeftoverGroupKind.StillInstalled));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Contoso\Agent\Bin", "")]
    [InlineData(@"C:\Program Files\Contoso", "")]
    [InlineData("", @"C:\Program Files\Contoso\Agent\")]
    public void AnAppWithFilesInTheAppsFoldersIsUninstalledWhateverItsName(string folder, string location)
    {
        var report = WithApps([@"C:\Program Files\Contoso\", @"C:\Program Files\Contoso\Agent\", @"C:\Program Files\Contoso\shared.dll"],
            new TestApp { Key = "{2B3C4D5E-6F7A-4B8C-9D0E-1F2A3B4C5D6E}", Name = "Fabrikam Viewer", Msi = true, Removed = false, InstallLocation = location, Folders = folder.Length > 0 ? [folder] : [] },
            new TestApp { Key = "Agent", Name = "Contoso Agent", Msi = false, Removed = true, InstallLocation = @"C:\Program Files\Contoso\Agent" });

        var analysis = LeftoverAnalysis.Analyze(report, "Contoso Agent", "Contoso Ltd");

        var group = analysis.Group(LeftoverGroupKind.LeftBehind)!;
        Assert.Equal(["uninstall-app", "remove-leftovers"], group.Fix.Select(s => s.Type));
        Assert.Contains("Fabrikam Viewer is still installed, and the cleanup can delete files it needs, so it's uninstalled first.", group.Explanation);
        Assert.Equal("Fabrikam Viewer", group.Items[^1].Text);
        Assert.Null(analysis.Group(LeftoverGroupKind.StillInstalled));

        // The app isn't something left behind, so it's counted once.
        Assert.Equal(1, analysis.LeftBehindCount);
        Assert.StartsWith("Contoso Agent leaves 1 thing behind and 1 app it installed is still installed.", analysis.Summary);
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"C:\Program Files\Contoso\Updater\")]
    public void AnotherAppsOwnFolderInTheVendorsStaysWithThatApp(string location)
    {
        var report = WithApps([@"C:\Program Files\Contoso\", @"C:\Program Files\Contoso\Agent\", @"C:\Program Files\Contoso\Updater\",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Contoso", @"HKEY_LOCAL_MACHINE\SOFTWARE\Contoso\Updater"],
            new TestApp { Key = "Agent", Name = "Contoso Agent", Msi = false, Removed = true },
            new TestApp { Key = "{2B3C4D5E-6F7A-4B8C-9D0E-1F2A3B4C5D6E}", Name = "Contoso Agent Updater", Msi = true, Removed = false, InstallLocation = location, Folders = [@"C:\Program Files\Contoso\Updater"] });

        var analysis = LeftoverAnalysis.Analyze(report, "Contoso Agent", "Contoso Ltd");

        var step = Assert.Single(analysis.Group(LeftoverGroupKind.LeftBehind)!.Fix);
        Assert.Equal([@"$envProgramFiles\Contoso\Agent"], Lines(step, "Folders"));
        Assert.Equal([@"$envProgramFiles\Contoso"], Lines(step, "EmptyFolders"));
        Assert.Empty(Lines(step, "RegistryKeys"));
        var updater = Assert.Single(analysis.Group(LeftoverGroupKind.StillInstalled)!.Items);
        Assert.Contains(@"C:\Program Files\Contoso\Updater", updater.Detail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFolderGoesWithTheRightOneOfTwoAppsFromOneCompany(bool hasRecords)
    {
        var report = WithApps([@"C:\Program Files\Contoso\", @"C:\Program Files\Contoso\Agent\", @"C:\Program Files\Fabrikam Viewer\"],
            new TestApp { Key = "{1B2C3D4E-5F6A-4B7C-8D9E-0F1A2B3C4D5E}", Name = "Fabrikam Meetings plug-in", Msi = true, Removed = false, Folders = hasRecords ? [@"C:\Program Files\Contoso\Agent"] : [] },
            new TestApp { Key = "{2C3D4E5F-6A7B-4C8D-9E0F-1A2B3C4D5E6F}", Name = "Fabrikam Viewer", Msi = true, Removed = false, Folders = hasRecords ? [@"C:\Program Files\Fabrikam Viewer"] : [] });

        var analysis = LeftoverAnalysis.Analyze(report, "Contoso Agent", "Contoso Ltd");

        var plugIn = analysis.Group(LeftoverGroupKind.LeftBehind)!.Items[^1];
        Assert.Equal(("Fabrikam Meetings plug-in", hasRecords ? @"Still in Installed apps, with files in C:\Program Files\Contoso\Agent" : "Still in Installed apps"), (plugIn.Text, plugIn.Detail));
        var viewer = Assert.Single(analysis.Group(LeftoverGroupKind.StillInstalled)!.Items);
        Assert.Equal(("Fabrikam Viewer", @"Still in Installed apps, with C:\Program Files\Fabrikam Viewer"), (viewer.Text, viewer.Detail));
    }

    [Fact]
    public void ALaterTestAddsThePlugInToACleanupThatAnEarlierOneMade()
    {
        // The cleanup already deleted the folder, so only the plug-in's entry is left.
        var project = new PackageProject();
        project.Uninstall.Post.Add(new Step("remove-leftovers", new Dictionary<string, string> { ["Folders"] = @"$envProgramFiles\Citrix\ICA Client" }));
        var teams = new TestApp { Key = "{986E7997-F252-4ADF-B165-BEDF80604CA2}", Name = "Microsoft Teams VDI Citrix plugin", Msi = true, Removed = false, Folders = [@"C:\Program Files\Citrix\ICA Client"] };
        var analysis = LeftoverAnalysis.Analyze(WithApps([], teams), "Citrix Workspace", "Citrix Systems");

        Assert.Equal(1, analysis.ApplyLeftBehind(project));
        Assert.Equal(["uninstall-app", "remove-leftovers"], project.Uninstall.Post.Select(s => s.Type));
        Assert.Equal(0, analysis.ApplyLeftBehind(project));

        // Turning that step off is a choice too.
        project.Uninstall.Post[0].Enabled = false;
        Assert.Equal(0, analysis.ApplyLeftBehind(project));
    }

    [Fact]
    public void PlugInsThatOtherInstallsOfTheAppAddAreOfferedWithTheCleanup()
    {
        // The package turns Zoom's plug-in off, so its test never sees it. Citrix Workspace adds it by default.
        var project = new PackageProject();
        project.App.Name = "Citrix Workspace";
        project.App.Vendor = "Citrix Systems";
        project.Uninstall.Main.Add(new Step("uninstall-app", new Dictionary<string, string> { ["Name"] = "Citrix Workspace", ["ApplicationType"] = "EXE" }));
        project.Uninstall.Post.Add(new Step("uninstall-app", new Dictionary<string, string> { ["Name"] = "Microsoft Teams VDI Citrix plugin", ["NameMatch"] = "Exact", ["ApplicationType"] = "MSI" }));
        var cleanup = new Step("remove-leftovers", new Dictionary<string, string> { ["Folders"] = @"$envProgramFiles\Citrix\ICA Client" });
        project.Uninstall.Post.Add(cleanup);
        List<ValidationIssue> Issues() => ProjectValidator.Validate(project, checkFilesOnDisk: false).Where(i => i.Fix?.Label == "Uninstall it first").ToList();

        var issue = Assert.Single(Issues());
        Assert.Same(cleanup, issue.Step);
        Assert.Contains("the cleanup deletes files that Zoom VDI Plugin Management(64bit) needs. Some installs of Citrix Workspace add it, so uninstall it first. Azure Virtual Desktop can use it too", issue.Message);
        issue.Fix!.Apply(project, issue.Step);

        Assert.Empty(Issues());
        Assert.Equal(["Microsoft Teams VDI Citrix plugin", "Zoom VDI Plugin Management(64bit)", ""], project.Uninstall.Post.Select(s => s.Get("Name")));
        Assert.Empty(ScriptAnalyzer.Analyze(ScriptGenerator.Generate(project)));

        // The removal remediation looks for each plug-in with its own publisher.
        project.Intune.RemovalScope = RemovalScope.Everywhere;
        foreach (var (name, publisher) in new[] { ("Zoom VDI Plugin Management(64bit)", "Zoom Communications, Inc."), ("Microsoft Teams VDI Citrix plugin", "Microsoft"), ("Citrix Workspace 2610 (x64)", "Citrix Systems, Inc.") })
        {
            var rule = Assert.Single(RemovalPlan.For(project).Names, r => System.Text.RegularExpressions.Regex.IsMatch(name, r.Pattern));
            Assert.Matches(rule.Publisher, publisher);
            Assert.DoesNotMatch(rule.Publisher, "Fabrikam");
        }

        // Turning the step off is a choice, and the remediation follows it.
        project.Uninstall.Post[1].Enabled = false;
        Assert.Empty(Issues());
        Assert.DoesNotContain(RemovalPlan.For(project).Names, r => r.Label.Contains("Zoom"));

        // Without a cleanup in Program Files, the plug-in keeps working.
        project.Uninstall.Post.RemoveAt(1);
        Assert.Single(Issues());
        cleanup.Set("Folders", @"$envProgramData\Citrix\Receiver");
        Assert.Empty(Issues());
    }

    [Fact]
    public void EveryKnownPlugInHasANameAndAPublisher()
    {
        var plugIns = KnownInstallers.All.SelectMany(k => k.PlugIns).ToList();

        Assert.NotEmpty(plugIns);
        Assert.All(plugIns, p => Assert.True(p.Name.Length > 0 && p.Publishers.Length > 0, p.Name));
    }

    private static TestReport WithApps(string[] leftovers, params TestApp[] apps)
    {
        var report = Report(leftovers);
        report.Apps = [.. apps];
        return report;
    }

    [Fact]
    public void TheSandboxTestReadsWhichFoldersAnMsiAppHasFilesIn()
    {
        // The layout of Windows Installer's records, under a key of the test's own.
        const string code = "{986E7997-F252-4ADF-B165-BEDF80604CA2}";
        const string packed = "7997E689252FFDA41B56EBFD0806C42A";
        var root = $@"Software\Packwright.Tests\{Guid.NewGuid():N}";
        try
        {
            void Component(string user, string id, string product, string file)
            {
                using var key = Registry.CurrentUser.CreateSubKey($@"{root}\{user}\Components\{id}");
                key.SetValue(product, file);
            }

            Component("S-1-5-18", "1", packed, @"C:\Program Files\Citrix\ICA Client\MsTeamsPluginCitrix.dll");
            Component("S-1-5-18", "2", packed, @"C?\Program Files\Citrix\ICA Client\shared.dll");
            Component("S-1-5-18", "3", packed, @"22:\SOFTWARE\Citrix\ICA Client\Engine\");
            Component("S-1-5-18", "4", "00000000000000000000000000000000", @"C:\Program Files\Fabrikam\notes.exe");
            Component("S-1-5-21-1", "5", packed, @"C:\ProgramData\Citrix\Teams\");
            Registry.CurrentUser.CreateSubKey($@"{root}\S-1-5-21-2").Dispose();

            var ast = Parser.ParseInput(SandboxConfig.RunnerScript, out _, out var errors);
            Assert.Empty(errors);
            var functions = string.Join("\n", ast.EndBlock.Statements.OfType<FunctionDefinitionAst>().Where(f => f.Name is "Get-AppFolders" or "Add-AppFolders").Select(f => f.Extent.Text));
            var redirected = functions.Replace("'LocalMachine'", "'CurrentUser'").Replace(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData", root);
            Assert.NotEqual(functions, redirected);
            using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
            ps.AddScript(redirected + "\n" + $$"""
                $ErrorActionPreference = 'Stop'
                function App($Key, $Msi, $Removed) { [pscustomobject]@{ key = $Key; msi = $Msi; removed = $Removed; folders = @() } }
                $report = @{ apps = @((App '{{code}}' $true $false), (App '{{code}}' $true $true), (App 'Contoso Agent' $false $false), (App 'not a code' $true $false)) }
                Add-AppFolders
                $report.apps | ForEach-Object { $_.folders -join '|' }
                """);
            var output = ps.Invoke<string>();

            Assert.Empty(ps.Streams.Error);
            Assert.Equal([@"C:\Program Files\Citrix\ICA Client|C:\ProgramData\Citrix\Teams", "", "", ""], output);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
        }

        Assert.Contains("Add-AppFolders", UpgradeRunner.Script);
    }

    [Fact]
    public void ALaterTestAddsOnlyNewLeftoversToTheSameCleanup()
    {
        var project = new PackageProject();
        Assert.True(LeftoverAnalysis.Analyze(Report(@"C:\ProgramData\Contoso", @"C:\ProgramData\Contoso\agent.log"), "Contoso Agent", "Contoso").ApplyLeftBehind(project) > 0);

        var added = LeftoverAnalysis.Analyze(Report(@"C:\ProgramData\Contoso", @"HKEY_LOCAL_MACHINE\SOFTWARE\Contoso"), "Contoso Agent", "Contoso").ApplyLeftBehind(project);

        var cleanup = Assert.Single(project.Uninstall.Post);
        Assert.True(added > 0);
        Assert.Equal([@"$envProgramData\Contoso\agent.log"], Lines(cleanup, "Files"));
        Assert.Equal([@"$envProgramData\Contoso"], Lines(cleanup, "EmptyFolders"));
        Assert.Equal([@"HKLM:\SOFTWARE\Contoso"], Lines(cleanup, "ChildlessKeys"));
    }

    [Fact]
    public void ACleanupSomeoneTurnedOffStaysOff()
    {
        var project = new PackageProject();
        project.Uninstall.Post.Add(new Step("remove-leftovers") { Enabled = false });

        Assert.Equal(0, LeftoverAnalysis.Analyze(CitrixReport(), "Citrix Workspace", "Citrix Systems").ApplyLeftBehind(project));
        Assert.Single(project.Uninstall.Post);
    }

    [Fact]
    public void SandboxTestRecordsAppsAndMarksFolders()
    {
        var runner = SandboxConfig.RunnerScript;

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(runner));
        Assert.Contains("function Get-UninstallEntries", runner);
        Assert.Contains("$report.apps.Add(", runner);
        Assert.Contains("$report.apps[$i].removed = ", runner);
        Assert.Contains("$List.Add($Item.FullName + '\\')", runner);
        Assert.Contains("'HKCU:\\Software'", runner);
        Assert.Contains("Select-Object -First 1000", runner);
    }
}
