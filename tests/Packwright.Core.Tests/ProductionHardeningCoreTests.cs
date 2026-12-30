using System.Management.Automation;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;
using static Packwright.Core.Tests.RemovalRemediationTests;

namespace Packwright.Core.Tests;

public sealed class ProductionHardeningCoreTests
{
    // ------------------------------------------------------------------ Generation, Remediations & Intune Publishing

    [Fact]
    public void CachedBootstrapperWithoutUninstallVerbPrependsUninstallForBurnAndSkipsUnknownCacheFile()
    {
        var project = new PackageProject();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Example" });
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        var calls = Run(ps, """
            $ErrorActionPreference = 'Stop'
            $elevated = $true
            $bundleFiles = @('ExampleSetup.exe')
            $calls = [System.Collections.Generic.List[string]]::new()
            function Test-MachineExecutable { $true }
            function Test-Path($LiteralPath, $PathType) { return $PathType -eq 'Leaf' }
            function Start-Uninstaller($FilePath, $Arguments) { $calls.Add("$FilePath|$Arguments"); return 1 }

            $copy = [pscustomobject]@{
                Key = 'Registry::Example'
                Code = '{abcdef01-2222-3333-4444-123456789abc}'
                Name = 'Example'
                Hive = $null
                Msi = $false
                QuietUninstallString = ''
                UninstallString = ''
                BundleCachePath = 'C:\ProgramData\Package Cache\{abcdef01-2222-3333-4444-123456789abc}\BurnBundle.exe'
                Rule = @{ Type = ''; Arguments = '/quiet /norestart'; AdditionalArguments = ''; MsiAdditionalArguments = '' }
            }
            $null = Invoke-Uninstall $copy
            $calls
            """);

        // Burn BundleCachePath gets /uninstall merged in; raw $bundleFiles name without an uninstall verb is never invoked.
        var call = Assert.Single(calls);
        Assert.Equal(@"C:\ProgramData\Package Cache\{abcdef01-2222-3333-4444-123456789abc}\BurnBundle.exe|/uninstall /quiet /norestart", call);
    }

    [Fact]
    public void PrimaryExeAdditionalArgumentsDoNotLeakOntoMsiexecWhenTypeIsClearedForCrossFormatMatching()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var uninstall = Assert.Single(project.Uninstall.Main, s => s.Type == "uninstall-app");
        uninstall.Set("ApplicationType", "EXE");
        uninstall.Set("ArgumentList", "/VERYSILENT");
        uninstall.Set("AdditionalArgumentList", "/SUPPRESSMSGBOXES --exe-only");

        var plan = RemovalPlan.For(project);
        var rule = Assert.Single(plan.Names, r => r.AdditionalArguments.Contains("--exe-only"));
        Assert.Equal(string.Empty, rule.Type);
        Assert.Equal(string.Empty, rule.MsiAdditionalArguments);

        var script = RemovalRemediation.RemediationScript(project, plan);
        using var ps = Shell(script);
        var calls = Run(ps, """
            $ErrorActionPreference = 'Stop'
            $elevated = $true
            $bundleFiles = @()
            $calls = [System.Collections.Generic.List[string]]::new()
            function Test-MachineExecutable { $true }
            function Test-Path($LiteralPath, $PathType) { return $PathType -eq 'Leaf' }
            function Start-Uninstaller($FilePath, $Arguments) { $calls.Add("$FilePath|$Arguments"); return 0 }

            $rule = $nameRules | Where-Object { $_.AdditionalArguments -like '*--exe-only*' } | Select-Object -First 1
            $msiCopy = [pscustomobject]@{
                Key = 'Registry::MsiCopy'
                Code = '{11111111-2222-3333-4444-555555555555}'
                Name = 'Fabrikam Notes'
                Hive = $null
                Msi = $true
                QuietUninstallString = ''
                UninstallString = ''
                BundleCachePath = ''
                Rule = $rule
            }
            $null = Invoke-Uninstall $msiCopy
            $calls
            """);

        var call = Assert.Single(calls);
        Assert.EndsWith(@"\System32\msiexec.exe|/x {11111111-2222-3333-4444-555555555555} /qn /norestart REBOOT=ReallySuppress", call, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--exe-only", call);
        Assert.DoesNotContain("/SUPPRESSMSGBOXES", call);
    }

    [Fact]
    public void UserScopeAdditionalArgumentsStripMachineOnlyFlags()
    {
        var project = new PackageProject();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Example" });
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        var calls = Run(ps, """
            $ErrorActionPreference = 'Stop'
            $elevated = $false
            $ProfileOwner = 'S-1-5-21-1-2-3-1001'
            $bundleFiles = @()
            $calls = [System.Collections.Generic.List[string]]::new()
            function Test-Path($LiteralPath, $PathType) { return $PathType -eq 'Leaf' }
            function Start-Uninstaller($FilePath, $Arguments) { $calls.Add("$FilePath|$Arguments"); return 0 }

            $copy = [pscustomobject]@{
                Key = 'Registry::UserExample'
                Code = 'UserExample'
                Name = 'Example'
                Hive = [pscustomobject]@{ Sid = 'S-1-5-21-1-2-3-1001'; ProfilePath = 'C:\Users\Alice' }
                Msi = $false
                QuietUninstallString = '"C:\Users\Alice\AppData\Local\Example\uninst.exe" --uninstall --silent'
                UninstallString = ''
                BundleCachePath = ''
                Rule = @{ Type = 'EXE'; Arguments = '/S'; AdditionalArguments = '/allusers --system-level --clean'; MsiAdditionalArguments = '' }
            }
            $null = Invoke-Uninstall $copy
            $calls
            """);

        var call = Assert.Single(calls);
        Assert.Equal(@"C:\Users\Alice\AppData\Local\Example\uninst.exe|--uninstall --silent --clean", call);
        Assert.DoesNotContain("/allusers", call, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--system-level", call, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UserSigningOutMidRemediationTriggersOfflineHiveRemountDuringVerification()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Intune.RemovalScope = RemovalScope.InstalledByUsers;
        var script = RemovalRemediation.RemediationScript(project, RemovalPlan.For(project));

        using var ps = Shell(script);
        var output = Run(ps, """
            $ErrorActionPreference = 'Stop'
            $remounted = $false
            $hive = [pscustomobject]@{
                Sid = 'S-1-5-21-1-2-3-1001'
                ProfilePath = 'C:\Users\Alice'
                Root = 'Registry::HKEY_USERS\S-1-5-21-1-2-3-1001'
                HiveFile = 'C:\Users\Alice\NTUSER.DAT'
                Loaded = $false
                MountName = $null
                HasLeftovers = $false
            }
            function Test-Path($LiteralPath, $PathType) {
                # Live HKU key vanished because the user signed out mid-run.
                if ($LiteralPath -eq 'Registry::HKEY_USERS\S-1-5-21-1-2-3-1001') { return $false }
                return $false
            }
            function Mount-UserHive($Hive) {
                $script:remounted = $true
                $Hive.Root = 'Registry::HKEY_USERS\PackwrightScan_Fake'
                $Hive.Loaded = $true
                return $true
            }
            function Dismount-UserHive($Hives) {
                foreach ($h in @($Hives)) { $h.Root = $null; $h.Loaded = $false }
            }
            function Get-ProductCodes($Hive) { return [System.Collections.Generic.HashSet[string]]::new() }
            function Get-ChildItem($LiteralPath) { throw [System.Management.Automation.ItemNotFoundException]::new('none') }

            $null = @(Get-InstalledCopy -Hives @($hive))
            $remounted
            """);

        Assert.Equal(["True"], output);
    }

    [Fact]
    public void UpgradeScriptDoesNotMatchUnrelatedVendorWhenPublisherPatternIsEmpty()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.App.Vendor = string.Empty;
        project.Files[0].Analysis!.Manufacturer = string.Empty;
        project.Upgrade.Older = OlderVersionAction.Remove;
        project.Upgrade.Newer = NewerVersionAction.Installer;

        var functions = UpgradeScript.Functions;
        Assert.NotEmpty(functions);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(functions));

        using var ps = PowerShell.Create();
        ps.AddScript(functions);
        ps.AddScript("""
            $ErrorActionPreference = 'Stop'
            function Write-ADTLogEntry { param($Message, $Severity) }
            function Close-ADTSession { param($ExitCode) }
            function Get-PackwrightRelatedProduct { param($UpgradeCode, [switch]$CurrentUser) @() }
            function Get-ADTApplication {
                param($ProductCode, $Name, $NameMatch)
                if ($ProductCode) { return @() }
                return @(
                    [pscustomobject]@{
                        PSPath = 'Microsoft.PowerShell.Core\Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OtherApp'
                        DisplayName = 'Contoso Agent 1.0'
                        DisplayVersion = '1.0.0'
                        Publisher = 'Completely Different Vendor Inc.'
                    }
                )
            }

            $rule = @(
                @{
                    Label = 'Contoso Agent'
                    ProductCodes = @()
                    UpgradeCodes = @('11111111222233334444555566667777')
                    Name = '^Contoso Agent\b'
                    Publisher = ''
                    Key = ''
                    Below = '2.4.1'
                    From = ''
                    Older = 'Remove'
                    Newer = 'Allow'
                }
            )
            @(Get-PackwrightUpgradeApp -Rule $rule).Count
            """);
        var result = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join('\n', ps.Streams.Error));
        Assert.Equal("0", result[^1].ToString());
    }

    [Fact]
    public void TestGraphNotFoundErrorReturnsFalseForExplicitNon404StatusEvenWhenBodyMentions404OrNotFound()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var script = RemovalRemediation.PublishScript(project, RemovalPlan.For(project));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        using var ps = PowerShell.Create();
        ps.AddScript("$ResultPath = ''\r\n$result = [ordered]@{}\r\n$warnings = [System.Collections.Generic.List[string]]::new()\r\n" + PublishResultScript.Functions);
        ps.AddScript("""
            $ErrorActionPreference = 'Stop'
            function Make-Err([int]$StatusCode, [string]$Message, [string]$Detail) {
                $ex = [System.Exception]::new($Message)
                if ($StatusCode -gt 0) {
                    $ex | Add-Member -NotePropertyName ResponseStatusCode -NotePropertyValue $StatusCode -Force
                }
                $rec = [System.Management.Automation.ErrorRecord]::new($ex, 'GraphErr', [System.Management.Automation.ErrorCategory]::InvalidOperation, $null)
                if ($Detail) {
                    $rec.ErrorDetails = [System.Management.Automation.ErrorDetails]::new($Detail)
                }
                return $rec
            }

            $r403WithNotFound = Test-GraphNotFoundError (Make-Err 403 'Forbidden: 404 NotFound diagnostic' '{"error":{"message":"404"}}')
            $r500With404 = Test-GraphNotFoundError (Make-Err 500 'Internal Server Error' 'traceId 404 NotFound')
            $r404Real = Test-GraphNotFoundError (Make-Err 404 'Not Found' '')
            $rTextNotFound = Test-GraphNotFoundError (Make-Err 0 'NotFound: Resource not found.' '')
            $rRandomNumber = Test-GraphNotFoundError (Make-Err 0 'Transient error after 404 retries' '')
            "$r403WithNotFound|$r500With404|$r404Real|$rTextNotFound|$rRandomNumber"
            """);

        var output = ps.Invoke().Select(o => o.ToString()).ToList();
        Assert.False(ps.HadErrors, string.Join('\n', ps.Streams.Error));
        Assert.Equal("False|False|True|True|False", Assert.Single(output));
    }

    [Fact]
    public void IntuneSyncTaskProcessesSiblingRemediationQueuedDuringImeRestart()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Intune.RestartIntuneAfterRemoval = true;
        var script = RemovalRemediation.RemediationScript(project, RemovalPlan.For(project));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        using var ps = Shell(script);
        var validTask = "Packwright-ImeSync-" + Guid.NewGuid().ToString("N");
        var output = Run(ps, $$"""
            $ErrorActionPreference = 'Stop'
            $elevated = $true
            $ProfileOwner = $null
            $script:restarts = 0
            $script:resetArgs = [System.Collections.Generic.List[string]]::new()
            $script:queue = [System.Collections.Generic.List[object]]::new()
            $script:queue.Add([pscustomobject]@{ id = 'item-a'; policyId = ''; sinceUtc = ''; appIds = @('app-a'); patterns = @(); appName = 'AppA' })

            function Write-Log($Message) { }
            function Remove-IntuneSyncArtifact($TaskName) { }
            function Get-Service($Name) { [pscustomobject]@{ Status = 'Running' } }
            function Stop-Service($Name, [switch]$Force) {
                $script:restarts++
                if ($script:restarts -eq 1) {
                    # Sibling remediation B arrives while IME is restarting for A.
                    $script:queue.Add([pscustomobject]@{ id = 'item-b'; policyId = ''; sinceUtc = ''; appIds = @('app-b'); patterns = @(); appName = 'AppB' })
                }
            }
            function Start-Service($Name) { }
            function Get-MergedRemediationWaitReason { $null }
            function Get-IntuneBusyReason { $null }
            function Read-IntuneSyncPendingItems { return @($script:queue) }
            function Clear-IntuneSyncPendingItems($ProcessedIds) {
                $remaining = @($script:queue | Where-Object { $ProcessedIds -notcontains $_.id })
                $script:queue.Clear()
                foreach ($r in $remaining) { $script:queue.Add($r) }
            }
            function Reset-IntuneWin32Reevaluation($ExtraAppIds, $ExtraPatterns, $ExtraAppNames) {
                $script:resetArgs.Add(($ExtraAppIds -join ','))
            }

            Invoke-IntuneSyncTask -TaskName '{{validTask}}' -MaxWaitSeconds 5 -PollSeconds 0
            "$($script:restarts)|$($script:resetArgs -join ';')|$($script:queue.Count)"
            """);

        Assert.Equal(["2|app-a;app-b|0"], output);
    }

    [Fact]
    public void PublishIntuneAppRenewsSasBeforeBlockListEnablesTls12AndLogsCategoryWarnings()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Intune.Categories = "Productivity";
        var script = IntuneArtifacts.PublishScript(project, "Contoso.intunewin", detectionScriptFileName: null, iconFileName: null);

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains("SecurityProtocolType]::Tls12", script);
        Assert.Contains("Add-PublishWarning \"Intune has no app category named '$name'", script);
        Assert.DoesNotContain("Write-Warning \"Intune has no app category named '$name'", script);

        // Renew check appears twice: inside the block loop AND right before comp=blocklist.
        var renewMatches = Regex.Matches(script, @"\$renewal\.Elapsed\.TotalMinutes -ge 7");
        Assert.Equal(2, renewMatches.Count);
    }

    [Fact]
    public void GeneratedRemediationScriptsRemainPureAsciiBomFreeAndUnderIntuneSizeCap()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.App.Name = "Contoso® Notes™ — Café";
        project.App.Vendor = "Contoso® Inc.";
        project.Intune.RestartIntuneAfterRemoval = true;
        var plan = RemovalPlan.For(project);

        var dir = TestPaths.NewTempDirectory();
        try
        {
            RemovalRemediation.WriteTo(dir, project, plan);
            foreach (var name in new[] { RemovalRemediation.DetectionFile, RemovalRemediation.RemediationFile })
            {
                var bytes = File.ReadAllBytes(Path.Combine(dir, name));
                Assert.False(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble), $"{name} must not have a UTF-8 BOM.");
                Assert.DoesNotContain(bytes, b => b > 0x7F);
                Assert.True(bytes.Length <= RemovalRemediation.MaxScriptBytes, $"{name} is {bytes.Length} bytes, exceeding 200 KB.");
                var text = Encoding.ASCII.GetString(bytes);
                Assert.Empty(ScriptAnalyzer.SyntaxErrors(text));
            }
        }
        finally
        {
            TestPaths.TryDeleteDirectory(dir);
        }
    }

    // ------------------------------------------------------------------ Analysis, Import & ProjectLinks

    [Fact]
    public void CabinetExtractDoesNotLeakDuplicateEntryStreamsAndRejectsExcessiveOverlaps()
    {
        byte[] BuildCab(int fileCount, int payloadSize = 8)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            const int headerSize = 36;
            const int folderSize = 8;
            var fileTableOffset = headerSize + folderSize;

            using var fileTable = new MemoryStream();
            using (var fbw = new BinaryWriter(fileTable, Encoding.ASCII, leaveOpen: true))
            {
                for (var i = 0; i < fileCount; i++)
                {
                    fbw.Write((uint)payloadSize);
                    fbw.Write((uint)0);
                    fbw.Write((ushort)0);
                    fbw.Write((ushort)0);
                    fbw.Write((ushort)0);
                    fbw.Write((ushort)0);
                    fbw.Write(Encoding.ASCII.GetBytes("dup.txt\0"));
                }
            }

            var dataOffset = fileTableOffset + (int)fileTable.Length;
            var totalSize = dataOffset + 8 + payloadSize;

            bw.Write(Encoding.ASCII.GetBytes("MSCF"));
            bw.Write(0u);
            bw.Write((uint)totalSize);
            bw.Write(0u);
            bw.Write((uint)fileTableOffset);
            bw.Write(0u);
            bw.Write((byte)3);
            bw.Write((byte)1);
            bw.Write((ushort)1);
            bw.Write((ushort)fileCount);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((ushort)0);

            bw.Write((uint)dataOffset);
            bw.Write((ushort)1);
            bw.Write((ushort)0);

            bw.Write(fileTable.ToArray());

            bw.Write(0u);
            bw.Write((ushort)payloadSize);
            bw.Write((ushort)payloadSize);
            bw.Write(new byte[payloadSize]);
            bw.Flush();
            return ms.ToArray();
        }

        // Duplicate entries with equal record values both receive their own opened and completed streams.
        using (var dupStream = new MemoryStream(BuildCab(fileCount: 2)))
        {
            var cab = Cabinet.TryOpen(dupStream, 0);
            Assert.NotNull(cab);
            Assert.Equal(2, cab!.Files.Count);
            var opened = new List<MemoryStream>();
            var completedCount = 0;
            cab.Extract(
                _ => true,
                _ => { var s = new MemoryStream(); opened.Add(s); return s; },
                (_, s) => { completedCount++; s.Dispose(); },
                null,
                CancellationToken.None);
            Assert.Equal(2, opened.Count);
            Assert.Equal(2, completedCount);
        }

        // Excessive overlapping entries (> 64 simultaneous) are rejected cleanly with CompressedDataException.
        using (var bombStream = new MemoryStream(BuildCab(fileCount: 70)))
        {
            var cab = Cabinet.TryOpen(bombStream, 0);
            Assert.NotNull(cab);
            Assert.Throws<CompressedDataException>(() => cab!.Extract(
                _ => true,
                _ => new MemoryStream(),
                (_, s) => s.Dispose(),
                null,
                CancellationToken.None));
        }
    }

    [Fact]
    public async Task GitHubWingetRepositoryConvertsNonJson200ResponseIntoWingetUnavailableException()
    {
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><body>Corporate Proxy Login</body></html>", Encoding.UTF8, "text/html"),
        }));
        var repo = new GitHubWingetRepository(client);
        var uniquePath = "manifests/c/Contoso/" + Guid.NewGuid().ToString("N");

        var ex = await Assert.ThrowsAsync<WingetUnavailableException>(() => repo.ListAsync(uniquePath, CancellationToken.None));
        Assert.Contains("unexpected response", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WingetParseSearchOutputSkipsTruncatedIdsInsteadOfCapturingVersionColumn()
    {
        const string output = """
            Name                 Id                             Version       Source
            ------------------------------------------------------------------------
            Contoso Studio       Contoso.VeryLongPackageNameIn… 2.4.0-beta1   winget
            Alpha Long App       AlphaVeryLongPublisherOnly…    1.1.1w        winget
            Fabrikam Notes       Fabrikam.Notes                 5.2.0         winget
            """;

        var ids = WingetCatalog.ParseSearchOutput(output);
        Assert.Equal(["Fabrikam.Notes"], ids);
    }

    [Fact]
    public void InstallerUpdateKeepsNewExeDeclaredDisplayVersionInsteadOfRevertingToOldVersion()
    {
        var old = InstallerAnalyzer.Analyze(TestPaths.NsisExe);
        old.ProductVersion = "2026.1";
        old.FileVersion = "2026.1";
        old.Entry = new DeclaredEntry
        {
            DisplayName = "Fabrikam Notes",
            DisplayVersion = "16.0.1",
            Publisher = "Fabrikam Inc.",
            Source = "its setup",
        };
        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, TestPaths.NsisExe, old, populateMetadata: true);
        var oldRule = Assert.Single(project.Detection.Rules);
        Assert.Equal("16.0.1", oldRule.MinimumVersion);

        var fresh = InstallerAnalyzer.Analyze(TestPaths.NsisExe);
        fresh.ProductVersion = "2026.2";
        fresh.FileVersion = "2026.2";
        fresh.Entry = new DeclaredEntry
        {
            DisplayName = "Fabrikam Notes",
            DisplayVersion = "16.0.2",
            Publisher = "Fabrikam Inc.",
            Source = "its setup",
        };

        var update = InstallerUpdate.Preview(project, TestPaths.NsisExe, fresh);
        var updatedRule = Assert.Single(update.Updated.Detection.Rules);
        Assert.Equal("16.0.2", updatedRule.MinimumVersion);
        Assert.DoesNotContain(update.Warnings, w => w.Contains("16.0.1"));
    }

    [Fact]
    public void ProjectLinksPreservesTrailingZerosForStringRegistryDisplayVersionRule()
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Version = "2.4.0";
        var rule = new DetectionRule
        {
            Kind = DetectionKind.Registry,
            Path = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Contoso",
            Item = RegistryTarget.DisplayVersion,
            RegistryType = RegistryDetectionType.String,
            Operator = ComparisonOperator.GreaterThanOrEqual,
            Value = "2.4.0",
        };
        project.Detection.Rules.Add(rule);

        ProjectLinks.Follow(project, nameof(AppInfo.Version), "2.4.0", "2.5.0");

        Assert.Equal("2.5.0", rule.Value);
    }

    [Fact]
    public void RegistryImportRejectsOversizedUnterminatedQuotedValueQuicklyInLinearTime()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Windows Registry Editor Version 5.00");
        sb.AppendLine();
        sb.AppendLine(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Contoso]");
        sb.AppendLine("\"Big\"=\"unterminated");
        var chunk = new string('x', 200);
        for (var i = 0; i < 600; i++)
        {
            sb.AppendLine(chunk);
        }

        var ex = Assert.Throws<FormatException>(() => RegistryImport.Parse(sb.ToString()));
        Assert.Contains("too large", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ImporterFallsBackToCustomStepForHashtableWithEmptyKeyOrCarriageReturnInValue()
    {
        var script = File.ReadAllText(TestPaths.V4Template).Replace(
            "## <Perform Installation tasks here>",
            "## <Perform Installation tasks here>\r\n    Set-ADTIniSection -FilePath 'C:\\App\\app.ini' -Section 'Main' -Content @{ '' = 'x' }\r\n    Set-ADTIniSection -FilePath 'C:\\App\\app.ini' -Section 'Main' -Content @{ Key = \"a`rb\" }");

        var result = ScriptImporter.ImportText(script);
        Assert.True(result.Success);
        var step = Assert.Single(result.Project.Install.Main);
        Assert.Equal("custom", step.Type);
        var body = step.Get("Script");
        Assert.Contains("'' = 'x'", body);
        Assert.Contains("a`rb", body);
    }

    [Fact]
    public void ImporterMergesV3ExecuteMspParametersAndAddParametersWithoutDroppingOrDuplicating()
    {
        var v3Script = File.ReadAllText(TestPaths.V3Template).Replace(
            "## <Perform Installation tasks here>",
            "## <Perform Installation tasks here>\r\n        Execute-MSP -Path 'patch.msp' -Parameters 'REBOOT=ReallySuppress' -AddParameters 'ALLUSERS=1'\r\n        foreach ($mspPath in @('a.msp')) { Execute-MSP -Path $mspPath -Parameters (Get-Params) -AddParameters $p2 }");

        var result = ScriptImporter.ImportText(v3Script);
        Assert.True(result.Success);
        Assert.Equal(2, result.Project.Install.Main.Count);

        var mspStep = result.Project.Install.Main[0];
        Assert.Equal("msp", mspStep.Type);
        Assert.Equal("REBOOT=ReallySuppress ALLUSERS=1", mspStep.Get("AdditionalArgumentList"));

        var customStep = result.Project.Install.Main[1];
        Assert.Equal("custom", customStep.Type);
        var code = customStep.Get("Script");
        Assert.Single(Regex.Matches(code, @"-AdditionalArgumentList\b"));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(code));
    }

    // ------------------------------------------------------------------ Packaging, Signing, Validation & Serialization

    [Fact]
    public void ScriptSigningHandlesScriptsWithoutTrailingNewlineAndAddsUtf8BomForNonAsciiUtf8()
    {
        using var dir = TestPaths.Temp();
        var noNewline = Path.Combine(dir, "Detection.ps1");
        File.WriteAllText(noNewline, "Write-Output 'Installed'", new UTF8Encoding(false));

        var nonAscii = Path.Combine(dir, "Ext.psm1");
        File.WriteAllText(nonAscii, "Write-Output 'Contoso® Café'\r\n", new UTF8Encoding(false));

        var cert = FakeSigner.Contoso;
        var signer = new DoubleBlankLineFakeSigner(cert);

        var files = new[]
        {
            new SigningFile(SigningGroup.DetectionScript, "Detection.ps1"),
            new SigningFile(SigningGroup.Extensions, "Ext.psm1"),
        };
        ScriptSigning.Sign(dir, files, cert, new SigningSettings(), signer);

        // Non-ASCII UTF-8 file gained a UTF-8 BOM so PS 5.1 computes a locale-independent Authenticode hash.
        var signedNonAsciiBytes = File.ReadAllBytes(nonAscii);
        Assert.True(signedNonAsciiBytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Contains("Contoso® Café", Encoding.UTF8.GetString(signedNonAsciiBytes));

        // Script without trailing newline was normalised before signing and passed signature verification.
        var signedDetection = File.ReadAllText(noNewline);
        Assert.Contains("# SIG # Begin signature block", signedDetection);
    }

    [Fact]
    public void Psd1PatcherPreservesSingleLineClosingBraceAndMaintainsSectionStack()
    {
        const string input = """
            @{
                UI = @{
                    DialogStyle = 'Classic' }
                Toolkit = @{
                    CompanyName = 'Old'
                }
            }
            """;

        var patched = Psd1Patcher.Apply(input, new Dictionary<string, string>
        {
            ["UI.DialogStyle"] = "'Fluent'",
            ["Toolkit.CompanyName"] = "'Contoso'",
        }, out var notFound);

        Assert.Empty(notFound);
        Assert.Contains("DialogStyle = 'Fluent' }", patched);
        Assert.Contains("CompanyName = 'Contoso'", patched);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(patched));
    }

    [Fact]
    public void ProjectSerializerSanitizesNullCollectionsInsideDeserializedInstallerAnalysis()
    {
        const string json = """
            {
              "app": { "vendor": "Contoso", "name": "Agent", "version": "1.0" },
              "files": [
                {
                  "sourcePath": "setup.exe",
                  "analysis": {
                    "kind": "Exe",
                    "switchCandidates": null,
                    "notes": null,
                    "evidence": null,
                    "mentionedSwitches": null,
                    "knownUninstallType": null,
                    "properties": null,
                    "winget": { "id": null, "silent": null },
                    "help": { "switches": null, "text": null },
                    "options": { "options": null, "msis": null, "switches": null, "filesRead": null },
                    "installedApp": { "displayName": null },
                    "entry": { "displayName": null }
                  }
                }
              ]
            }
            """;

        var project = ProjectSerializer.Deserialize(json);
        var analysis = Assert.Single(project.Files).Analysis!;
        Assert.NotNull(analysis.SwitchCandidates);
        Assert.NotNull(analysis.Notes);
        Assert.NotNull(analysis.Evidence);
        Assert.NotNull(analysis.MentionedSwitches);
        Assert.NotNull(analysis.KnownUninstallType);
        Assert.NotNull(analysis.Properties);
        Assert.NotNull(analysis.Winget!.Id);
        Assert.NotNull(analysis.Help!.Switches);
        Assert.NotNull(analysis.Options!.Msis);
        Assert.NotNull(analysis.InstalledApp!.DisplayName);
        Assert.NotNull(analysis.Entry!.DisplayName);

        // Must not throw NullReferenceException in workflow or validation.
        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);
        var state = PackageWorkflow.Evaluate(project, issues);
        Assert.NotEmpty(state.Steps);
    }

    [Fact]
    public void UnboundedDeferDaysIsRejectedByValidatorAndHandledSafelyByDialogPreview()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Experience.InstallWelcome.Silent = false;
        project.Experience.InstallWelcome.Mode = WelcomeMode.Always;
        project.Experience.InstallWelcome.AllowDefer = true;
        project.Experience.InstallWelcome.DeferDays = 9_999_999;

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Area == IssueArea.Experience && i.Message.Contains("3650"));

        // Must not throw ArgumentOutOfRangeException when building a preview request.
        var request = DialogPreviewRequest.FromProject(project, DeploymentType.Install, darkMode: false, TestPaths.ToolkitTemplate);
        Assert.NotNull(request.Welcome);
        Assert.Null(request.Welcome!.DeferralDeadline);
    }

    [Fact]
    public void PackageWorkflowSurfacesBlockingSigningErrorAheadOfAttentionRecommendations()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Detection.Rules.Clear();
        var signingError = new ValidationIssue(IssueSeverity.Error, IssueArea.Signing, "Choose a signing certificate.");

        var state = PackageWorkflow.Evaluate(project, [signingError]);

        Assert.NotNull(state.Next);
        Assert.Equal("signing", state.Next!.Key);
        Assert.Same(signingError, state.Next.Issue);
    }

    [Fact]
    public void ToolkitLibraryImportRejectsSourceContainingTheLibraryRoot()
    {
        using var dir = TestPaths.Temp();
        var outerToolkit = Path.Combine(dir, "Toolkit");
        ToolkitLibrary.CopyDirectory(TestPaths.ToolkitTemplate, outerToolkit);
        File.WriteAllBytes(Path.Combine(outerToolkit, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
        var nestedLibraryRoot = Path.Combine(outerToolkit, "NestedLibrary");
        var library = new ToolkitLibrary(nestedLibraryRoot);

        var ex = Assert.Throws<InvalidOperationException>(() => library.Import(outerToolkit));
        Assert.Contains("library", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class DoubleBlankLineFakeSigner(SigningCertificate cert) : IScriptSigner
    {
        public IReadOnlyList<SigningCertificate> FindCertificates() => [cert];

        public void Sign(IReadOnlyList<string> files, SigningCertificate certificate, string? timestampServer, CancellationToken ct)
        {
            foreach (var path in files)
            {
                var bytes = File.ReadAllBytes(path);
                var enc = ScriptSigning.EncodingOf(bytes);
                // Simulate pwrshsip.dll separating the signature block with a blank line (\r\n\r\n).
                var block = "\r\n\r\n# SIG # Begin signature block\r\n# AAAA\r\n# SIG # End signature block\r\n";
                var extra = enc.GetBytes(block);
                var combined = new byte[bytes.Length + extra.Length];
                bytes.CopyTo(combined, 0);
                extra.CopyTo(combined, bytes.Length);
                File.WriteAllBytes(path, combined);
            }
        }

        public IReadOnlyList<ScriptSignature> Read(IReadOnlyList<string> files, CancellationToken ct) =>
            files.Select(_ => new ScriptSignature(ScriptSignature.Valid, "Signature verified.", cert.Thumbprint, false)).ToList();
    }
}
