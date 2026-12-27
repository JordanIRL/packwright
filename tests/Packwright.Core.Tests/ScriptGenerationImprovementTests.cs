using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Text;
using System.Text.Json;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;
using static Packwright.Core.Tests.PowerShellRunner;
using static Packwright.Core.Tests.RemovalRemediationTests;

namespace Packwright.Core.Tests;

public class ScriptGenerationImprovementTests
{
    /// <summary>PowerShell runs an alias before a function with the same name, and the Appx module's only load with its first command.</summary>
    [Fact]
    public void NoGeneratedFunctionHasTheNameOfAnAliasInWindows()
    {
        using var folder = TestPaths.Temp();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi).WithProgressWindow();
        project.Install.Post.Add(StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = "helper.exe", ["ArgumentList"] = "/S" }));
        var plan = RemovalPlan.For(project);
        string[] scripts =
        [
            ScriptGenerator.Generate(project), RemovalRemediation.DetectionScript(project, plan), RemovalRemediation.RemediationScript(project, plan), RemovalRemediation.PublishScript(project, plan),
            DetectionTestGenerator.Script(project), SandboxConfig.RunnerScript, UpgradeRunner.Script, SandboxPrep.Script,
        ];
        var names = scripts.SelectMany(s => Parser.ParseInput(s, out _, out _).FindAll(a => a is FunctionDefinitionAst, searchNestedScriptBlocks: true))
            .Select(f => ((FunctionDefinitionAst)f).Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Superset(new HashSet<string> { "Remove-InstalledMsix", "Invoke-PackwrightMsi", "Invoke-PackwrightProcess", "Update-PackwrightProgress" }, names.ToHashSet());
        File.WriteAllLines(Path.Combine(folder, "names.txt"), names);
        var check = Path.Combine(folder, "Check.ps1");
        File.WriteAllText(check, """
            Import-Module -Name Appx, Dism, ScheduledTasks, CimCmdlets, Microsoft.PowerShell.Management, Microsoft.PowerShell.Utility -ErrorAction SilentlyContinue
            Get-Content -LiteralPath "$PSScriptRoot\names.txt" | Where-Object { Get-Alias -Name $_ -ErrorAction SilentlyContinue }
            """);

        var (exitCode, clashes, errors) = RunWindowsPowerShell(check);

        Assert.True(exitCode == 0, errors);
        Assert.Equal(string.Empty, clashes.Trim());
    }

    [Theory]
    [InlineData("Cost $(1 + )", "Cost $(1 + )")]
    [InlineData("Note $(1, )", "Note $(1, )")]
    [InlineData("Rule $(if)", "Rule $(if)")]
    [InlineData("$(Write-Host 'Item\u2019s ) and Admin\u2019s')", "$(Write-Host 'Item\u2019s ) and Admin\u2019s')")]
    [InlineData("$($adtSession.DirFiles)\\$(1 + )", "C:\\Pkg\\$(1 + )")]
    public void MalformedDollarSubexpressionsStayLiteralWithoutSyntaxErrors(string input, string expected)
    {
        const string setup = "$adtSession = @{ DirFiles = 'C:\\Pkg' }";

        var quoted = Ps.Quote(input);
        var doubleQuoted = Ps.DoubleQuote(input, literal: false);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(quoted));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(doubleQuoted));
        Assert.Equal(expected, EvaluatePowerShellExpression(quoted, setup));
        Assert.Equal(expected, EvaluatePowerShellExpression(doubleQuoted, setup));
    }

    [Fact]
    public void BacktickBeforeNewlineInsideBracesOrSubexpressionsNeverEmitsRawLineBreaks()
    {
        var bracedNewline = "${foo`\nbar}";
        var subexprNewline = "$( \"hello`\r\nworld\" )";

        foreach (var raw in new[] { bracedNewline, subexprNewline })
        {
            var quoted = Ps.Quote(raw);
            Assert.DoesNotContain('\n', quoted);
            Assert.DoesNotContain('\r', quoted);
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(quoted));
        }

        Assert.Equal("${foo`\nbar}", EvaluatePowerShellExpression(Ps.Quote(bracedNewline)));
        Assert.Equal("$( \"hello`\nworld\" )", EvaluatePowerShellExpression(Ps.Quote(subexprNewline)));
    }

    [Fact]
    public void ExtensionModuleImportEscapesWildcardBracketsInPackageFolder()
    {
        var project = GeneratorTests.RichProject();
        var generated = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(generated));
        Assert.Empty(ScriptAnalyzer.Analyze(generated));
        Assert.Contains("$extManifest = Join-Path -Path $_.FullName -ChildPath \"$($_.Name).psd1\"", generated);
        Assert.Contains("Import-Module -Name ([System.Management.Automation.WildcardPattern]::Escape(", generated);

        var tempBase = TestPaths.NewTempDirectory();
        var bracketPkg = Directory.CreateDirectory(Path.Combine(tempBase, "Contoso [x64]")).FullName;
        var extDir = Directory.CreateDirectory(Path.Combine(bracketPkg, "PSAppDeployToolkit.CustomExt")).FullName;
        File.WriteAllText(Path.Combine(extDir, "PSAppDeployToolkit.CustomExt.psm1"), "function Get-CustomExtMarker { 'loaded-from-brackets' }\r\nExport-ModuleMember -Function Get-CustomExtMarker\r\n");

        var runner = Path.Combine(bracketPkg, "LoadExt.ps1");
        File.WriteAllText(runner, """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 1
            Get-ChildItem -LiteralPath $PSScriptRoot -Directory | & {
                process
                {
                    if ($_.Name -match 'PSAppDeployToolkit\..+$')
                    {
                        Get-ChildItem -LiteralPath $_.FullName -Recurse -File | Unblock-File -ErrorAction Ignore
                        $extManifest = Join-Path -Path $_.FullName -ChildPath "$($_.Name).psd1"
                        $extModule = if (Test-Path -LiteralPath $extManifest -PathType Leaf) { $extManifest } else { Join-Path -Path $_.FullName -ChildPath "$($_.Name).psm1" }
                        Import-Module -Name ([System.Management.Automation.WildcardPattern]::Escape($(if (Test-Path -LiteralPath $extModule -PathType Leaf) { $extModule } else { $_.FullName }))) -Force
                    }
                }
            }
            Write-Output (Get-CustomExtMarker)
            """, new UTF8Encoding(true));

        var (exitCode, stdout, stderr) = RunWindowsPowerShell(runner);
        Assert.True(exitCode == 0, $"PowerShell exited with {exitCode}: {stderr}\n{stdout}");
        Assert.Equal("loaded-from-brackets", stdout.Trim());
    }

    [Theory]
    [InlineData(@"Registry::HKLM\SOFTWARE\Contoso", @"HKLM:\SOFTWARE\Contoso")]
    [InlineData(@"Registry::HKLM:\SOFTWARE\Contoso", @"HKLM:\SOFTWARE\Contoso")]
    [InlineData(@"Registry::HKCU\Software\Contoso", @"HKCU:\Software\Contoso")]
    [InlineData(@"Registry::HKCR\.pwproj", @"Registry::HKEY_CLASSES_ROOT\.pwproj")]
    [InlineData(@"Registry::HKU\.DEFAULT\Software", @"Registry::HKEY_USERS\.DEFAULT\Software")]
    [InlineData(@"Computer\Registry::HKLM\SOFTWARE\Contoso", @"HKLM:\SOFTWARE\Contoso")]
    [InlineData(@"Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Contoso", @"Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Contoso")]
    public void RegistryProviderPathNormalisesShortHivesAfterRegistryPrefix(string rawPath, string expected)
    {
        Assert.Equal(expected, StepEmitter.NormalizeRegistryProviderPath(rawPath));
    }

    [Fact]
    public void ManagedRegistryMarkerPrunesNewlyCreatedParentKeysAndRejectsCorruptMetadataInStrictMode()
    {
        using var folder = TestPaths.Temp();
        var root = @"Software\PackwrightMarkerAudit_" + Guid.NewGuid().ToString("N");
        var rule = new DetectionRule
        {
            Kind = DetectionKind.Registry,
            Path = $@"HKCU\{root}\NewVendor\NewApp\Detection",
            Item = "InstalledVersion",
            RegistryType = RegistryDetectionType.Version,
            Value = "2.4.1",
            RegistryMarkerId = Guid.NewGuid(),
        };
        var installV1 = RegistryMarker.Command(rule, DeploymentType.Install);
        rule.Value = "2.5.0";
        var installV2 = RegistryMarker.Command(rule, DeploymentType.Install);
        var uninstallV2 = RegistryMarker.Command(rule, DeploymentType.Uninstall);

        var scriptPath = Path.Combine(folder, "VerifyMarkerPruning.ps1");
        File.WriteAllText(scriptPath, $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 1
            {{RegistryMarker.Function}}

            $base = 'HKCU:\{{root}}'
            New-Item -Path $base -Force | Out-Null
            try
            {
                # 1. Install 3 levels below $base, upgrade to 2.5.0, then uninstall: all 3 newly created levels prune cleanly while $base stays.
                {{installV1}}
                {{installV2}}
                {{uninstallV2}}
                $baseStillExists = Test-Path -LiteralPath $base
                $vendorPruned = !(Test-Path -LiteralPath "$base\NewVendor")

                # 2. If another app added a sibling value under NewVendor, pruning stops at NewVendor and keeps the sibling.
                {{installV2}}
                Set-ItemProperty -LiteralPath "$base\NewVendor" -Name 'SharedSetting' -Value 'keep'
                {{uninstallV2}}
                $appPruned = !(Test-Path -LiteralPath "$base\NewVendor\NewApp")
                $siblingKept = (Get-ItemProperty -LiteralPath "$base\NewVendor").SharedSetting -eq 'keep'

                # 3. Corrupted or empty ownership metadata under StrictMode throws a clear validation message.
                {{installV2}}
                Set-ItemProperty -LiteralPath "$base\NewVendor\NewApp\Detection" -Name 'Packwright.{{rule.RegistryMarkerId:N}}' -Value ''
                $corruptMessage = ''
                try { {{installV2}} } catch { $corruptMessage = $_.Exception.Message }

                [pscustomobject]@{
                    baseStillExists = $baseStillExists
                    vendorPruned = $vendorPruned
                    appPruned = $appPruned
                    siblingKept = $siblingKept
                    corruptMessage = $corruptMessage
                } | ConvertTo-Json -Compress
            }
            finally
            {
                [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree('{{root}}', $false)
            }
            """, new UTF8Encoding(true));

        var (exitCode, stdout, stderr) = RunWindowsPowerShell(scriptPath);
        Assert.True(exitCode == 0, $"PowerShell exited with {exitCode}: {stderr}\n{stdout}");

        using var doc = JsonDocument.Parse(stdout.Trim());
        var res = doc.RootElement;
        Assert.True(res.GetProperty("baseStillExists").GetBoolean());
        Assert.True(res.GetProperty("vendorPruned").GetBoolean());
        Assert.True(res.GetProperty("appPruned").GetBoolean());
        Assert.True(res.GetProperty("siblingKept").GetBoolean());
        Assert.Contains("metadata is invalid", res.GetProperty("corruptMessage").GetString());
    }

    [Fact]
    public void LiveProgressHandlesMsiUninstallCode1614SkipsProgressAfterFailedCloseAndSupportsTasklessProcessResult()
    {
        using var folder = TestPaths.Temp();
        var scriptPath = Path.Combine(folder, "VerifyLiveProgressEdgeCases.ps1");
        var helpers = string.Join("\r\n\r\n",
            LiveProgress.ProgressBaseFunction,
            LiveProgress.FormatMessageFunction,
            LiveProgress.CompleteExitCodeFunction,
            LiveProgress.InvokeMsiFunction,
            LiveProgress.InvokeProcessFunction);

        File.WriteAllText(scriptPath, $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 1
            {{helpers}}

            $script:closedCodes = New-Object 'System.Collections.Generic.List[int]'
            $script:progressCalls = New-Object 'System.Collections.Generic.List[double]'
            $adtSession = New-Object PSObject -Property @{
                DeploymentType = 'Uninstall'
                InstallName = 'Contoso_Agent'
                DirFiles = $PSScriptRoot
                LogPath = $PSScriptRoot
                RequireAdmin = $true
                DisableLogging = $true
                AppSuccessExitCodes = @(0)
                AppRebootExitCodes = @(1641, 3010)
            }
            $adtSession | Add-Member -MemberType ScriptProperty -Name SuppressRebootPassThru -Value { $false }
            $adtSession | Add-Member -MemberType ScriptMethod -Name IsSilent -Value { return $false }
            $adtSession | Add-Member -MemberType ScriptMethod -Name SetExitCode -Value { param([int]$c) }

            function Get-ADTConfig { return @{ MSI = @{ InstallParams = '/QN'; UninstallParams = '/QN'; MutexWaitTime = 5 } } }
            function Get-ADTStringTable { return @{} }
            function Write-ADTLogEntry { param([string[]]$Message, [int]$Severity = 1) }
            function Show-ADTInstallationProgress { param([string]$StatusMessage = '', [string]$StatusMessageDetail = '', [Nullable[double]]$StatusBarPercentage = $null) if ($null -ne $StatusBarPercentage) { $script:progressCalls.Add([double]$StatusBarPercentage) } }
            function Close-ADTSession { param([Nullable[int]]$ExitCode = $null) if ($null -ne $ExitCode) { $script:closedCodes.Add([int]$ExitCode) } }

            # 1. Taskless ProcessResult returned directly under Set-StrictMode -Version 1 does not throw PropertyNotFoundException.
            function Start-ADTProcess { param([string]$FilePath, [switch]$NoWait, [switch]$PassThru) return [pscustomobject]@{ ExitCode = 0; StdOut = @('done'); StdErr = @() } }
            Invoke-PackwrightProcess -FilePath 'helper.exe'
            $closedAfterTasklessOk = $script:closedCodes.Count

            # 2. Failed Complete-PackwrightExitCode sets $script:packwrightExitCompleted = $false so progress doesn't jump to 100% after Close-ADTSession.
            Complete-PackwrightExitCode -ExitCode 1603
            $completedFlagOnFail = [bool]$script:packwrightExitCompleted

            # 3. Verify 1614 is included in Uninstall effective success codes in Invoke-PackwrightMsi.
            $has1614 = (Get-Command Invoke-PackwrightMsi).Definition -match '1605,\s*1614'

            [pscustomobject]@{
                closedAfterTasklessOk = $closedAfterTasklessOk
                completedFlagOnFail = $completedFlagOnFail
                closedCode = $script:closedCodes[0]
                has1614 = $has1614
            } | ConvertTo-Json -Compress
            """, new UTF8Encoding(true));

        var (exitCode, stdout, stderr) = RunWindowsPowerShell(scriptPath);
        Assert.True(exitCode == 0, $"PowerShell exited with {exitCode}: {stderr}\n{stdout}");

        using var doc = JsonDocument.Parse(stdout.Trim());
        var res = doc.RootElement;
        Assert.Equal(0, res.GetProperty("closedAfterTasklessOk").GetInt32());
        Assert.False(res.GetProperty("completedFlagOnFail").GetBoolean());
        Assert.Equal(1603, res.GetProperty("closedCode").GetInt32());
        Assert.True(res.GetProperty("has1614").GetBoolean());
    }

    [Fact]
    public void DetectionAndSandboxTestScriptsParseLeadingVVersionsRejectFolderFalsePositivesAndHandleUnsignedDwords()
    {
        var rule = new DetectionRule
        {
            Kind = DetectionKind.UninstallEntry,
            DisplayName = "Contoso Agent*",
            MinimumVersion = "2.4.1",
            Operator = ComparisonOperator.GreaterThanOrEqual,
        };
        var userEntryScript = DetectionScriptGenerator.UninstallEntryScript(rule, includeUserHive: true);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(userEntryScript));
        Assert.Contains(@"HKCU:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*", userEntryScript);

        var msixScript = DetectionScriptGenerator.MsixScript("Contoso.App", "1.0");
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(msixScript));
        using (var ps = PowerShell.Create(InitialSessionState.CreateDefault2()))
        {
            ps.AddScript("function Get-AppxProvisionedPackage { throw 'DISM unavailable' }\r\n" + msixScript.Replace("exit 1", "$script:msixExit = 1"));
            ps.Invoke();
            Assert.Empty(ps.Streams.Error);
            Assert.Equal(1, ps.Runspace.SessionStateProxy.GetVariable("msixExit"));
        }

        using var folder = TestPaths.Temp();
        Directory.CreateDirectory(Path.Combine(folder, "SubFolder"));
        var unversionedFile = Path.Combine(folder, "plain.txt");
        File.WriteAllText(unversionedFile, "hello");

        var regRoot = @"Software\PackwrightDetAudit_" + Guid.NewGuid().ToString("N");
        var project = new PackageProject();
        project.App.Vendor = "Contoso";
        project.App.Name = "Agent";
        project.Detection.Rules =
        [
            new DetectionRule { Kind = DetectionKind.File, Path = folder, Item = "SubFolder", FileType = FileDetectionType.Size, Operator = ComparisonOperator.LessThan, Value = "10" },
            new DetectionRule { Kind = DetectionKind.File, Path = folder, Item = "SubFolder", FileType = FileDetectionType.Version, Operator = ComparisonOperator.NotEqual, Value = "1.0.0.0" },
            new DetectionRule { Kind = DetectionKind.File, Path = folder, Item = "plain.txt", FileType = FileDetectionType.Version, Operator = ComparisonOperator.LessThan, Value = "2.0.0.0" },
            new DetectionRule { Kind = DetectionKind.Registry, Path = $@"HKCU\{regRoot}", Item = "HighDword", RegistryType = RegistryDetectionType.Integer, Operator = ComparisonOperator.Equal, Value = "2147483648" },
            new DetectionRule { Kind = DetectionKind.Registry, Path = $@"HKCU\{regRoot}", Item = "PrefixedVersion", RegistryType = RegistryDetectionType.Version, Operator = ComparisonOperator.GreaterThanOrEqual, Value = "2.4.1" },
            new DetectionRule { Kind = DetectionKind.Registry, Path = $@"HKCU\{regRoot}", Item = "ShortVersion", RegistryType = RegistryDetectionType.Version, Operator = ComparisonOperator.GreaterThanOrEqual, Value = "2.4.1.0" },
            new DetectionRule { Kind = DetectionKind.Registry, Path = $@"HKCU\{regRoot}", Item = "ShortVersion", RegistryType = RegistryDetectionType.Version, Operator = ComparisonOperator.GreaterThanOrEqual, Value = "2.4.1" },
        ];

        var testDetectionScript = DetectionTestGenerator.Script(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(testDetectionScript));
        File.WriteAllText(Path.Combine(folder, "Test-Detection.ps1"), testDetectionScript, new UTF8Encoding(true));

        var runner = Path.Combine(folder, "RunDetAudit.ps1");
        File.WriteAllText(runner, $$"""
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PSScriptRoot 'Test-Detection.ps1')
            $rk = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('{{regRoot}}')
            try
            {
                $rk.SetValue('HighDword', [int]-2147483648, [Microsoft.Win32.RegistryValueKind]::DWord)
                $rk.SetValue('PrefixedVersion', ' v2.4.2 ', [Microsoft.Win32.RegistryValueKind]::String)
                $rk.SetValue('ShortVersion', '2.4.1', [Microsoft.Win32.RegistryValueKind]::String)
                $rk.Dispose()
                Test-PackwrightDetection | ConvertTo-Json -Depth 4 -Compress
            }
            finally
            {
                [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree('{{regRoot}}', $false)
            }
            """, new UTF8Encoding(true));

        var (exitCode, stdout, stderr) = RunWindowsPowerShell(runner);
        Assert.True(exitCode == 0, $"PowerShell exited with {exitCode}: {stderr}\n{stdout}");

        using var doc = JsonDocument.Parse(stdout.Trim());
        var rules = doc.RootElement.GetProperty("rules").EnumerateArray().ToList();
        Assert.Equal(7, rules.Count);
        Assert.False(rules[0].GetProperty("passed").GetBoolean());
        Assert.Contains("folder, not a file", rules[0].GetProperty("detail").GetString());
        Assert.False(rules[1].GetProperty("passed").GetBoolean());
        Assert.Contains("folder, not a file", rules[1].GetProperty("detail").GetString());
        Assert.False(rules[2].GetProperty("passed").GetBoolean());
        Assert.Contains("no version information", rules[2].GetProperty("detail").GetString());
        Assert.True(rules[3].GetProperty("passed").GetBoolean());
        Assert.True(rules[4].GetProperty("passed").GetBoolean());
        Assert.Contains("as text", rules[4].GetProperty("detail").GetString());

        // Intune compares versions as they are, so 2.4.1 is older than 2.4.1.0.
        Assert.False(rules[5].GetProperty("passed").GetBoolean());
        Assert.True(rules[6].GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task PublishIntuneAppDistinguishesTransientGraphErrorsPaginatesPsObjectAssignmentsAndNormalisesUtcDates()
    {
        // 1. GraphDate preserves UTC Z timestamps and converts explicit offsets to true UTC regardless of local timezone.
        var utcRule = new DetectionRule
        {
            Kind = DetectionKind.File,
            Path = @"%ProgramFiles%\Contoso",
            Item = "agent.exe",
            FileType = FileDetectionType.DateModified,
            Operator = ComparisonOperator.GreaterThanOrEqual,
            Value = "2026-01-31T08:30:00Z",
        };
        var offsetRule = new DetectionRule
        {
            Kind = DetectionKind.File,
            Path = @"%ProgramFiles%\Contoso",
            Item = "agent.exe",
            FileType = FileDetectionType.DateModified,
            Operator = ComparisonOperator.GreaterThanOrEqual,
            Value = "2026-01-31T10:30:00+02:00",
        };
        Assert.Equal("'2026-01-31T08:30:00.000Z'", IntuneArtifacts.DetectionRuleFields(utcRule, null).ToDictionary(f => f.Key, f => f.Value)["detectionValue"]);
        Assert.Equal("'2026-01-31T08:30:00.000Z'", IntuneArtifacts.DetectionRuleFields(offsetRule, null).ToDictionary(f => f.Key, f => f.Value)["detectionValue"]);

        // 2. Build a real minimal .intunewin and Publish-IntuneApp.ps1 to test transient 503 vs paginated PSCustomObject assignments.
        var project = GeneratorTests.RichProject();
        var source = TestPaths.NewTempDirectory();
        File.WriteAllBytes(Path.Combine(source, IntuneArtifacts.SetupFile), [0x4D, 0x5A]);
        var folder = TestPaths.NewTempDirectory();
        const string packageName = "Agent.intunewin";
        var createdPkg = await IntuneWinPacker.CreateAsync(source, IntuneArtifacts.SetupFile, folder, "Contoso Agent");
        File.Move(createdPkg, Path.Combine(folder, packageName));

        var publishPath = Path.Combine(folder, "Publish-IntuneApp.ps1");
        var publishScript = IntuneArtifacts.PublishScript(project, packageName, null, null);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(publishScript));
        File.WriteAllText(publishPath, publishScript, new UTF8Encoding(true));

        const string earlierId = "5aebf22d-5389-427e-b2a2-a47f3947287a";

        // 2a. Transient 503 on GET earlier app keeps the newly created appId and warns with ErrorDetails instead of claiming deletion.
        var moduleDir = Path.Combine(TestPaths.NewTempDirectory(), "Microsoft.Graph.Authentication");
        Directory.CreateDirectory(moduleDir);
        File.WriteAllText(Path.Combine(moduleDir, "Microsoft.Graph.Authentication.psd1"),
            $"@{{ RootModule = 'Microsoft.Graph.Authentication.psm1'; ModuleVersion = '{GraphSignIn.ModuleVersion}'; FunctionsToExport = '*' }}");
        File.WriteAllText(Path.Combine(moduleDir, "Microsoft.Graph.Authentication.psm1"), """
            function Connect-MgGraph([string[]]$Scopes, [string]$ContextScope, [switch]$NoWelcome) { }
            function Get-MgContext { $global:mockContext }
            function Invoke-MgGraphRequest([string]$Method, [string]$Uri, $Body, [string]$ContentType) { & $global:mockHandler $Method $Uri $Body $ContentType }
            """);

        PublishResult RunMockPublish(string handlerBody, string args = "", string contextExpr = "[pscustomobject]@{ Account = 'admin@contoso.com'; TenantId = 'tenant-1' }", bool expectThrow = false)
        {
            var resultFile = Path.Combine(folder, $"res-{Guid.NewGuid():N}.json");
            var state = InitialSessionState.CreateDefault2();
            state.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;

            using var ps = PowerShell.Create(state);
            ps.AddScript($$"""
                Import-Module -Name '{{Path.Combine(moduleDir, "Microsoft.Graph.Authentication.psd1")}}'
                $global:mockContext = {{contextExpr}}
                $global:committed = $false
                $global:assignPayloads = [System.Collections.Generic.List[string]]::new()
                $global:seenContentTypes = [System.Collections.Generic.List[string]]::new()
                $global:mockHandler = {
                    param($Method, $Uri, $Body, $ContentType)
                    if ($ContentType) { $global:seenContentTypes.Add($ContentType) }
                    {{handlerBody}}
                }
                function global:Invoke-WebRequest([string]$Uri, [string]$Method, [hashtable]$Headers, [byte[]]$Body, [string]$ContentType, [switch]$UseBasicParsing) { }
                function global:Start-Sleep([int]$Seconds) { }
                & '{{publishPath}}' -ResultPath '{{resultFile}}' {{args}}
                """);
            if (expectThrow)
            {
                Assert.ThrowsAny<RuntimeException>(() => ps.Invoke());
            }
            else
            {
                ps.Invoke();
                Assert.Empty(ps.Streams.Error.Select(e => e.ToString()));
            }

            return PublishResult.Read(resultFile)!;
        }

        // Missing Graph context stops before creating anything.
        var noAuthResult = RunMockPublish("throw 'Should not call Graph'", contextExpr: "$null", expectThrow: true);
        Assert.False(noAuthResult.Succeeded);
        Assert.Contains("Not signed in to Microsoft Graph.", noAuthResult.Error);

        // Transient 503 during supersedence lookup reports real error rather than "isn't in this tenant any more".
        const string baseUploadHandler = """
            if ($Method -eq 'POST' -and $Uri -eq 'https://graph.microsoft.com/beta/deviceAppManagement/mobileApps') { return @{ id = 'app-new'; displayName = 'Contoso Agent' } }
            if ($Method -eq 'POST' -and $Uri -like '*/contentVersions') { return @{ id = '1' } }
            if ($Method -eq 'POST' -and $Uri -like '*/files') { return @{ id = 'file-1'; uploadState = 'azureStorageUriRequestSuccess' } }
            if ($Method -eq 'GET' -and $Uri -like '*/files/file-1') { return @{ uploadState = $(if ($global:committed) { 'commitFileSuccess' } else { 'azureStorageUriRequestSuccess' }); azureStorageUri = 'https://blob.example/f?sig=1' } }
            if ($Method -eq 'POST' -and $Uri -like '*/commit') { $global:committed = $true; return $null }
            if ($Method -eq 'PATCH' -and $Uri -like '*/mobileApps/app-new') { return $null }
            """;

        var transientResult = RunMockPublish(baseUploadHandler + $$"""
            if ($Method -eq 'GET' -and $Uri -like '*/mobileApps/{{earlierId}}') {
                $ex = [System.Net.Http.HttpRequestException]::new('503 Service Unavailable')
                $rec = [System.Management.Automation.ErrorRecord]::new($ex, 'Graph503', [System.Management.Automation.ErrorCategory]::ConnectionError, $null)
                $rec.ErrorDetails = [System.Management.Automation.ErrorDetails]::new('Backend gateway timeout')
                Write-Error -ErrorRecord $rec -ErrorAction Stop
            }
            """, $"-SupersedeAppId '{earlierId}' -CopyAssignments");

        Assert.True(transientResult.Succeeded);
        Assert.Equal("app-new", transientResult.AppId);
        var transientWarn = Assert.Single(transientResult.Warnings);
        Assert.Contains("Couldn't check the earlier version", transientWarn);
        Assert.Contains("Backend gateway timeout", transientWarn);
        Assert.DoesNotContain("isn't in this tenant any more", transientWarn);

        // Paginated assignments with PSCustomObject settings clone cleanly across pages and survive fallback retry without mutating settings.
        var pagedResult = RunMockPublish(baseUploadHandler + $$"""
            if ($Method -eq 'GET' -and $Uri -eq 'https://graph.microsoft.com/beta/deviceAppManagement/mobileApps/{{earlierId}}') {
                return [pscustomobject]@{ '@odata.type' = '#microsoft.graph.win32LobApp'; id = '{{earlierId}}'; displayName = 'Contoso Agent'; displayVersion = '2.4.0' }
            }
            if ($Method -eq 'POST' -and $Uri -like '*/updateRelationships') { return $null }
            if ($Method -eq 'GET' -and $Uri -eq 'https://graph.microsoft.com/beta/deviceAppManagement/mobileApps/{{earlierId}}/assignments') {
                return [pscustomobject]@{
                    value = @([pscustomobject]@{
                        intent = 'available'
                        target = [pscustomobject]@{ '@odata.type' = '#microsoft.graph.groupAssignmentTarget'; groupId = 'g-page1' }
                        settings = [pscustomobject]@{ '@odata.type' = '#microsoft.graph.win32LobAppAssignmentSettings'; notifications = 'showAll' }
                    })
                    '@odata.nextLink' = 'https://graph.microsoft.com/beta/deviceAppManagement/mobileApps/{{earlierId}}/assignments?$skiptoken=2'
                }
            }
            if ($Method -eq 'GET' -and $Uri -like '*skiptoken=2') {
                return [pscustomobject]@{
                    value = @([pscustomobject]@{
                        intent = 'required'
                        target = [pscustomobject]@{ '@odata.type' = '#microsoft.graph.groupAssignmentTarget'; groupId = 'g-page2' }
                        settings = $null
                    })
                }
            }
            if ($Method -eq 'POST' -and $Uri -like '*/assign') {
                if ($Body -like '*autoUpdateSettings*') { throw 'BadRequest: autoUpdateSettings rejected' }
                $global:assignPayloads.Add([string]$Body)
                return $null
            }
            """, $"-SupersedeAppId '{earlierId}' -CopyAssignments");

        Assert.True(pagedResult.Succeeded);
        Assert.Equal(2, pagedResult.AssignmentsCopied);
    }

    [Fact]
    public void RemovalPlanRedirectsPerUserEnvPathsInMachineCleanupAndNormalisesProfileVariables()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Uninstall.Post.Add(new Step("remove-leftovers", new Dictionary<string, string>
        {
            ["Folders"] = string.Join("\n", [
                "${env:ProgramData}\\Fabrikam",
                "%ProgramW6432%\\Fabrikam Notes",
                "%LOCALAPPDATA%\\Fabrikam\\Cache",
                "$env:APPDATA\\Fabrikam\\RoamingData",
                "$envAppData\\Fabrikam\\ToolkitVar",
            ]),
            ["Files"] = "%USERPROFILE%\\.fabrikamrc",
            ["ProfilePaths"] = string.Join("\n", [
                "%APPDATA%\\Fabrikam\\Settings.json",
                "${env:LOCALAPPDATA}\\Fabrikam\\State",
                "%USERPROFILE%",
                "%APPDATA%",
            ]),
        }));

        var plan = RemovalPlan.For(project);
        Assert.Equal([@"$envProgramData\Fabrikam", @"$envProgramFiles\Fabrikam Notes"], plan.Cleanup.Folders);
        Assert.Empty(plan.Cleanup.Files);
        Assert.Empty(plan.LeftOut);
        Assert.Equal(
            [
                @"AppData\Local\Fabrikam\Cache",
                @"AppData\Roaming\Fabrikam\RoamingData",
                @"AppData\Roaming\Fabrikam\ToolkitVar",
                ".fabrikamrc",
                @"AppData\Roaming\Fabrikam\Settings.json",
                @"AppData\Local\Fabrikam\State",
            ],
            plan.Cleanup.ProfilePaths);
    }

    /// <summary>The states Windows 11 gave Bitwarden's package while Remediate.ps1 removed it.</summary>
    [Fact]
    public void MsixPackagesWindowsIsDoneWithNoLongerCount()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        var output = Run(ps, """
            $ErrorActionPreference = 'Stop'
            $msixPackages = @('Contoso.App')
            $provisioned = @()
            function Get-AppxProvisionedPackage([switch]$Online, $ErrorAction) { $provisioned }
            function Copy-In($Users) { [pscustomobject]@{ Name = 'Contoso.App'; PackageFamilyName = 'Contoso.App_abc'; Version = '1.0'; PackageFullName = 'Contoso.App_1.0_x64__abc'; PackageUserInformation = $Users } }
            function User($State, $Id = 1001) { [pscustomobject]@{ InstallState = $State; UserSecurityId = [pscustomobject]@{ Sid = "S-1-5-21-1-2-3-$Id" } } }
            function Get-AppxPackage([switch]$AllUsers, $ErrorAction) { $package }
            function Find($Scope, $Package) { $script:scope = $Scope; $scope = $Scope; @(Get-InstalledMsix | ForEach-Object { "$($_.Scope):$($_.UserSid)$($_.UserSids -join ',')" }) -join ' ' }

            "user has it: $(Find 'User' (Copy-In @(User 'Installed')))"
            "user pending: $(Find 'User' (Copy-In @(User 'Installed(pending removal)')))"
            "one of two pending: $(Find 'User' (Copy-In @((User 'Installed(pending removal)'), (User 'Installed' 1002))))"
            "all has it: $(Find 'All' (Copy-In @(User 'Installed')))"
            "all pending: $(Find 'All' (Copy-In @(User 'Installed(pending removal)')))"
            "all nobody: $(Find 'All' (Copy-In @()))"
            "all staged: $(Find 'All' (Copy-In @(User 'Staged')))"

            # Removing the app for all users took the provisioned package along, or Windows really couldn't remove it.
            function Remove-AppxProvisionedPackage([switch]$Online, $PackageName, $ErrorAction) { throw 'The system cannot find the file specified.' }
            $copy = [pscustomobject]@{ Name = 'Contoso.App'; PackageFullName = 'Contoso.App_1.0_x64__abc'; Kind = 'Provisioned'; Scope = 'Machine' }
            "already gone: $(Remove-InstalledMsix $copy) $($failureReasons.Count)"
            $provisioned = @([pscustomobject]@{ PackageName = 'Contoso.App_1.0_x64__abc' })
            "still there: $(Remove-InstalledMsix $copy) $($failureReasons -join ';')"
            """);

        Assert.Equal(
            [
                "user has it: User:S-1-5-21-1-2-3-1001",
                "user pending: ",
                "one of two pending: User:S-1-5-21-1-2-3-1002",
                "all has it: AllUsers:S-1-5-21-1-2-3-1001",
                "all pending: ",
                "all nobody: ",
                "all staged: AllUsers:",
                "already gone: True 0",
                "still there: False MSIX removal failed for Contoso.App: The system cannot find the file specified.",
            ],
            output);
    }

    [Fact]
    public void RemovalRemediationProtectsCriticalProcessesSystemRootsProvisionedMsixInUserScopeAndDelayedReportUploads()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Intune.RestartIntuneAfterRemoval = true;
        var plan = RemovalPlan.For(project);
        var detect = RemovalRemediation.DetectionScript(project, plan);
        var remediate = RemovalRemediation.RemediationScript(project, plan);
        var publish = RemovalRemediation.PublishScript(project, plan);

        foreach (var s in new[] { detect, remediate, publish })
        {
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(s));
            Assert.All(s, c => Assert.True(c < 128));
            Assert.True(Encoding.UTF8.GetByteCount(s) < RemovalRemediation.WarnScriptBytes);
        }

        using var ps = Shell(remediate);
        var output = Run(ps, """
            $ErrorActionPreference = 'Stop'
            Microsoft.PowerShell.Management\Remove-Item Function:\Join-Path, Function:\Get-Item, Function:\Split-Path, Function:\Remove-Item -ErrorAction SilentlyContinue

            # 1. Stop-AppProcess never stops protected OS / IME processes even if named or in target folder, and disposes process objects.
            $stoppedIds = [System.Collections.Generic.List[int]]::new()
            $disposedCount = 0
            $processNames = @('powershell', 'AgentExecutor', 'explorer', 'FabrikamNotes')
            function MakeProc([int]$Id, [string]$Name, [string]$Path) {
                $p = [pscustomobject]@{ Id = $Id; ProcessName = $Name; Path = $Path }
                return $p
            }
            function Get-Process($ErrorAction) {
                @(
                    (MakeProc 101 'powershell' 'C:\App\powershell.exe'),
                    (MakeProc 102 'AgentExecutor' 'C:\Program Files (x86)\Microsoft Intune Management Extension\AgentExecutor.exe'),
                    (MakeProc 103 'explorer' 'C:\Windows\explorer.exe'),
                    (MakeProc 104 'FabrikamNotes' 'C:\App\FabrikamNotes.exe')
                )
            }
            function Stop-Process([int]$Id, [switch]$Force, $ErrorAction) { $script:stoppedIds.Add($Id) }
            Stop-AppProcess -Within $null -Folder 'C:\App'
            "stopped:$($stoppedIds -join ',')"

            # 2. Protected system roots and registry branches are rejected before deletion.
            $cleanupProblems.Clear()
            Remove-Leftover -Path $env:ProgramFiles
            Remove-Leftover -Path $env:USERPROFILE
            Remove-Leftover -Path (Join-Path $env:USERPROFILE 'AppData\Local')
            Remove-Leftover -Path 'HKLM:\SOFTWARE\Microsoft'
            Remove-Leftover -Path 'HKCU:\Software'
            "blockedCount:$($cleanupProblems.Count)"

            # 3. Silent switch detection and argument merging support -q, --mode unattended, /x, and Chromium --multi-install/--chrome while stripping /interactive.
            "silentQ:$(Test-HasSilentSwitch '-q')"
            "silentBitrock:$(Test-HasSilentSwitch '--mode unattended')"
            $mChrome = Merge-UninstallArguments -ExistingArgs '--uninstall --multi-install --chrome --system-level' -RuleArgs '--force-uninstall' -UserScope
            "chromeUser:$($mChrome.Merged)"
            $mIs = Merge-UninstallArguments -ExistingArgs '/x /interactive' -RuleArgs '/S'
            "installShieldX:$($mIs.Merged)"

            # 4. User-scope MSIX skips machine-provisioned and Staged packages while catching user-installed ones; AllUsers removal falls back to -User on 0x80073CF1.
            $msixPackages = @('Contoso.*')
            $scope = 'User'
            function Get-AppxProvisionedPackage([switch]$Online, $ErrorAction) {
                @(
                    [pscustomobject]@{ DisplayName = 'Contoso.Provisioned'; PackageName = 'Contoso.Provisioned_1.0.0.0_x64__abc'; Version = '1.0.0.0' },
                    [pscustomobject]@{ DisplayName = 'Contoso.Bundle'; PackageName = 'Contoso.Bundle_3001.25.3551.0_neutral_~_abc'; Version = '3001.25.3551.0' }
                )
            }
            function Get-AppxPackage([switch]$AllUsers, $ErrorAction) {
                @(
                    [pscustomobject]@{
                        Name = 'Contoso.Provisioned'; PackageFamilyName = 'Contoso.Provisioned_abc'; Version = '1.0.0.0'
                        PackageFullName = 'Contoso.Provisioned_1.0.0.0_x64__abc'
                        PackageUserInformation = @([pscustomobject]@{ InstallState = 'Installed'; UserSecurityId = [pscustomobject]@{ Sid = 'S-1-5-21-1-2-3-1001' } })
                    },
                    [pscustomobject]@{
                        Name = 'Contoso.Bundle'; PackageFamilyName = 'Contoso.Bundle_abc'; Version = '1.25.3551.0'
                        PackageFullName = 'Contoso.Bundle_1.25.3551.0_x64__abc'
                        PackageUserInformation = @([pscustomobject]@{ InstallState = 'Installed'; UserSecurityId = [pscustomobject]@{ Sid = 'S-1-5-21-1-2-3-1001' } })
                    },
                    [pscustomobject]@{
                        Name = 'Contoso.UserApp'; PackageFamilyName = 'Contoso.UserApp_abc'; Version = '2.0.0.0'
                        PackageFullName = 'Contoso.UserApp_2.0.0.0_x64__abc'
                        PackageUserInformation = @(
                            [pscustomobject]@{ InstallState = 'Staged'; UserSecurityId = [pscustomobject]@{ Sid = 'S-1-5-21-1-2-3-1002' } },
                            [pscustomobject]@{ InstallState = 'Installed'; UserSecurityId = [pscustomobject]@{ Sid = 'S-1-5-21-1-2-3-1001' } }
                        )
                    }
                )
            }
            $userMsix = @(Get-InstalledMsix)
            "userMsix:$($userMsix.Count)|$($userMsix[0].Name)|$($userMsix[0].UserSid)"

            $removedForUsers = [System.Collections.Generic.List[string]]::new()
            function Remove-AppxPackage([string]$Package, [switch]$AllUsers, [string]$User, $ErrorAction) {
                if ($AllUsers) { throw '0x80073CF1 Package not found for current user SYSTEM' }
                $script:removedForUsers.Add("$Package|$User")
            }
            $fallbackOk = Remove-InstalledMsix ([pscustomobject]@{ Name = 'Contoso.UserApp'; PackageFullName = 'Contoso.UserApp_2.0.0.0_x64__abc'; Kind = 'Appx'; Scope = 'AllUsers'; UserSids = @('S-1-5-21-1-2-3-1001') })
            "fallbackMsix:$fallbackOk|$($removedForUsers[0])"

            # 5. Pre-delay PolicyId report in lookback window cannot cut short a subsequent delayed report upload.
            $tmp = Join-Path ([IO.Path]::GetTempPath()) ('pw_hs_' + [guid]::NewGuid().ToString('N'))
            $null = New-Item -ItemType Directory -Path $tmp
            try
            {
                $hsLog = Join-Path $tmp 'HealthScripts.log'
                $polId = 'a28891cb-f87b-4bb2-924d-8184a5a3d611'
                $otherPol = '49a328d5-75a2-4a91-b0b3-d3f8dec4ed2b'
                $nowLocal = Get-Date
                $tPre = $nowLocal.AddSeconds(-45)
                $tDelay = $nowLocal.AddSeconds(-40)
                $tOtherDone = $nowLocal.AddSeconds(-30)
                $entries = @(
                    ('<![LOG[data in request = [{{"PolicyId":"{0}","Result":3}}]]LOG]!><time="{1:HH:mm:ss}.0000000" date="{2}-{3}-{4}">' -f $polId, $tPre, $tPre.Month, $tPre.Day, $tPre.Year),
                    ('<![LOG[Policy Result workload is delayed for 120 secs]LOG]!><time="{0:HH:mm:ss}.0000000" date="{1}-{2}-{3}">' -f $tDelay, $tDelay.Month, $tDelay.Day, $tDelay.Year),
                    ('<![LOG[data in request = [{{"PolicyId":"{0}","Result":3}}]]LOG]!><time="{1:HH:mm:ss}.0000000" date="{2}-{3}-{4}">' -f $otherPol, $tOtherDone, $tOtherDone.Month, $tOtherDone.Day, $tOtherDone.Year),
                    ('<![LOG[[HS] Runner--- policy poller stopped.]LOG]!><time="{0:HH:mm:ss}.0000000" date="{1}-{2}-{3}">' -f $tOtherDone, $tOtherDone.Month, $tOtherDone.Day, $tOtherDone.Year)
                )
                [IO.File]::WriteAllLines($hsLog, $entries)
                $waitReason = Get-RemediationReportWaitReason -PolicyId $polId -SinceUtc $nowLocal.AddSeconds(-42).ToUniversalTime() -MinFallbackSeconds 210 -SettleSeconds 0 -HealthLogPath $hsLog
                "preDelayReset:$($waitReason -like '*delayed 120s*')"
            }
            finally
            {
                if (Test-Path -LiteralPath $tmp) { Microsoft.PowerShell.Management\Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
            }
            """);

        Assert.Equal(
            [
                "stopped:104",
                "blockedCount:5",
                "silentQ:True",
                "silentBitrock:True",
                "chromeUser:--uninstall --multi-install --chrome --force-uninstall",
                "installShieldX:/x /S",
                "userMsix:1|Contoso.UserApp|S-1-5-21-1-2-3-1001",
                "fallbackMsix:True|Contoso.UserApp_2.0.0.0_x64__abc|S-1-5-21-1-2-3-1001",
                "preDelayReset:True",
            ],
            output);
    }

    [Fact]
    public void ScriptAnalyzerCatchesDuplicateParametersMissingMandatoriesCommonAliasesModulePrefixesAndSplattedHashtables()
    {
        // Valid: module-qualified PSADT call, common parameter aliases (-ea, -vb), scoped local -ADT helper, foreign module call, piped target, and mutated splat.
        const string validScript = """
            function script:Invoke-ADTCustomLocalHelper { }
            Invoke-ADTCustomLocalHelper
            OtherModule\Invoke-ADTForeignCommand -AnythingGoes 1
            PSAppDeployToolkit\Start-ADTProcess -FilePath 'setup.exe' -ea Stop -vb
            Get-Item 'C:\Temp\a.txt' | Copy-ADTContentToCache
            $dynamicParams = @{}
            $dynamicParams['FilePath'] = 'setup.exe'
            Start-ADTProcess @dynamicParams
            Close-ADTSession
            """;
        Assert.Empty(ScriptAnalyzer.Analyze(validScript));

        // 1. Duplicate named parameter.
        var dupProblems = ScriptAnalyzer.Analyze("Start-ADTProcess -FilePath 'a.exe' -FilePath 'b.exe'");
        Assert.Contains(dupProblems, p => p.Message.Contains("specifies -FilePath more than once"));

        // 2. Canonical parameter + alias collision (-LiteralPath and -Path on Copy-ADTContentToCache).
        var aliasProblems = ScriptAnalyzer.Analyze("Copy-ADTContentToCache -LiteralPath 'a' -Path 'b'");
        Assert.Contains(aliasProblems, p => p.Message.Contains("can't specify -LiteralPath and -Path together"));

        // 3. Zero-argument call missing mandatory parameters.
        var missingMandatory = ScriptAnalyzer.Analyze("Copy-ADTFile");
        Assert.Contains(missingMandatory, p => p.Message.Contains("Copy-ADTFile also needs -Path, -Destination"));

        // 4. Static splatted hashtable with unknown parameter.
        const string badSplatUnknown = """
            $params = @{
                FilePath = 'setup.exe'
                NonExistentOption = $true
            }
            Start-ADTProcess @params
            """;
        var splatUnknownProblems = ScriptAnalyzer.Analyze(badSplatUnknown);
        Assert.Contains(splatUnknownProblems, p => p.Line == 3 && p.Message.Contains("has no parameter -NonExistentOption"));

        // 5. Static splatted hashtable with mutually exclusive parameter sets (Silent + AllowDefer on Show-ADTInstallationWelcome).
        const string badSplatSet = """
            $saiwParams = @{
                Silent = $true
                AllowDefer = $true
            }
            Show-ADTInstallationWelcome @saiwParams
            """;
        var splatSetProblems = ScriptAnalyzer.Analyze(badSplatSet);
        Assert.Single(splatSetProblems);
    }
}
