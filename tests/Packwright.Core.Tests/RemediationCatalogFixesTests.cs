using System.Text;
using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class RemediationCatalogFixesTests
{
    private sealed class FakeWingetRepo : IWingetRepository
    {
        public Dictionary<string, IReadOnlyList<string>> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken ct) =>
            Task.FromResult(Folders.TryGetValue(path, out var list) ? list : (IReadOnlyList<string>)[]);

        public Task<string?> ReadAsync(string path, CancellationToken ct) =>
            Task.FromResult(Files.TryGetValue(path, out var text) ? text : null);

        public string UrlOf(string path) => "https://example.invalid/" + path;
    }

    // ------------------------------------------------------------------ Logitech Options+ & WingetCatalog

    [Fact]
    public void LogiOptionsPlusMatchesKnownInstallersWithExpectedSwitchesAndProcesses()
    {
        var analysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe,
            Framework = InstallerFramework.Generic,
            FileName = "logioptionsplus_installer.exe",
            ProductName = "Logi Options+ Installer",
            CompanyName = "Logitech",
            Manufacturer = "Logitech",
            ProductVersion = "3.10.1050079",
        };
        analysis.SwitchCandidates.Add(new SwitchCandidate { Install = "/S", Uninstall = "/S", Source = SwitchSource.Common, Confidence = Confidence.Low });

        KnownInstallers.Apply(analysis);

        Assert.Equal("Logi Options+", analysis.KnownApp);
        Assert.Equal("/quiet", analysis.SilentInstallArgs);
        Assert.Equal("--uninstall --full --shadow --quiet", analysis.SilentUninstallArgs);
        Assert.Equal("Logi Options+", analysis.Entry?.DisplayName);

        var known = KnownInstallers.FindByApp("Logi Options+");
        Assert.NotNull(known);
        Assert.Contains("/S", known!.EarlierUninstall);

        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, analysis.FileName, analysis, populateMetadata: true);
        var plan = RemovalPlan.For(project);

        Assert.Contains("logioptionsplus", plan.Processes);
        Assert.Contains("logioptionsplus_agent", plan.Processes);
        Assert.Contains("logioptionsplus_appbroker", plan.Processes);
        Assert.Contains("logioptionsplus_logivoice", plan.Processes);
        Assert.Contains("logioptionsplus_updater", plan.Processes);
        Assert.Contains(plan.Names, r =>
            Regex.IsMatch("Logi Options+", r.Pattern, RegexOptions.IgnoreCase)
            && Regex.IsMatch("Logitech", r.Publisher, RegexOptions.IgnoreCase)
            && Regex.IsMatch("Logitech, Inc.", r.Publisher, RegexOptions.IgnoreCase)
            && r.Arguments == "--uninstall --full --shadow --quiet");
    }

    [Theory]
    [InlineData("Logi Options+ Installer", "Logi Options+")]
    [InlineData("Logi Options+ Setup", "Logi Options+")]
    [InlineData("Citrix Workspace Full Installer", "Citrix Workspace")]
    [InlineData("Notepad++", "Notepad++")]
    [InlineData("Zoom Workplace (64-bit)", "Zoom Workplace")]
    public void WingetSearchWordsStripsInstallerNoiseWhileKeepingTrailingPlus(string name, string expected) =>
        Assert.Equal(expected, WingetCatalog.SearchWords(name));

    [Fact]
    public async Task WingetSearchMatchesLogitechOptionsPlusOverLegacyOptionsWithoutRegressingDoublePlus()
    {
        var repo = new FakeWingetRepo();
        repo.Folders["manifests/l"] = ["Logitech"];
        repo.Folders["manifests/l/Logitech"] = ["Options", "OptionsPlus"];
        repo.Folders["manifests/l/Logitech/Options"] = ["10.26.14"];
        repo.Folders["manifests/l/Logitech/OptionsPlus"] = ["3.10.1050079"];
        repo.Files["manifests/l/Logitech/Options/10.26.14/Logitech.Options.installer.yaml"] =
            "PackageIdentifier: Logitech.Options\nPackageVersion: 10.26.14\nInstallerType: nullsoft\nInstallers:\n- Architecture: x64\n";
        repo.Files["manifests/l/Logitech/OptionsPlus/3.10.1050079/Logitech.OptionsPlus.installer.yaml"] =
            "PackageIdentifier: Logitech.OptionsPlus\nPackageVersion: 3.10.1050079\nInstallerType: exe\nInstallerSwitches:\n  Silent: /quiet\nInstallers:\n- Architecture: x64\n";

        var logi = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe,
            FileName = "logioptionsplus_installer.exe",
            ProductName = "Logi Options+ Installer",
            CompanyName = "Logitech",
            Manufacturer = "Logitech",
            ProductVersion = "3.10.1050079",
        };

        var searched = await WingetCatalog.SearchAsync(logi, repo, CancellationToken.None);
        Assert.Equal("manifests/l/Logitech/OptionsPlus", searched[0]);

        var finding = await WingetCatalog.FindAsync(logi, null, repo);
        Assert.True(finding.Found);
        Assert.Equal("Logitech.OptionsPlus", finding.Id);
        Assert.Equal("/quiet", finding.Silent);

        // Notepad++ and Visual C++ must not turn ++ into Plus.
        repo.Folders["manifests/n"] = ["Notepad++"];
        repo.Folders["manifests/n/Notepad++"] = ["Notepad++"];
        var npp = new InstallerAnalysis { Kind = InstallerKind.Exe, ProductName = "Notepad++", CompanyName = "Notepad++ Team" };
        Assert.Contains("manifests/n/Notepad++/Notepad++", await WingetCatalog.SearchAsync(npp, repo, CancellationToken.None));
        Assert.Equal(1.5, WingetCatalog.Similarity(["notepad"], "Notepad++"), 3);
    }

    // ------------------------------------------------------------------ Teams & MSIX analysis

    [Fact]
    public void MsixManifestExecutablesPopulateShortcutProgramsAndRemovalProcessesWhileExcludingProtectedProcesses()
    {
        using var temp = TestPaths.Temp();
        var path = Path.Combine(temp, "WindowsTerminal_1.25.msix");
        File.WriteAllBytes(path, InstallerWriter.Zip(
        [
            ("AppxManifest.xml", Encoding.UTF8.GetBytes("""
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
                  <Identity Name="Microsoft.WindowsTerminal" Publisher="CN=Microsoft Corporation" Version="1.25.3551.0" ProcessorArchitecture="x64" />
                  <Properties>
                    <DisplayName>Windows Terminal</DisplayName>
                    <PublisherDisplayName>Microsoft Corporation</PublisherDisplayName>
                  </Properties>
                  <Applications>
                    <Application Id="App" Executable="WindowsTerminal.exe" EntryPoint="Windows.FullTrustApplication" />
                    <Application Id="Sub" Executable="bin\OpenConsole.exe" EntryPoint="Windows.FullTrustApplication" />
                    <Application Id="Protected" Executable="pwsh.exe" EntryPoint="Windows.FullTrustApplication" />
                    <Application Id="Placeholder" Executable="$targetnametoken$.exe" EntryPoint="Windows.FullTrustApplication" />
                  </Applications>
                </Package>
                """)),
        ]));

        var analysis = InstallerAnalyzer.Analyze(path);
        Assert.Equal(InstallerKind.Msix, analysis.Kind);
        Assert.NotNull(analysis.ShortcutPrograms);
        Assert.Equal(["WindowsTerminal.exe", "OpenConsole.exe"], analysis.ShortcutPrograms);

        var project = ProjectFactory.CreateFromInstaller(path);
        var suggested = ProcessSuggestions.For(project).Select(s => s.Name).ToList();
        Assert.Contains("WindowsTerminal", suggested);
        Assert.Contains("OpenConsole", suggested);
        Assert.DoesNotContain("pwsh", suggested, StringComparer.OrdinalIgnoreCase);

        var plan = RemovalPlan.For(project);
        Assert.Contains("WindowsTerminal", plan.Processes);
        Assert.Contains("OpenConsole", plan.Processes);
        Assert.DoesNotContain("pwsh", plan.Processes, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void TeamsAndBitwardenMsixPackagesMatchKnownInstallersForProcessesAndCrossFormatRules()
    {
        using var temp = TestPaths.Temp();

        var teamsPath = Path.Combine(temp, "MSTeams-x64.msix");
        File.WriteAllBytes(teamsPath, InstallerWriter.Zip(
        [
            ("AppxManifest.xml", Encoding.UTF8.GetBytes("""
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
                  <Identity Name="MSTeams" Publisher="CN=Microsoft Corporation" Version="26334.1708.5530.6563" ProcessorArchitecture="x64" />
                  <Properties>
                    <DisplayName>Microsoft Teams</DisplayName>
                    <PublisherDisplayName>Microsoft</PublisherDisplayName>
                  </Properties>
                  <Applications>
                    <Application Id="MSTeams" Executable="ms-teams.exe" EntryPoint="Windows.FullTrustApplication" />
                    <Application Id="Updater" Executable="ms-teamsupdate.exe" EntryPoint="Windows.FullTrustApplication" />
                  </Applications>
                </Package>
                """)),
        ]));

        var teamsProject = ProjectFactory.CreateFromInstaller(teamsPath);
        var teamsPlan = RemovalPlan.For(teamsProject);
        Assert.Equal(["MSTeams"], teamsPlan.MsixPackages);
        Assert.Contains("ms-teams", teamsPlan.Processes);
        Assert.Contains("ms-teamsupdate", teamsPlan.Processes);
        Assert.Contains("Teams", teamsPlan.Processes);

        // Classic Teams EXE must not accidentally pick up teamsbootstrapper's -p switch.
        var classicTeamsExe = new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = "Teams_windows_x64.exe", ProductName = "Microsoft Teams", CompanyName = "Microsoft Corporation" };
        Assert.Null(KnownInstallers.Find(classicTeamsExe));

        var bitwardenPath = Path.Combine(temp, "Bitwarden_2026.11.2_User_X64_msix_en-US.msix");
        File.WriteAllBytes(bitwardenPath, InstallerWriter.Zip(
        [
            ("AppxManifest.xml", Encoding.UTF8.GetBytes("""
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
                  <Identity Name="8bitSolutionsLLC.bitwardendesktop" Publisher="CN=Bitwarden" Version="2026.11.2.0" ProcessorArchitecture="x64" />
                  <Properties>
                    <DisplayName>Bitwarden Password Manager</DisplayName>
                    <PublisherDisplayName>Bitwarden Inc</PublisherDisplayName>
                  </Properties>
                  <Applications>
                    <Application Id="Bitwarden" Executable="app\Bitwarden.exe" EntryPoint="Windows.FullTrustApplication" />
                  </Applications>
                </Package>
                """)),
        ]));

        var bitwardenProject = ProjectFactory.CreateFromInstaller(bitwardenPath);
        var bitwardenPlan = RemovalPlan.For(bitwardenProject);
        Assert.Equal(["8bitSolutionsLLC.bitwardendesktop"], bitwardenPlan.MsixPackages);
        Assert.Contains("Bitwarden", bitwardenPlan.Processes);
        Assert.Contains(bitwardenPlan.Names, r =>
            Regex.IsMatch("Bitwarden 2026.11.2", r.Pattern, RegexOptions.IgnoreCase)
            && Regex.IsMatch("8bit Solutions LLC", r.Publisher, RegexOptions.IgnoreCase)
            && r.Type == string.Empty
            && r.Arguments == "/S");
    }

    // ------------------------------------------------------------------ P0 AddMsi cross-format EXE switches & Zoom generic words

    [Fact]
    public void KnownInstallerMsisPopulateExeSilentUninstallArgsOnPrimaryNameRuleWithoutLeakingToMsiexec()
    {
        var project = ProjectFactory.CreateEmpty();
        var analysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Msi,
            Framework = InstallerFramework.WindowsInstaller,
            FileName = "Zoom Workplace_7.3.55624_Machine_X64_msi_en-US.msi",
            ProductName = "Zoom Workplace (64-bit)",
            ProductVersion = "7.3.55624",
            Manufacturer = "Zoom",
            ProductCode = "{11111111-2222-3333-4444-555555555555}",
            UpgradeCode = "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}",
        };
        ProjectFactory.AddInstaller(project, analysis.FileName, analysis, populateMetadata: true);

        var plan = RemovalPlan.For(project);
        Assert.NotEmpty(plan.Names);
        Assert.All(plan.Names, r =>
        {
            Assert.Equal(string.Empty, r.Type);
            Assert.Equal("/uninstall /silent", r.Arguments);
        });

        // GenericProductWords must prevent overly broad Workplace / Desktop Client rules.
        Assert.DoesNotContain(plan.Names, r => Regex.IsMatch("Workplace", r.Pattern, RegexOptions.IgnoreCase));
        Assert.DoesNotContain(plan.Names, r => Regex.IsMatch("Desktop Client", r.Pattern, RegexOptions.IgnoreCase));
        Assert.Contains(plan.Names, r => Regex.IsMatch("Zoom Workplace (64-bit)", r.Pattern, RegexOptions.IgnoreCase));
        Assert.Contains(plan.Names, r => Regex.IsMatch("Zoom Desktop Client", r.Pattern, RegexOptions.IgnoreCase));

        // Verify generated remediation script runs msiexec without leaking EXE switches for MSI copies,
        // and uses /uninstall /silent for EXE copies.
        var script = RemovalRemediation.RemediationScript(project, plan);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        using var ps = RemovalRemediationTests.Shell(script);
        RemovalRemediationTests.Run(ps, """
            function Start-Uninstaller([string]$FilePath, [string]$Arguments) { $calls.Add("$FilePath|$Arguments"); 0 }
            function Test-Path { $true }
            function Test-MachineExecutable { $true }
            """);

        var msiCall = RemovalRemediationTests.Run(ps, """
            $calls = [System.Collections.Generic.List[string]]::new()
            $null = Invoke-Uninstall -Copy ([pscustomobject]@{
                Msi = $true; Code = '{11111111-2222-3333-4444-555555555555}'; QuietUninstallString = ''
                UninstallString = 'MsiExec.exe /X{11111111-2222-3333-4444-555555555555}'
                Rule = $nameRules[0]; Hive = $null
            })
            $calls
            """).Single();
        Assert.EndsWith(@"\System32\msiexec.exe|/x {11111111-2222-3333-4444-555555555555} /qn /norestart REBOOT=ReallySuppress", msiCall);
        Assert.DoesNotContain("/silent", msiCall, StringComparison.OrdinalIgnoreCase);

        var exeCall = RemovalRemediationTests.Run(ps, """
            $calls = [System.Collections.Generic.List[string]]::new()
            $null = Invoke-Uninstall -Copy ([pscustomobject]@{
                Msi = $false; Code = 'ZoomUMX'; QuietUninstallString = ''
                UninstallString = '"C:\Program Files\Zoom\bin\Zoom.exe"'
                Rule = $nameRules[0]; Hive = $null
            })
            $calls
            """).Single();
        Assert.Equal(@"C:\Program Files\Zoom\bin\Zoom.exe|/uninstall /silent", exeCall);
    }

    // ------------------------------------------------------------------ P0 PublisherPattern & CleanVendor preservation

    [Fact]
    public void PublisherPatternPreservesRealArpPublishersWithNotesOrUrlsWhileKeepingLegalSuffixStripping()
    {
        // Notepad++ explicit alias with "(MSI installer)" must match both EXE and MSI ARP Publishers.
        var nppPattern = RemovalPlan.PublisherPattern(["Notepad++ Team", "Notepad++ team (MSI installer)"]);
        Assert.Matches(nppPattern, "Notepad++ Team");
        Assert.Matches(nppPattern, "Notepad++ team (MSI installer)");
        Assert.DoesNotMatch(nppPattern, "Other Team");

        // Wireshark ARP Publisher with trailing URL must self-match even after ProjectFactory cleans App.Vendor.
        var wiresharkProject = ProjectFactory.CreateEmpty();
        var wiresharkMsi = new InstallerAnalysis
        {
            Kind = InstallerKind.Msi,
            Framework = InstallerFramework.WindowsInstaller,
            FileName = "Wireshark-5.0.1-x64.msi",
            ProductName = "Wireshark",
            ProductVersion = "5.0.1",
            Manufacturer = "The Wireshark developer community, https://www.wireshark.org/",
            ProductCode = "{22222222-3333-4444-5555-666666666666}",
            UpgradeCode = "{BBBBBBBB-CCCC-DDDD-EEEE-FFFFFFFFFFFF}",
        };
        ProjectFactory.AddInstaller(wiresharkProject, wiresharkMsi.FileName, wiresharkMsi, populateMetadata: true);
        var wiresharkPlan = RemovalPlan.For(wiresharkProject);
        var rule = Assert.Single(wiresharkPlan.Names);
        Assert.Matches(rule.Publisher, "The Wireshark developer community, https://www.wireshark.org/");
        Assert.Matches(rule.Publisher, "The Wireshark developer community");
        Assert.Equal("/S", rule.Arguments);

        // Standard corporate legal suffixes still collapse cleanly without duplicating the raw string.
        var standard = RemovalPlan.PublisherPattern("Fabrikam, Inc.");
        Assert.DoesNotContain("Fabrikam, Inc", standard);
        Assert.Matches(standard, "Fabrikam");
        Assert.Matches(standard, "Fabrikam Inc.");
        Assert.Matches(standard, "Fabrikam Corporation");
    }

    // ------------------------------------------------------------------ P0/P1 Catalog entries & analyzer fixes

    [Fact]
    public void WinRarMatchesKnownInstallersWithSilentSwitchAndBothPublishers()
    {
        var analysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe,
            Framework = InstallerFramework.WinRarSfx,
            FileName = "winrar-x64-730.exe",
            ProductName = "WinRAR",
            CompanyName = "Alexander Roshal",
            Manufacturer = "Alexander Roshal",
            ProductVersion = "7.30.0",
        };
        KnownInstallers.Apply(analysis);

        Assert.Equal("WinRAR", analysis.KnownApp);
        Assert.Equal("/S", analysis.SilentInstallArgs);
        Assert.Equal("/S", analysis.SilentUninstallArgs);

        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, analysis.FileName, analysis, populateMetadata: true);
        var plan = RemovalPlan.For(project);

        Assert.Contains("WinRAR", plan.Processes);
        Assert.Contains(plan.Names, r =>
            Regex.IsMatch("WinRAR 7.30 (64-bit)", r.Pattern, RegexOptions.IgnoreCase)
            && Regex.IsMatch("win.rar GmbH", r.Publisher, RegexOptions.IgnoreCase)
            && Regex.IsMatch("Alexander Roshal", r.Publisher, RegexOptions.IgnoreCase)
            && r.Arguments == "/S");
    }

    [Fact]
    public void KeePassKnownInstallerEntryDoesNotMatchKeePassXc()
    {
        var keepass = new InstallerAnalysis { Kind = InstallerKind.Exe, ProductName = "KeePass Password Safe", FileName = "KeePass-2.57-Setup.exe" };
        var keepassXc = new InstallerAnalysis { Kind = InstallerKind.Msi, ProductName = "KeePassXC", Manufacturer = "KeePassXC Team", FileName = "KeePassXC-2.8.0-x64.msi" };

        Assert.Equal("KeePass", KnownInstallers.Find(keepass)?.App);
        Assert.Null(KnownInstallers.Find(keepassXc));
    }

    [Theory]
    [InlineData("WinMerge x64 (Current user, 64-bit)", "Thingamahoochie Software", "2.16.60.2", "WinMerge")]
    [InlineData("WinMerge 2.16.60.2 x64 (Current user, 64-bit)", "Thingamahoochie Software", "2.16.60.2", "WinMerge")]
    [InlineData("Contoso Notes (All users, 64-bit)", "Contoso", "1.0", "Notes")]
    [InlineData("Contoso Notes (Preview, 64-bit)", "Contoso", "1.0", "Notes (Preview)")]
    public void CleanProductNameStripsScopeAndArchitectureParentheticalsWithoutUnbalancedBrackets(string name, string vendor, string version, string expected) =>
        Assert.Equal(expected, ProjectFactory.CleanProductName(name, vendor, version));

    [Fact]
    public void WinMergePerUserInstallerMatchesBothPerUserAndMachineWideArpEntries()
    {
        var analysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe,
            Framework = InstallerFramework.InnoSetup,
            FileName = "WinMerge-2.16.60.2-x64-PerUser-Setup.exe",
            ProductName = "WinMerge x64 (Current user, 64-bit)",
            ProductVersion = "2.16.60.2",
            CompanyName = "Thingamahoochie Software",
            Manufacturer = "Thingamahoochie Software",
            SilentInstallArgs = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-",
            SilentUninstallArgs = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
        };
        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, analysis.FileName, analysis, populateMetadata: true);
        Assert.Equal("WinMerge", project.App.Name);

        var plan = RemovalPlan.For(project);
        var rule = Assert.Single(plan.Names);
        Assert.Matches(rule.Pattern, "WinMerge 2.16.60.2 x64 (Current user, 64-bit)");
        Assert.Matches(rule.Pattern, "WinMerge 2.16.60.2 x64");
        Assert.Matches(rule.Pattern, "WinMerge x64 (Current user, 64-bit)");
        Assert.DoesNotMatch(rule.Pattern, "WinMerge Plugin");
    }

    [Fact]
    public void DellCommandUpdateTeamViewerAndJabraDirectIncludeExpectedAliasesAndProcesses()
    {
        var dcuProject = ProjectFactory.CreateEmpty();
        var dcu = new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = InstallerFramework.DellUpdatePackage, ProductName = "Dell Command | Update", Manufacturer = "Dell Inc.", CompanyName = "Dell Inc.", FileName = "Dell-Command-Update.exe" };
        KnownInstallers.Apply(dcu);
        ProjectFactory.AddInstaller(dcuProject, dcu.FileName, dcu, populateMetadata: true);
        var dcuPlan = RemovalPlan.For(dcuProject);
        Assert.Contains(dcuPlan.Names, r => Regex.IsMatch("Dell Command | Update for Windows Universal", r.Pattern, RegexOptions.IgnoreCase));
        Assert.Contains(dcuPlan.Names, r => Regex.IsMatch("Dell Command | Update for Windows 10", r.Pattern, RegexOptions.IgnoreCase));
        Assert.All(dcuPlan.Names, r => Assert.DoesNotMatch(r.Pattern, "Command | Update"));

        var tvProject = ProjectFactory.CreateEmpty();
        var tv = new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = InstallerFramework.Nsis, ProductName = "TeamViewer", Manufacturer = "TeamViewer Germany GmbH", CompanyName = "TeamViewer Germany GmbH", FileName = "TeamViewer_Setup_x64.exe" };
        KnownInstallers.Apply(tv);
        ProjectFactory.AddInstaller(tvProject, tv.FileName, tv, populateMetadata: true);
        var tvPlan = RemovalPlan.For(tvProject);
        Assert.Contains(tvPlan.Names, r => Regex.IsMatch("TeamViewer Remote", r.Pattern, RegexOptions.IgnoreCase) && Regex.IsMatch("TeamViewer", r.Publisher, RegexOptions.IgnoreCase) && Regex.IsMatch("TeamViewer Germany GmbH", r.Publisher, RegexOptions.IgnoreCase));
        Assert.All(tvPlan.Names, r => Assert.DoesNotMatch(r.Pattern, "Remote"));

        var jabraProject = ProjectFactory.CreateEmpty();
        var jabra = new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = InstallerFramework.WixBurn, ProductName = "Jabra Direct", Manufacturer = "GN A/S", CompanyName = "GN A/S", FileName = "JabraDirectSetup.exe" };
        KnownInstallers.Apply(jabra);
        ProjectFactory.AddInstaller(jabraProject, jabra.FileName, jabra, populateMetadata: true);
        var jabraPlan = RemovalPlan.For(jabraProject);
        Assert.Contains("jabra-direct", jabraPlan.Processes);
        Assert.Contains(jabraPlan.Names, r =>
            Regex.IsMatch("GN A/S", r.Publisher, RegexOptions.IgnoreCase)
            && Regex.IsMatch("GN Audio A/S", r.Publisher, RegexOptions.IgnoreCase)
            && Regex.IsMatch("Jabra", r.Publisher, RegexOptions.IgnoreCase));
    }

    [Fact]
    public void InstallScriptLaunchersAreNotMisclassifiedAsInstallShieldMsiAndDdpmMatchesKnownInstallers()
    {
        var genericInstallScript = new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = "setup.exe", ProductName = "Contoso App" };
        InstallerAnalyzer.Detect(genericInstallScript, null, new InstallerAnalyzer.ScanResult(
            "InstallShield InstallScript Setup Launcher Unicode ISSetupPrerequisites ISSetup.dll Setup.ini", string.Empty, HasNsisOverlay: false, Has7zSignature: false));
        Assert.Equal(InstallerFramework.InstallShield, genericInstallScript.Framework);

        var basicMsi = new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = "setup.exe", ProductName = "Contoso App" };
        InstallerAnalyzer.Detect(basicMsi, null, new InstallerAnalyzer.ScanResult(
            "InstallShield ISSetupPrerequisites Setup.ini", string.Empty, HasNsisOverlay: false, Has7zSignature: false));
        Assert.Equal(InstallerFramework.InstallShieldMsi, basicMsi.Framework);

        var ddpm = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe,
            FileName = "DDPM-Setup_2.4.0.17.exe",
            ProductName = "Dell Display and Peripheral Manager",
            CompanyName = "Dell Technologies",
            Manufacturer = "Dell Technologies",
            ProductVersion = "2.4.0.17",
        };
        InstallerAnalyzer.Detect(ddpm, null, new InstallerAnalyzer.ScanResult(
            "InstallShield InstallScript Setup Launcher Unicode ISSetup.dll", string.Empty, HasNsisOverlay: false, Has7zSignature: false));
        Assert.Equal(InstallerFramework.InstallShield, ddpm.Framework);
        Assert.Equal("Dell Display and Peripheral Manager", ddpm.KnownApp);
        Assert.Equal("/Silent", ddpm.SilentInstallArgs);
        Assert.Equal("/X /Silent", ddpm.SilentUninstallArgs);

        var ddpmProject = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(ddpmProject, ddpm.FileName, ddpm, populateMetadata: true);
        var ddpmPlan = RemovalPlan.For(ddpmProject);
        Assert.Contains("DDPM", ddpmPlan.Processes);
        Assert.Contains("DDPMService", ddpmPlan.Processes);
        Assert.Contains(ddpmPlan.Names, r =>
            Regex.IsMatch("Dell Display Manager 2.3", r.Pattern, RegexOptions.IgnoreCase)
            && Regex.IsMatch("Dell Inc.", r.Publisher, RegexOptions.IgnoreCase)
            && Regex.IsMatch("Dell Technologies", r.Publisher, RegexOptions.IgnoreCase));
    }

    [Fact]
    public void PowerShellHyphenatedArchitectureMatchesAllArchitectures()
    {
        var project = ProjectFactory.CreateEmpty();
        var analysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Msi,
            Framework = InstallerFramework.WindowsInstaller,
            FileName = "PowerShell-7.6.11-win-x64.msi",
            ProductName = "PowerShell 7-x64",
            ProductVersion = "7.6.11.0",
            Manufacturer = "Microsoft Corporation",
            ProductCode = "{33333333-4444-5555-6666-777777777777}",
            UpgradeCode = "{CCCCCCCC-DDDD-EEEE-FFFF-000000000000}",
        };
        ProjectFactory.AddInstaller(project, analysis.FileName, analysis, populateMetadata: true);

        var plan = RemovalPlan.For(project);
        var rule = Assert.Single(plan.Names);
        Assert.Matches(rule.Pattern, "PowerShell 7-x64");
        Assert.Matches(rule.Pattern, "PowerShell 7-x86");
        Assert.Matches(rule.Pattern, "PowerShell 7-arm64");
        Assert.Matches(rule.Pattern, "PowerShell 7.6.11 (x64)");
        Assert.DoesNotMatch(rule.Pattern, "PowerShell Studio");
    }

    [Fact]
    public void AdobeAcrobatReaderExeMatchesReaderBuildsByNameWithoutMatchingPaidAcrobat()
    {
        const string code = "{AC76BA86-1033-FF00-7760-BC15014EA700}";
        var facts = InstallerFacts.AdobePackage($"[INSTALL]\r\nDisplayName=Adobe Acrobat DC\r\nProductCode={code}\r\nSetupFiles=AcroPro.msi,AcroRdrDCx64Upd2600322210_MUI.msp,Setup.exe\r\n[STRING]\r\n", x64: true)!;
        var analysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe,
            FileName = "Adobe Acrobat Reader (64-bit)_26.003.22210_Machine_X64_exe_en-US.exe",
            ProductName = facts.VendorPackage!.Name,
            ProductVersion = facts.VendorPackage.Version,
            Manufacturer = "Adobe",
            CompanyName = "Adobe",
            Entry = facts.Entry,
        };
        InstallerAnalyzer.Detect(analysis, null, new InstallerAnalyzer.ScanResult("", "", HasNsisOverlay: false, Has7zSignature: true), facts);

        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, analysis.FileName, analysis, populateMetadata: true);
        var plan = RemovalPlan.For(project);

        Assert.Contains(code, plan.ProductCodes);
        Assert.Contains(plan.Names, r => Regex.IsMatch("Adobe Acrobat Reader", r.Pattern, RegexOptions.IgnoreCase));
        Assert.Contains(plan.Names, r => Regex.IsMatch("Adobe Acrobat Reader DC", r.Pattern, RegexOptions.IgnoreCase));
        Assert.Contains(plan.Names, r => Regex.IsMatch("Adobe Reader 11.0.23", r.Pattern, RegexOptions.IgnoreCase));

        // Paid Acrobat shares the 64-bit DisplayName "Adobe Acrobat (64-bit)" and must never be matched by name.
        Assert.DoesNotContain(plan.Names, r => Regex.IsMatch("Adobe Acrobat (64-bit)", r.Pattern, RegexOptions.IgnoreCase));
        Assert.DoesNotContain(plan.Names, r => Regex.IsMatch("Adobe Acrobat DC", r.Pattern, RegexOptions.IgnoreCase));
        Assert.DoesNotContain(plan.Names, r => Regex.IsMatch("Reader", r.Pattern, RegexOptions.IgnoreCase));
    }
}
