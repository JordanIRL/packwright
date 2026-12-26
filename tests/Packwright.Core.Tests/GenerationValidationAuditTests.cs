using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Text;
using System.Text.Json;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Editing;
using Packwright.Core.Generation;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class GenerationValidationAuditTests
{
    private static readonly ScriptCommands Toolkit = new(PsadtCommandCatalog.Default, new HashSet<string>(), HasExtensions: false);

    private static readonly IReadOnlyList<Suggestion> Snippets =
        [.. SnippetExamples.All.Select(s => Suggestion.ForSnippet(s, isExample: true))];

    private static (int ExitCode, string StdOut, string StdErr) RunWindowsPowerShell(string scriptPath)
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

    // ------------------------------------------------------------------ Generation

    [Fact]
    public void SubexpressionsWithUsingOrConfigurationNeverTriggerRawParserModuleLookups()
    {
        const string uncUsing = @"$(using module \\contoso.invalid\share\Contoso.psd1)";
        const string malformedConfig = @"$(configuration = 1)";

        Assert.False(Ps.ContainsVariable(uncUsing));
        Assert.False(Ps.ContainsVariable(malformedConfig));

        var quotedUsing = Ps.Quote(uncUsing);
        var quotedConfig = Ps.Quote(malformedConfig);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(quotedUsing));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(quotedConfig));

        using var ps = PowerShell.Create();
        ps.AddScript($"{quotedUsing}\n{quotedConfig}");
        var output = ps.Invoke<string>().ToList();
        Assert.False(ps.HadErrors);
        Assert.Equal([uncUsing, malformedConfig], output);
    }

    [Fact]
    public void FormatCallWrapsBareVariableAndSubexpressionListsInArraysAndPreservesSmartQuotePairs()
    {
        var longDest = Ps.SingleQuote(@"C:\Program Files\Contoso\Enterprise\Deployment\Target\" + new string('a', 110));

        // 1. Bare variable mixed with a literal in a list parameter wraps in @(...) when splatted.
        var bareList = Ps.QuoteList(["$extraFiles", @"C:\Temp\readme.txt"], bare: true);
        var bareLines = StepEmitter.FormatCall("Copy-ADTFile", [("Path", bareList), ("Destination", longDest)]);
        var bareScript = string.Join("\r\n", bareLines);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(bareScript));
        Assert.Contains("Path = @($extraFiles, 'C:\\Temp\\readme.txt')", bareScript);

        // 2. Expandable strings containing inner double quotes inside $(...) still wrap in @(...) when splatted.
        var subexprList = Ps.QuoteList(
        [
            @"$(Join-Path $adtSession.DirFiles ""first.txt"")",
            @"$(Join-Path $adtSession.DirFiles ""second.txt"")",
        ]);
        var subexprLines = StepEmitter.FormatCall("Copy-ADTFile", [("Path", subexprList), ("Destination", longDest)]);
        var subexprScript = string.Join("\r\n", subexprLines);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(subexprScript));
        Assert.Contains("Path = @(", subexprScript);

        // 3. Two tokens delimited by smart single quotes with a newline are not misread as one single-quoted literal.
        var twoSmartQuoted = "'first\u2019, \u2018second\nline'";
        var smartLines = StepEmitter.FormatCall("Copy-ADTFile", [("Path", twoSmartQuoted), ("Destination", longDest)]);
        var smartScript = string.Join("\r\n", smartLines);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(smartScript));
        Assert.Contains("Path = @('first\u2019, \u2018second", smartScript);
    }

    [Theory]
    [InlineData(@"HKEY_LOCAL_MACHINE:\SOFTWARE\Contoso", @"HKLM:\SOFTWARE\Contoso")]
    [InlineData(@"HKEY_CURRENT_USER:\Software\Contoso", @"HKCU:\Software\Contoso")]
    [InlineData(@"HKEY_CLASSES_ROOT:\.pwproj", @"Registry::HKEY_CLASSES_ROOT\.pwproj")]
    [InlineData(@"HKEY_USERS:\.DEFAULT\Software", @"Registry::HKEY_USERS\.DEFAULT\Software")]
    [InlineData(@"Registry::HKEY_LOCAL_MACHINE:\SOFTWARE\Contoso", @"HKLM:\SOFTWARE\Contoso")]
    public void NormalizeRegistryProviderPathHandlesColonAfterFullHiveNames(string input, string expected)
    {
        Assert.Equal(expected, StepEmitter.NormalizeRegistryProviderPath(input));
    }

    [Fact]
    public void FirewallRuleHandlesLiteralPercentSignsCaseInsensitiveChoicesAndNullGroupCollisions()
    {
        var step = StepCatalog.Create("firewall-set");
        step.Set("RuleName", "Contoso Agent");
        step.Set("Program", @"C:\Apps\100% Ready - 50% Faster\Agent.exe");
        step.Set("Direction", " outbound ");
        step.Set("Action", "allow");
        step.Set("Profile", "domain,private");
        step.Set("Protocol", "tcp");
        step.Set("Port", "8443");
        step.Set("RemoteAddress", "any");

        Assert.Empty(FirewallRule.Errors(step));
        var emitted = string.Join("\r\n", FirewallRule.Emit(step));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(emitted));
        Assert.Contains("Direction = 'Outbound'", emitted);
        Assert.Contains("Profile = 'Domain,Private'", emitted);
        Assert.Contains("LocalPort = 'Any'", emitted);
        Assert.Contains("RemotePort = '8443'", emitted);

        using var ps = PowerShell.Create();
        ps.AddScript($$"""
            $ErrorActionPreference = 'Stop'
            $script:existing = @()
            $script:captured = ''
            function Get-NetFirewallRule { $script:existing }
            function New-NetFirewallRule { param($Program, $Direction, $Profile, $RemotePort) $script:captured = "created:$Program|$Direction|$Profile|$RemotePort" }
            function Set-NetFirewallRule { $script:captured = 'updated' }

            # 1. Path with two literal percent signs succeeds instead of being rejected as an unexpanded env var.
            & { {{emitted}} }
            $first = $script:captured

            # 2. Multiple rules where one has $null Group (not owned by Packwright) must be rejected.
            $script:existing = @(
                [pscustomobject]@{ Name = 'Packwright.Contoso Agent'; Group = $null },
                [pscustomobject]@{ Name = 'Packwright.Contoso Agent'; Group = 'Packwright' }
            )
            $rejected = $false
            try { & { {{emitted}} } } catch { if ($_.Exception.Message -like '*different application*') { $rejected = $true } }

            "$first|rejected=$rejected"
            """);
        var res = Assert.Single(ps.Invoke<string>());
        Assert.Equal(@"created:C:\Apps\100% Ready - 50% Faster\Agent.exe|Outbound|Domain,Private|8443|rejected=True", res);
    }

    [Fact]
    public void ManagedRegistryMarkerKeepsMultilineStringOnSingleLineAndPrunesFirstLevelSubkey()
    {
        var rule = new DetectionRule
        {
            Kind = DetectionKind.Registry,
            Path = @"HKCU\SOFTWARE\Contoso\Agent",
            Item = "Banner",
            RegistryType = RegistryDetectionType.String,
            Operator = ComparisonOperator.Equal,
            Value = "Line 1\r\nLine 2",
            RegistryMarkerId = Guid.NewGuid(),
        };

        var command = RegistryMarker.Command(rule, DeploymentType.Install);
        Assert.DoesNotContain('\n', command);
        Assert.DoesNotContain('\r', command);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(command));

        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Agent";
        project.App.Vendor = "Contoso";
        project.Intune.InstallExperience = "user";
        project.Detection.Rules.Add(rule);
        var generated = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(generated));

        using var folder = TestPaths.Temp();
        var topSubKey = "PackwrightTopMarker_" + Guid.NewGuid().ToString("N");
        var scriptPath = Path.Combine(folder, "VerifyTopSubkeyPrune.ps1");
        File.WriteAllText(scriptPath, $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 1
            {{RegistryMarker.Function}}
            try
            {
                Update-PackwrightRegistryEntry -Hive CurrentUser -View Registry64 -Path '{{topSubKey}}\Agent' -Name 'Banner' -Kind String -Data "Line 1`nLine 2" -Owner 'Packwright.11111111222233334444555566667777'
                $stored = (Get-ItemProperty -LiteralPath 'HKCU:\{{topSubKey}}\Agent').Banner
                Update-PackwrightRegistryEntry -Hive CurrentUser -View Registry64 -Path '{{topSubKey}}\Agent' -Name 'Banner' -Kind String -Data "Line 1`nLine 2" -Owner 'Packwright.11111111222233334444555566667777' -Remove
                $topGone = !(Test-Path -LiteralPath 'HKCU:\{{topSubKey}}')
                [pscustomobject]@{ stored = $stored; topGone = $topGone } | ConvertTo-Json -Compress
            }
            finally
            {
                [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree('{{topSubKey}}', $false)
            }
            """, new UTF8Encoding(true));

        var (exitCode, stdout, stderr) = RunWindowsPowerShell(scriptPath);
        Assert.True(exitCode == 0, $"PowerShell exited with {exitCode}: {stderr}\n{stdout}");
        using var doc = JsonDocument.Parse(stdout.Trim());
        Assert.Equal("Line 1\nLine 2", doc.RootElement.GetProperty("stored").GetString());
        Assert.True(doc.RootElement.GetProperty("topGone").GetBoolean());
    }

    [Fact]
    public void DetectionTestRedirectsExactProgramFilesRootTo32BitAndReportsNonNumericRegistryDataCleanly()
    {
        using var folder = TestPaths.Temp();
        var regRoot = @"Software\PackwrightDetInt_" + Guid.NewGuid().ToString("N");
        var pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\');
        var pf32 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\');

        var project = new PackageProject();
        project.App.Name = "Agent";
        project.Detection.Rules =
        [
            new DetectionRule
            {
                Kind = DetectionKind.File,
                Path = pf64,
                Item = @"Common Files\System",
                Check32BitOn64System = true,
                FileType = FileDetectionType.Exists,
            },
            new DetectionRule
            {
                Kind = DetectionKind.Registry,
                Path = $@"HKCU\{regRoot}",
                Item = "BuildNumber",
                RegistryType = RegistryDetectionType.Integer,
                Operator = ComparisonOperator.Equal,
                Value = "42",
            },
        ];

        var testScript = DetectionTestGenerator.Script(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(testScript));
        File.WriteAllText(Path.Combine(folder, "Test-Detection.ps1"), testScript, new UTF8Encoding(true));

        var runner = Path.Combine(folder, "RunDetCheck.ps1");
        File.WriteAllText(runner, $$"""
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PSScriptRoot 'Test-Detection.ps1')
            $expanded = Expand-PwPath -Path '{{pf64}}' -Use32Bit:$true
            $rk = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('{{regRoot}}')
            try
            {
                $rk.SetValue('BuildNumber', 'not-a-number', [Microsoft.Win32.RegistryValueKind]::String)
                $rk.Dispose()
                $det = Test-PackwrightDetection
                [pscustomobject]@{
                    expanded = $expanded
                    regPassed = $det.rules[1].passed
                    regDetail = $det.rules[1].detail
                } | ConvertTo-Json -Compress
            }
            finally
            {
                [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree('{{regRoot}}', $false)
            }
            """, new UTF8Encoding(true));

        var (exitCode, stdout, stderr) = RunWindowsPowerShell(runner);
        Assert.True(exitCode == 0, $"PowerShell exited with {exitCode}: {stderr}\n{stdout}");

        using var doc = JsonDocument.Parse(stdout.Trim());
        Assert.Equal(pf32, doc.RootElement.GetProperty("expanded").GetString(), ignoreCase: true);
        Assert.False(doc.RootElement.GetProperty("regPassed").GetBoolean());
        Assert.Contains("isn't a whole number", doc.RootElement.GetProperty("regDetail").GetString());
    }

    [Fact]
    public void UpgradeScriptHandlesUnclosedBracketsInDisplayVersionAndSkipsHkeyUsersEntriesInSystemContext()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Upgrade.Older = OlderVersionAction.Remove;
        project.Experience.InstallProgress.Enabled = false;
        var generated = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(generated));

        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.AddScript(UpgradeScript.Functions + "\n" + """
            Set-StrictMode -Version 1
            $ErrorActionPreference = 'Stop'
            $log = [System.Collections.Generic.List[string]]::new()
            $closed = [System.Collections.Generic.List[int]]::new()
            function Write-ADTLogEntry($Message, $Severity = 1) { $log.Add($Message) }
            function Close-ADTSession($ExitCode) { $closed.Add($ExitCode) }
            function Get-ADTApplication($Name, $NameMatch, $ProductCode)
            {
                if ($ProductCode) { return @() }
                @(
                    [pscustomobject]@{
                        DisplayName = 'Contoso Agent'
                        DisplayVersion = '2.3.0 [beta'
                        Publisher = 'Contoso Ltd.'
                        WindowsInstaller = $false
                        PSPath = 'Microsoft.PowerShell.Core\Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MachineCopy'
                    },
                    [pscustomobject]@{
                        DisplayName = 'Contoso Agent'
                        DisplayVersion = '1.0.0'
                        Publisher = 'Contoso Ltd.'
                        WindowsInstaller = $false
                        PSPath = 'Microsoft.PowerShell.Core\Registry::HKEY_USERS\S-1-5-21-1-2-3-1001\Software\Microsoft\Windows\CurrentVersion\Uninstall\UserCopy'
                    }
                )
            }

            $rule = @{
                Label = 'Contoso Agent'
                Name = '^Contoso Agent$'
                Publisher = '^\s*Contoso.*$'
                UpgradeCodes = @()
                ProductCodes = @()
                From = ''
                Below = '2.4.1'
                Older = 'Remove'
                Newer = 'Installer'
            }
            $toRemove = @(Get-PackwrightUpgradeApp -Rule @($rule))
            "$($closed.Count)|$($toRemove.Count)|$($toRemove[0].Text)"
            """);

        var result = Assert.Single(ps.Invoke<string>());
        Assert.Empty(ps.Streams.Error);
        Assert.Equal("0|1|Contoso Agent 2.3.0 [beta", result);
    }

    [Fact]
    public void LiveMsiWrapperFallsBackToStartAdtMsiProcessWhenArgumentsHaveUnbalancedQuotes()
    {
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        var helpers = string.Join("\r\n\r\n",
            LiveProgress.ProgressBaseFunction,
            LiveProgress.FormatMessageFunction,
            LiveProgress.CompleteExitCodeFunction,
            LiveProgress.InvokeMsiFunction);

        var file = TestPaths.Msi;
        ps.AddScript(helpers + "\n" + $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 1
            $script:fallbackCalled = $false
            $adtSession = [pscustomobject]@{ DirFiles = '{{Path.GetDirectoryName(file)}}'; DeploymentType = 'Install' }
            $adtSession | Add-Member -MemberType ScriptMethod -Name IsSilent -Value { $false }
            function Get-ADTConfig { @{ MSI = @{ InstallParams = '/QN' } } }
            function Start-ADTMsiProcess { $script:fallbackCalled = $true }
            Invoke-PackwrightMsi -Action Install -FilePath '{{file}}' -AdditionalArgumentList 'INSTALLDIR="C:\Unclosed'
            $script:fallbackCalled
            """);

        var fallback = Assert.Single(ps.Invoke<bool>());
        Assert.Empty(ps.Streams.Error);
        Assert.True(fallback);
    }

    [Fact]
    public void RemovalPlanRedirectsPerUserEmptyFoldersAndKeysAndRemediationDetectsEmptySharedProfileLeftovers()
    {
        var project = new PackageProject();
        project.App.Name = "Contoso Agent";
        project.App.Vendor = "Contoso";
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Contoso Agent" });
        project.Uninstall.Post.Add(new Step("remove-leftovers", new Dictionary<string, string>
        {
            ["EmptyFolders"] = string.Join("\n", [@"%APPDATA%\Contoso", @"$envLocalAppData\Contoso", @"$envProgramFiles\Contoso"]),
            ["EmptyKeys"] = string.Join("\n", [@"HKCU:\Software\Contoso", @"HKLM:\SOFTWARE\Contoso"]),
            ["ChildlessKeys"] = string.Join("\n", [@"HKCU\Software\Contoso\Agent", @"HKLM\SOFTWARE\Contoso\Agent"]),
            ["Services"] = "ContosoAgentSvc",
        }));

        var plan = RemovalPlan.For(project);
        Assert.Empty(plan.LeftOut);
        Assert.Equal([@"$envProgramFiles\Contoso"], plan.Cleanup.EmptyFolders);
        Assert.Equal([@"AppData\Roaming\Contoso", @"AppData\Local\Contoso"], plan.Cleanup.EmptyProfilePaths);
        Assert.Equal([@"HKLM:\SOFTWARE\Contoso"], plan.Cleanup.EmptyKeys);
        Assert.Equal([@"Software\Contoso"], plan.Cleanup.EmptyUserKeys);
        Assert.Equal([@"HKLM:\SOFTWARE\Contoso\Agent"], plan.Cleanup.ChildlessKeys);
        Assert.Equal([@"Software\Contoso\Agent"], plan.Cleanup.ChildlessUserKeys);

        var detect = RemovalRemediation.DetectionScript(project, plan);
        var remediate = RemovalRemediation.RemediationScript(project, plan);
        var publish = RemovalRemediation.PublishScript(project, plan);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(detect));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(remediate));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(publish));
        Assert.True(detect.All(c => c < 128));
        Assert.True(remediate.All(c => c < 128));
        Assert.Contains("$svcObj.Dispose()", remediate);
        Assert.Contains("Join-Path ${env:ProgramFiles(x86)} 'Microsoft'", remediate);

        // Verify Test-ProfileLeftover in real Windows PowerShell 5.1 returns false when shared folder has another app's file, and true once empty or childless.
        using var tempProfile = TestPaths.Temp();
        var sharedDir = Directory.CreateDirectory(Path.Combine(tempProfile, @"AppData\Roaming\Contoso")).FullName;
        var otherFile = Path.Combine(sharedDir, "other-app.ini");
        File.WriteAllText(otherFile, "keep");

        var fnAsts = ScriptSyntax.Parse(remediate).Tree.FindAll(a => a is FunctionDefinitionAst f && f.Name is "Test-ProfileLeftover" or "Remove-ProfileLeftover", searchNestedScriptBlocks: false);
        var extractedFunctions = string.Join("\r\n\r\n", fnAsts.Select(a => a.Extent.Text));
        var regKey = "PackwrightSharedUser_" + Guid.NewGuid().ToString("N");
        var runnerPath = Path.Combine(tempProfile, "RunProfileLeftoverCheck.ps1");
        File.WriteAllText(runnerPath, $$"""
            $ErrorActionPreference = 'Stop'
            $profileLeftovers = @()
            $userKeyLeftovers = @()
            $sharedProfileFolders = @('AppData\Roaming\Contoso')
            $sharedUserKeys = @('Software\{{regKey}}\EmptyVendor')
            $childlessUserKeys = @('Software\{{regKey}}\AgentWithValues')
            {{extractedFunctions}}
            $hive = [pscustomobject]@{ ProfilePath = '{{tempProfile.Path}}'; Root = 'Registry::HKEY_CURRENT_USER' }

            $whileNonEmpty = Test-ProfileLeftover $hive
            [System.IO.File]::Delete('{{otherFile}}')
            $whenDirEmpty = Test-ProfileLeftover $hive
            [System.IO.Directory]::Delete('{{sharedDir}}')

            $rk = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Software\{{regKey}}\AgentWithValues')
            try
            {
                $rk.SetValue('Setting', '1')
                $rk.Dispose()
                $whenChildlessHasValues = Test-ProfileLeftover $hive
                $rkSub = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Software\{{regKey}}\AgentWithValues\Child')
                $rkSub.Dispose()
                $whenChildlessHasSubKey = Test-ProfileLeftover $hive
            }
            finally
            {
                [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree('Software\{{regKey}}', $false)
            }
            Write-Output "$whileNonEmpty|$whenDirEmpty|$whenChildlessHasValues|$whenChildlessHasSubKey"
            """, new UTF8Encoding(true));

        var (exitCode, stdout, stderr) = RunWindowsPowerShell(runnerPath);
        Assert.True(exitCode == 0, $"PowerShell exited with {exitCode}: {stderr}\n{stdout}");
        Assert.Equal("False|True|True|False", stdout.Trim());
    }

    // ------------------------------------------------------------------ Validation

    [Theory]
    [InlineData("using module @{", "Missing closing '}'")]
    [InlineData("using module @{ ModuleName = ", "Missing statement")]
    [InlineData("using module (1 + ", "value expression")]
    public void SyntaxErrorsAtTheEndOfHiddenUsingStatementsAreReported(string script, string expectedMessage)
    {
        var errors = ScriptAnalyzer.SyntaxErrors(script);
        Assert.NotEmpty(errors);
        Assert.Contains(errors, e => e.Message.Contains(expectedMessage, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void UsingNamespaceWithConfigurationKeywordRestoresNamespaceNameWithoutLookup()
    {
        var parsed = ScriptSyntax.Parse("using namespace System.Configuration\nGet-Date");
        Assert.Empty(parsed.Problems);
        var ns = Assert.Single(parsed.Tree.UsingStatements);
        Assert.Equal("System.Configuration", ns.Name.Value);
    }

    [Theory]
    [InlineData("$x = 0b1010L", "numbers such as 0b1010L")]
    [InlineData("$x = 0b1010uy", "numbers such as 0b1010uy")]
    [InlineData("$x = 0b1010u", "numbers such as 0b1010u")]
    [InlineData("$x = 0b1010d", "numbers such as 0b1010d")]
    [InlineData("1..3 | foreach -Parallel { $_ }", "ForEach-Object -Parallel")]
    public void NewerBinarySuffixesAndForeachAliasParallelAreFlaggedForWindowsPowerShell(string script, string expected)
    {
        var problem = Assert.Single(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains($"doesn't have {expected}.", problem.Message);
    }

    [Fact]
    public void ScriptAnalyzerCatchesMissingParameterValuesAndAllowsUnquotedDashArgumentsAndStopToken()
    {
        // Missing value at end of command, before another parameter, before a splat, and on a common parameter.
        Assert.Contains("parameter -Message needs a value", Assert.Single(ScriptAnalyzer.Analyze("Write-ADTLogEntry -Message")).Message);
        Assert.Contains("parameter -Message needs a value", Assert.Single(ScriptAnalyzer.Analyze("Write-ADTLogEntry -Message -Severity 2")).Message);
        Assert.Contains("parameter -Message needs a value", Assert.Single(ScriptAnalyzer.Analyze("$s = @{ Severity = 2 }\nWrite-ADTLogEntry -Message @s")).Message);
        Assert.Contains("parameter -ErrorAction needs a value", Assert.Single(ScriptAnalyzer.Analyze("Write-ADTLogEntry -Message 'hi' -ErrorAction")).Message);

        // Unquoted dash argument bound to preceding parameter, and -- stop-parsing token.
        Assert.Empty(ScriptAnalyzer.Analyze("Start-ADTProcess -FilePath 'setup.exe' -ArgumentList -quiet"));
        Assert.Empty(ScriptAnalyzer.Analyze("Write-ADTLogEntry -- -notaparam"));
        Assert.Empty(ScriptAnalyzer.Analyze("Start-ADTProcess -FilePath 'setup.exe' -ArgumentList -- -notaparam"));
        Assert.Contains("parameter -ArgumentList needs a value", Assert.Single(ScriptAnalyzer.Analyze("Start-ADTProcess -FilePath 'setup.exe' -ArgumentList --")).Message);
    }

    [Fact]
    public void FunctionsBeforeReturnsEmptyForDetachedStepsAndRestoresKeywordNames()
    {
        var project = ProjectFactory.CreateEmpty();
        var pre = new Step("custom", new Dictionary<string, string> { ["Script"] = "function Invoke-ADT.Configuration { }" });
        var main = new Step("custom", new Dictionary<string, string> { ["Script"] = "Invoke-ADT.Configuration" });
        project.Install.Pre.Add(pre);
        project.Install.Main.Add(main);

        var detached = new Step("custom", new Dictionary<string, string> { ["Script"] = "Write-ADTLogEntry -Message 'x'" });
        Assert.Empty(ScriptAnalyzer.FunctionsBefore(project, detached));

        var snapshotMain = new Step("custom", new Dictionary<string, string> { ["Script"] = "Invoke-ADT.Configuration" }) { Id = main.Id };
        Assert.Contains("Invoke-ADT.Configuration", ScriptAnalyzer.FunctionsBefore(project, snapshotMain));
        Assert.Empty(ScriptAnalyzer.Analyze("function Invoke-ADT.Configuration { }\nInvoke-ADT.Configuration"));
    }

    [Fact]
    public void UnsetVariablesAreStillFlaggedWhenLiveProgressIsActiveOrWhenSetOnlyInUninstall()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        Assert.True(project.Experience.InstallProgress.Enabled);
        Assert.True(project.Experience.InstallProgress.LiveProgress);

        // $target and $logFile exist inside Invoke-PackwrightMsi, and $uninstallOnly is set in Uninstall,
        // but none of them is set in Install-ADTDeployment.
        project.Uninstall.Pre.Add(new Step("custom", new Dictionary<string, string> { ["Script"] = "$uninstallOnly = 'clean'" }));
        var exeStep = StepCatalog.Create("exe", new Dictionary<string, string>
        {
            ["FilePath"] = "helper.exe",
            ["ArgumentList"] = "/S /TARGET=$target",
        });
        project.Install.Post.Add(exeStep);

        var issues = ProjectValidator.Validate(project);
        Assert.Contains(issues, i => i.Step == exeStep && i.Message.Contains("nothing sets $target"));

        exeStep.Set("ArgumentList", "/S /CLEAN=$uninstallOnly");
        issues = ProjectValidator.Validate(project);
        Assert.Contains(issues, i => i.Step == exeStep && i.Message.Contains("nothing sets $uninstallOnly"));

        // Setting via Set-Variable with -Verbose or the 'set' alias in Install.Pre satisfies the check.
        project.Install.Pre.Add(new Step("custom", new Dictionary<string, string>
        {
            ["Script"] = "Set-Variable -Verbose target 'ok'\nset uninstallOnly 'ok'",
        }));
        exeStep.Set("ArgumentList", "/S /TARGET=$target /CLEAN=$uninstallOnly");
        issues = ProjectValidator.Validate(project);
        Assert.DoesNotContain(issues, i => i.Step == exeStep && i.Message.Contains("nothing sets"));
    }

    [Fact]
    public void ValidatorRejectsNonFiniteNumbersAndDetectionScriptsRequiringPowerShellSeven()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var progress = StepCatalog.Create("progress");
        progress.Set("StatusBarPercentage", "NaN");
        project.Install.Pre.Add(progress);

        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.Script,
            Script = "#Requires -Version 7.2\nWrite-Output 'Installed'\nexit 0",
        });

        var issues = ProjectValidator.Validate(project);
        Assert.Contains(issues, i => i.Step == progress && i.Severity == IssueSeverity.Error && i.Message.Contains("must be a number"));
        Assert.Contains(issues, i => i.Area == IssueArea.Detection && i.Severity == IssueSeverity.Error && i.Message.Contains("Windows PowerShell 5.1"));
    }

    // ------------------------------------------------------------------ Editing

    [Fact]
    public void SuggestionsRestoreKeywordParameterNamesEscapeSmartQuotesAndDismissOnInvalidFollowPrefixes()
    {
        var folder = ScriptSuggestionTests.StandIn("4.2.0", """
            function Set-ADTBuildOption {
                [CmdletBinding()]
                param (
                    [ValidateSet('Debug', 'Release', 'Don’’tTouch')]
                    [string]$Configuration
                )
            }
            """);
        var customCommands = ScriptCommands.Load(folder, [], null, null);

        // 1. -Configuration is restored so its ValidateSet values are offered, with smart quotes escaped.
        const string afterConfig = "Set-ADTBuildOption -Configuration ";
        var values = ScriptSuggestions.At(afterConfig, afterConfig.Length, 0, customCommands, Snippets)!;
        Assert.Equal(["Debug", "Don’tTouch", "Release"], values.Matches.Select(m => m.Label));
        var smartPick = values.Matches.Single(m => m.Label == "Don’tTouch");
        Assert.Equal("'Don’’tTouch'", smartPick.Text);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(values.Edit(smartPick).ApplyTo(values.Script)));

        // 2. Double hyphen -- never offers parameters, nor does space after --.
        Assert.Null(ScriptSuggestions.At("Write-ADTLogEntry --", 20, 0, Toolkit, Snippets));
        Assert.Null(ScriptSuggestions.At("Write-ADTLogEntry -- ", 21, 0, Toolkit, Snippets));

        // 3. Follow dismisses parameter lists when typing a non-hyphenated argument or --, and command lists when typing -.
        var paramList = ScriptSuggestions.At("Write-ADTLogEntry ", 18, 0, Toolkit, Snippets)!;
        Assert.Equal(SuggestionKind.Parameter, paramList.Best!.Kind);
        Assert.Null(paramList.Follow("Write-ADTLogEntry Mes", 21));
        Assert.NotNull(paramList.Follow("Write-ADTLogEntry -Mes", 22));
        Assert.Null(paramList.Follow("Write-ADTLogEntry --", 20));

        var cmdList = ScriptSuggestions.At(string.Empty, 0, 0, Toolkit, Snippets)!;
        Assert.Null(cmdList.Follow("-", 1));
    }
}
