using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Text;
using System.Text.Json;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using static Packwright.Core.Tests.RemovalRemediationTests;

namespace Packwright.Core.Tests;

public class GenerationReliabilityTests
{
    private static string EvaluatePowerShellExpression(string expression, string setup = "")
    {
        using var ps = PowerShell.Create();
        ps.AddScript("$ErrorActionPreference = 'Stop'\n" + setup + "\n" + expression);
        var results = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join(Environment.NewLine, ps.Streams.Error.Select(e => e.ToString())));
        return Assert.Single(results)?.BaseObject?.ToString() ?? string.Empty;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunWindowsPowerShell(string scriptPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\WindowsPowerShell\v1.0\powershell.exe"),
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        Assert.True(proc.WaitForExit(60_000), "powershell.exe timed out.");
        return (proc.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
    }

    [Fact]
    public void LiteralMetadataWithDollarAndSubexpressionsNeverExpandsInGeneratedScript()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "A$uthor $(Start-Process calc)", "Ven$dor $(whoami)");
        project.App.Name = "Ca$hFlow $(Start-Process calc)";
        project.App.Version = "2.4.$env:USERNAME";
        project.App.InstallName = "Ca$h_Install_${bad";
        project.App.InstallTitle = "Ca$h Title $(1+1)";
        project.Toolkit.CustomLogName = "Log_$env:COMPUTERNAME";
        project.Experience.ProcessesToClose.Add(new ProcessToClose
        {
            Name = "Cash$App",
            Description = "Cash $(Start-Process calc) App",
        });
        project.Experience.CompletionPrompt.Enabled = true;
        project.Experience.CompletionPrompt.Message = "Installed.";
        project.Experience.CompletionPrompt.ButtonText = "Done $env:USERNAME $(1+1)";

        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        var ast = Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);

        static ExpressionAst? UnwrapExpression(StatementAst statement) => statement switch
        {
            CommandExpressionAst ce => ce.Expression,
            PipelineAst { PipelineElements: [CommandExpressionAst ce] } => ce.Expression,
            _ => null,
        };

        var sessionAssign = ast.FindAll(a => a is AssignmentStatementAst { Left.Extent.Text: "$adtSession" }, true)
            .Cast<AssignmentStatementAst>()
            .Single(a => UnwrapExpression(a.Right) is HashtableAst);
        var sessionHash = Assert.IsType<HashtableAst>(UnwrapExpression(sessionAssign.Right));

        var literalKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "AppVendor", "AppName", "AppVersion", "AppScriptAuthor", "LogName", "InstallName", "InstallTitle",
        };
        var checkedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in sessionHash.KeyValuePairs)
        {
            var key = pair.Item1.Extent.Text;
            if (!literalKeys.Contains(key))
            {
                continue;
            }

            checkedKeys.Add(key);
            var constant = Assert.IsType<StringConstantExpressionAst>(UnwrapExpression(pair.Item2));
            Assert.Equal(StringConstantType.SingleQuoted, constant.StringConstantType);
        }

        Assert.Equal(literalKeys, checkedKeys);

        // AppProcessesToClose must also contain no expandable strings or subexpressions.
        var procPair = sessionHash.KeyValuePairs.Single(kv => kv.Item1.Extent.Text == "AppProcessesToClose");
        Assert.Empty(procPair.Item2.FindAll(a => a is ExpandableStringExpressionAst or SubExpressionAst, true));

        // Completion button text stays literal too.
        Assert.Contains("-ButtonRightText 'Done $env:USERNAME $(1+1)'", script);
    }

    [Fact]
    public void DoubleQuoteAndQuoteKeepBalancedSubexpressionsWithInnerQuotesValid()
    {
        var cases = new[]
        {
            (Input: @"$(Join-Path $dirFiles ""setup.exe"")", Expected: @"C:\Pkg\setup.exe"),
            (Input: @"$(Join-Path $dirFiles 'my setup.exe')", Expected: @"C:\Pkg\my setup.exe"),
            (Input: @"$($adtSession.DirFiles)\config.ini", Expected: @"C:\Pkg\config.ini"),
            (Input: @"${dirFiles}\app.exe", Expected: @"C:\Pkg\app.exe"),
            (Input: @"$($dirFiles -replace 'Pkg', '')\bin", Expected: @"C:\\bin"),
            (Input: @"$dirFiles\tool.exe", Expected: @"C:\Pkg\tool.exe"),
        };

        const string setup = """
            $dirFiles = 'C:\Pkg'
            $adtSession = @{ DirFiles = 'C:\Pkg' }
            """;

        foreach (var (input, expected) in cases)
        {
            var quoted = Ps.Quote(input);
            var doubleQuoted = Ps.DoubleQuote(input);
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(quoted));
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(doubleQuoted));
            Assert.Equal(expected, EvaluatePowerShellExpression(quoted, setup));
            Assert.Equal(expected, EvaluatePowerShellExpression(doubleQuoted, setup));
        }
    }

    [Theory]
    [InlineData("Foo$(bar", "Foo$(bar")]
    [InlineData("Foo${bar", "Foo${bar")]
    [InlineData("Foo${}", "Foo${}")]
    [InlineData("Foo$()", "Foo$()")]
    [InlineData("Foo$(   )", "Foo$(   )")]
    [InlineData("$(Write-Host \"unclosed)", "$(Write-Host \"unclosed)")]
    [InlineData("$(1 + 2 # comment)", "$(1 + 2 # comment)")]
    [InlineData("Price is $100", "Price is $100")]
    [InlineData("$var and $(broken", "VALUE and $(broken")]
    [InlineData("$(1 + 2) and $(broken", "3 and $(broken")]
    public void UnbalancedDollarConstructsAndEmptySubexpressionsStayLiteralWithoutSyntaxErrors(string input, string expected)
    {
        const string setup = "$var = 'VALUE'";

        var quoted = Ps.Quote(input);
        var doubleQuoted = Ps.DoubleQuote(input);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(quoted));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(doubleQuoted));
        Assert.Equal(expected, EvaluatePowerShellExpression(quoted, setup));
        Assert.Equal(expected, EvaluatePowerShellExpression(doubleQuoted, setup));
    }

    [Fact]
    public void MultilineValuesPreserveExactLinesThroughSplattingAndIndentation()
    {
        var raw = "Line 1\r\nLine 2\nLine 3";
        var quoted = Ps.Quote(raw);
        Assert.DoesNotContain('\n', quoted);
        Assert.DoesNotContain('\r', quoted);
        Assert.Equal("Line 1\nLine 2\nLine 3", EvaluatePowerShellExpression(quoted));

        var literalWithDollar = Ps.Literal("Line 1\r\n$env:TEMP\nLine 3");
        Assert.DoesNotContain('\n', literalWithDollar);
        Assert.DoesNotContain('\r', literalWithDollar);
        Assert.Equal("Line 1\n$env:TEMP\nLine 3", EvaluatePowerShellExpression(literalWithDollar));

        // Even if a caller passes a multiline Ps.SingleQuote directly to StepEmitter.FormatCall,
        // splatting and indenting must not inject leading spaces or double \r into lines 2+.
        var callLines = StepEmitter.FormatCall(
            "Invoke-Capture",
            [
                ("Message", Ps.SingleQuote("First line\r\nSecond line\nThird line")),
                ("Padding", Ps.SingleQuote(new string('x', 160))),
            ],
            "captureParams");
        var indented = string.Join("\r\n", Ps.Indent(callLines, 2));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(indented));

        var evaluated = EvaluatePowerShellExpression(
            "$script:captured",
            "function Invoke-Capture([string]$Message, [string]$Padding) { $script:captured = $Message }\r\n" + indented);
        Assert.Equal("First line\nSecond line\nThird line", evaluated);
    }

    [Fact]
    public void QuietUninstallStringKeepsItsOwnArgumentsWhenRuleHasDifferentSwitches()
    {
        var project = new PackageProject();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Example" });
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        var output = Run(ps, """
            $ErrorActionPreference = 'Stop'
            $elevated = $true
            $bundleFile = ''
            $copy = [pscustomobject]@{
                Key = 'Registry::Example'
                Code = ''
                Name = 'Example'
                Hive = $null
                Msi = $false
                QuietUninstallString = '"C:\Example\unins000.exe" /VERYSILENT /NORESTART'
                UninstallString = '"C:\Example\unins000.exe"'
                BundleCachePath = ''
                Rule = @{ Arguments = '/S'; AdditionalArguments = '' }
            }
            $calls = [System.Collections.Generic.List[string]]::new()
            function Test-MachineExecutable { $true }
            function Test-Path($LiteralPath, $PathType) { return $PathType -eq 'Leaf' }
            function Start-Uninstaller($FilePath, $Arguments) { $calls.Add("$FilePath|$Arguments"); return 0 }
            $code = Invoke-Uninstall $copy
            $code
            $calls
            """);

        Assert.Equal(["0", @"C:\Example\unins000.exe|/VERYSILENT /NORESTART"], output);
    }

    [Fact]
    public void UninstallStringFallbackAppliesRuleAndAdditionalArgumentsIncludingMsiexec()
    {
        var project = new PackageProject();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Example" });
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        var output = Run(ps, """
            $ErrorActionPreference = 'Stop'
            $elevated = $true
            $bundleFile = ''
            $calls = [System.Collections.Generic.List[string]]::new()
            function Test-MachineExecutable { $true }
            function Test-Path($LiteralPath, $PathType) { return $PathType -eq 'Leaf' }
            function Start-Uninstaller($FilePath, $Arguments) { $calls.Add("$FilePath|$Arguments"); return 0 }

            $exeCopy = [pscustomobject]@{
                Key = 'Registry::ExampleExe'
                Code = ''
                Name = 'Example'
                Hive = $null
                Msi = $false
                QuietUninstallString = ''
                UninstallString = '"C:\Example\remove.exe" /interactive'
                BundleCachePath = ''
                Rule = @{ Arguments = '/S'; AdditionalArguments = 'CLEAN=1' }
            }
            $null = Invoke-Uninstall $exeCopy

            $msiCopy = [pscustomobject]@{
                Key = 'Registry::ExampleMsi'
                Code = ''
                Name = 'Example'
                Hive = $null
                Msi = $false
                QuietUninstallString = ''
                UninstallString = 'MsiExec.exe /I{11111111-2222-3333-4444-555555555555}'
                BundleCachePath = ''
                Rule = @{ Arguments = $null; AdditionalArguments = 'REMOVEUSERDATA=1' }
            }
            $null = Invoke-Uninstall $msiCopy

            $calls
            """);

        Assert.Equal(2, output.Count);
        Assert.Equal(@"C:\Example\remove.exe|/S CLEAN=1", output[0]);
        Assert.EndsWith(
            @"\System32\msiexec.exe|/x {11111111-2222-3333-4444-555555555555} /qn /norestart REBOOT=ReallySuppress REMOVEUSERDATA=1",
            output[1],
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ThirtyTwoBitRelaunchForwardsBoundParametersWithoutHashtableSplatting()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var plan = RemovalPlan.For(project);
        var detect = RemovalRemediation.DetectionScript(project, plan);
        var remediate = RemovalRemediation.RemediationScript(project, plan);

        foreach (var script in new[] { detect, remediate })
        {
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
            Assert.True(script.All(c => c < 128), "Remediation scripts must remain pure 7-bit ASCII.");
            Assert.DoesNotContain("-File $PSCommandPath @PSBoundParameters", script);
            Assert.Contains("-File $PSCommandPath @forwardArgs", script);
        }

        // Verify the exact argument forwarding logic for switch and string parameters.
        const string forwardTest = """
            function Test-Forward
            {
                param([string]$ProfileOwner, [switch]$CleanupOnly)
                $forwardArgs = [System.Collections.Generic.List[string]]::new()
                foreach ($entry in $PSBoundParameters.GetEnumerator())
                {
                    if ($entry.Value -is [System.Management.Automation.SwitchParameter])
                    {
                        if ($entry.Value.IsPresent) { $forwardArgs.Add("-$($entry.Key)") }
                    }
                    else
                    {
                        $forwardArgs.Add("-$($entry.Key)")
                        $forwardArgs.Add([string]$entry.Value)
                    }
                }
                return ($forwardArgs -join '|')
            }
            """;

        Assert.Equal(
            "-ProfileOwner|S-1-5-21-1-2-3-1000|-CleanupOnly",
            EvaluatePowerShellExpression("Test-Forward -ProfileOwner 'S-1-5-21-1-2-3-1000' -CleanupOnly", forwardTest));
        Assert.Equal(
            "-ProfileOwner|S-1-5-21-1-2-3-1000",
            EvaluatePowerShellExpression("Test-Forward -ProfileOwner 'S-1-5-21-1-2-3-1000' -CleanupOnly:$false", forwardTest));
    }

    [Fact]
    public void ElevatedProfileOwnerTaskExitsWithDedicatedCodeAndClearDiagnostic()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var remediate = RemovalRemediation.RemediationScript(project, RemovalPlan.For(project));

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(remediate));
        Assert.Contains("exit 3", remediate);
        Assert.Contains("task token is still elevated", remediate);
        Assert.Contains("if ($result -eq 3)", remediate);
        Assert.Contains("user's token is still elevated", remediate);
    }

    [Fact]
    public void RemovalPlanNormalizesRegistryProviderAndHivelessUserKeys()
    {
        var project = new PackageProject();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Contoso" });
        project.Uninstall.Post.Add(new Step("remove-leftovers", new Dictionary<string, string>
        {
            ["UserKeys"] = string.Join("\n", [
                @"Registry::HKEY_CURRENT_USER\Software\Contoso\App",
                @"Computer\HKCU\Software\Contoso\Prefs",
                @"HKCU:\Software\Contoso\Cache",
                @"Software\Contoso\Bare",
                @"HKLM\Software\Contoso\MachineOnly",
                @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Contoso",
            ]),
        }));

        var plan = RemovalPlan.For(project);
        Assert.Equal(
            [@"Software\Contoso\App", @"Software\Contoso\Prefs", @"Software\Contoso\Cache", @"Software\Contoso\Bare"],
            plan.Cleanup.UserKeys);
    }

    [Fact]
    public void ContinueOnProcessClosureIsOmittedWhenNoProcessesAreConfigured()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Experience.ProcessesToClose.Clear();
        project.Experience.InstallWelcome.Mode = WelcomeMode.Always;
        project.Experience.InstallWelcome.Silent = false;
        project.Experience.InstallWelcome.ContinueOnProcessClosure = true;
        project.Experience.InstallWelcome.AllowDeferOnlyWhenAppsOpen = false;

        var withoutProcs = ScriptGenerator.WelcomeParameters(project, DeploymentType.Install);
        Assert.DoesNotContain(withoutProcs, p => p.Name == "ContinueOnProcessClosure");
        var scriptWithout = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(scriptWithout));
        Assert.DoesNotContain("ContinueOnProcessClosure", scriptWithout);

        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "ContosoAgent" });
        var withProcs = ScriptGenerator.WelcomeParameters(project, DeploymentType.Install);
        Assert.Contains(withProcs, p => p.Name == "ContinueOnProcessClosure");
        var scriptWith = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(scriptWith));
        Assert.Contains("ContinueOnProcessClosure", scriptWith);

        project.Experience.InstallWelcome.AllowDeferOnlyWhenAppsOpen = true;
        var withDeferOnlyWhenOpen = ScriptGenerator.WelcomeParameters(project, DeploymentType.Install);
        Assert.DoesNotContain(withDeferOnlyWhenOpen, p => p.Name == "ContinueOnProcessClosure");
    }

    [Fact]
    public void DetectionTestFailsWhenDetectionScriptWritesToStderrAndReportsSummary()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var testScript = DetectionTestGenerator.Script(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(testScript));

        var tempDir = Path.Combine(Path.GetTempPath(), "Packwright-DetTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            var testPath = Path.Combine(tempDir, "Test-Detection.ps1");
            var detectPath = Path.Combine(tempDir, DetectionTestGenerator.DetectionScriptFileName);
            File.WriteAllText(testPath, testScript, utf8Bom);

            (bool Detected, string Detail) RunCase(string detectionBody)
            {
                File.WriteAllText(detectPath, detectionBody, utf8Bom);
                var (exitCode, stdout, stderr) = RunWindowsPowerShell(testPath);
                Assert.Equal(0, exitCode);
                Assert.True(string.IsNullOrWhiteSpace(stderr), $"Test-Detection.ps1 wrote unexpected stderr: {stderr}");
                using var doc = JsonDocument.Parse(stdout);
                var root = doc.RootElement;
                return (root.GetProperty("detected").GetBoolean(), root.GetProperty("rules")[0].GetProperty("detail").GetString() ?? string.Empty);
            }

            // 1. Clean stdout + exit 0 => detected.
            var ok = RunCase("Write-Output 'Installed'\r\nexit 0\r\n");
            Assert.True(ok.Detected);

            // 2. Exit 0 + stdout + Console stderr => NOT detected, stderr surfaced in detail.
            var consoleErr = RunCase("Write-Output 'Installed'\r\n[Console]::Error.WriteLine('Access denied on key')\r\nexit 0\r\n");
            Assert.False(consoleErr.Detected);
            Assert.Contains("stderr", consoleErr.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Access denied on key", consoleErr.Detail);

            // 3. Exit 0 + stdout + Write-Error => NOT detected, error surfaced in detail.
            var writeErr = RunCase("Write-Output 'Installed'\r\nWrite-Error 'Broken probe'\r\nexit 0\r\n");
            Assert.False(writeErr.Detected);
            Assert.Contains("Broken probe", writeErr.Detail);

            // 4. Exit 0 + empty stdout => NOT detected.
            var empty = RunCase("exit 0\r\n");
            Assert.False(empty.Detected);

            // 5. Non-zero exit + stdout => NOT detected.
            var nonZero = RunCase("Write-Output 'Installed'\r\nexit 1\r\n");
            Assert.False(nonZero.Detected);
            Assert.Contains("exited with 1", nonZero.Detail);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void PublishIntuneAppEmitsNullForEmptyOptionalUrlsAndQuotesPopulatedUrls()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Intune.InformationUrl = string.Empty;
        project.Intune.PrivacyUrl = "   ";

        var emptyUrlsScript = IntuneArtifacts.PublishScript(project, "Agent.intunewin", null, null);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(emptyUrlsScript));
        Assert.Contains("informationUrl = $null", emptyUrlsScript);
        Assert.Contains("privacyInformationUrl = $null", emptyUrlsScript);
        Assert.DoesNotContain("informationUrl = ''", emptyUrlsScript);
        Assert.DoesNotContain("privacyInformationUrl = ''", emptyUrlsScript);

        project.Intune.InformationUrl = "https://contoso.example/docs";
        project.Intune.PrivacyUrl = "https://contoso.example/privacy";
        var populatedScript = IntuneArtifacts.PublishScript(project, "Agent.intunewin", null, null);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(populatedScript));
        Assert.Contains("informationUrl = 'https://contoso.example/docs'", populatedScript);
        Assert.Contains("privacyInformationUrl = 'https://contoso.example/privacy'", populatedScript);
    }

    [Fact]
    public void InstallerUpdateRewritesUserScopedMsiExeAndMspSteps()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var oldFileName = project.Files[0].FileName;
        var oldCode = project.Files[0].Analysis!.ProductCode;

        project.Install.Main.Clear();
        project.Install.Main.Add(StepCatalog.Create("msi-user", new Dictionary<string, string>
        {
            ["Action"] = "Install",
            ["FilePath"] = oldFileName,
        }));
        project.Install.Post.Add(StepCatalog.Create("exe-user", new Dictionary<string, string>
        {
            ["FilePath"] = oldFileName,
            ["ArgumentList"] = "/S",
        }));
        project.Install.Post.Add(StepCatalog.Create("msp-user", new Dictionary<string, string>
        {
            ["FilePath"] = oldFileName,
        }));
        project.Uninstall.Main.Clear();
        project.Uninstall.Main.Add(StepCatalog.Create("msi-user", new Dictionary<string, string>
        {
            ["Action"] = "Uninstall",
            ["ProductCode"] = oldCode,
        }));
        project.Repair.Main.Clear();
        project.Repair.Main.Add(StepCatalog.Create("msi-user", new Dictionary<string, string>
        {
            ["Action"] = "Repair",
            ["ProductCode"] = oldCode,
        }));

        var tempDir = Path.Combine(Path.GetTempPath(), "Packwright-UpdTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var replacement = Path.Combine(tempDir, "ContosoAgent-3.0.0-x64.msi");
            File.Copy(TestPaths.Msi, replacement);

            var fresh = InstallerAnalyzer.Analyze(replacement);
            var preview = InstallerUpdate.Preview(project, replacement, fresh);
            Assert.Equal("ContosoAgent-3.0.0-x64.msi", preview.Updated.Install.Main[0].Get("FilePath"));
            Assert.Equal("ContosoAgent-3.0.0-x64.msi", preview.Updated.Install.Post[0].Get("FilePath"));
            Assert.Equal("ContosoAgent-3.0.0-x64.msi", preview.Updated.Install.Post[1].Get("FilePath"));

            // Also verify ProductCode update on msi-user when product code changes.
            project.Files[0].Analysis!.ProductCode = "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}";
            project.Uninstall.Main[0].Set("ProductCode", "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}");
            project.Repair.Main[0].Set("ProductCode", "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}");
            var codePreview = InstallerUpdate.Preview(project, replacement, InstallerAnalyzer.Analyze(replacement));
            Assert.Equal(oldCode, codePreview.Updated.Uninstall.Main[0].Get("ProductCode"));
            Assert.Equal(oldCode, codePreview.Updated.Repair.Main[0].Get("ProductCode"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void RetryDelaySecondsZeroRoundTripsAndOmitsStartSleep()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var step = project.Install.Main[0];
        step.RetryCount = 2;
        step.RetryDelaySeconds = 0;

        var json = ProjectSerializer.Serialize(project);
        var roundTripped = ProjectSerializer.Deserialize(json);
        Assert.Equal(0, roundTripped.Install.Main[0].RetryDelaySeconds);

        // Legacy projects that omit retryDelaySeconds still default to 15.
        var legacyJson = json.Replace("\"retryDelaySeconds\": 0,", string.Empty, StringComparison.Ordinal)
            .Replace("\"retryDelaySeconds\": 0", string.Empty, StringComparison.Ordinal);
        var legacy = ProjectSerializer.Deserialize(legacyJson);
        Assert.Equal(15, legacy.Install.Main[0].RetryDelaySeconds);

        // StepEmitter omits Start-Sleep when RetryDelaySeconds is 0 and emits it when > 0.
        var zeroDelayCode = string.Join("\r\n", StepEmitter.Emit(step));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(zeroDelayCode));
        Assert.DoesNotContain("Start-Sleep", zeroDelayCode);
        Assert.Contains("retry $retryAttempt of 2):", zeroDelayCode);

        step.RetryDelaySeconds = 10;
        var tenDelayCode = string.Join("\r\n", StepEmitter.Emit(step));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(tenDelayCode));
        Assert.Contains("Start-Sleep -Seconds 10", tenDelayCode);
        Assert.Contains("retry $retryAttempt of 2 in 10s):", tenDelayCode);
    }

    [Fact]
    public void LiveMsiProgressHonoursDisableLoggingAndCustomMsiLoggingOptions()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Packwright-LiveLog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var disabledLogDir = Path.Combine(tempDir, "should-not-be-created");
            var harnessPath = Path.Combine(tempDir, "Test-LiveMsiLogging.ps1");
            var harness = $$"""
                Set-StrictMode -Version 1
                $ErrorActionPreference = 'Stop'

                {{LiveProgress.ProgressBaseFunction}}
                {{LiveProgress.FormatMessageFunction}}
                {{LiveProgress.CompleteExitCodeFunction}}
                {{LiveProgress.InvokeMsiFunction}}

                $script:logEntries = New-Object 'System.Collections.Generic.List[string]'
                $script:fallbackMsiCalls = New-Object 'System.Collections.Generic.List[hashtable]'
                $script:loggingOptions = '/L*V'
                $script:logPath = '{{disabledLogDir.Replace("'", "''")}}'

                $adtSession = New-Object PSObject -Property @{
                    DeploymentType = 'Install'
                    InstallName = 'Contoso_Agent_2.4.1'
                    DirFiles = $PSScriptRoot
                    LogPath = $script:logPath
                    RequireAdmin = $true
                    DisableLogging = $false
                    AppSuccessExitCodes = @(0)
                    AppRebootExitCodes = @(1641, 3010)
                }
                $adtSession | Add-Member -MemberType ScriptProperty -Name SuppressRebootPassThru -Value { $false }
                $adtSession | Add-Member -MemberType ScriptMethod -Name IsSilent -Value { return $false }
                $adtSession | Add-Member -MemberType ScriptMethod -Name SetExitCode -Value { param([int]$code) }

                function Get-ADTConfig { return @{ MSI = @{ InstallParams = 'REBOOT=ReallySuppress /QN'; UninstallParams = 'REBOOT=ReallySuppress /QN'; MutexWaitTime = 10; LogPath = $script:logPath; LogPathNoAdminRights = ''; LoggingOptions = $script:loggingOptions } } }
                function Get-ADTStringTable { return @{ ProgressPrompt = @{ Message = @{ Install = 'Installing...' }; MessageDetail = @{ Install = 'Working.' } } } }
                function Write-ADTLogEntry { param([string[]]$Message, [int]$Severity = 1) foreach ($m in $Message) { $script:logEntries.Add($m) } }
                function Show-ADTInstallationProgress { param([string]$StatusMessage = '', [string]$StatusMessageDetail = '', [Nullable[double]]$StatusBarPercentage = $null) }
                function Close-ADTSession { param([Nullable[int]]$ExitCode = $null) }
                function Remove-ADTInvalidFileNameChars { param([string]$Name) return $Name }
                function Test-ADTMutexAvailability { param([string]$MutexName, [TimeSpan]$MutexWaitTime) return $true }
                function Get-ADTMsiExitCodeMessage { param([uint32]$MsiExitCode) return "Code $MsiExitCode" }
                function Get-ADTMsiTableProperty { param([string]$LiteralPath, [string[]]$TransformPath, [string]$Table) return @{} }
                function Get-ADTApplication { param([Guid[]]$ProductCode, [switch]$IncludeUpdatesAndHotfixes) return @() }
                function Start-ADTMsiProcess { param([string]$Action, [string]$FilePath, [string]$ProductCode, [string[]]$ArgumentList, [string[]]$AdditionalArgumentList, [string[]]$Transforms, [switch]$SkipMSIAlreadyInstalledCheck, [string[]]$IgnoreExitCodes) $script:fallbackMsiCalls.Add(@{} + $PSBoundParameters) }

                $dummyMsi = Join-Path -Path $PSScriptRoot -ChildPath 'dummy.msi'
                Set-Content -LiteralPath $dummyMsi -Value 'placeholder'

                # 1. Invalid MSI.LoggingOptions causes graceful fallback to Start-ADTMsiProcess.
                $script:loggingOptions = '/Lz'
                Invoke-PackwrightMsi -Action 'Install' -FilePath 'dummy.msi' -SkipMSIAlreadyInstalledCheck
                $invalidOptionFallbackCount = $script:fallbackMsiCalls.Count

                # 2. Verify TryParseLogOptions bitmasks directly on compiled PackwrightMsiRunner.
                $m = [uint32]0; $a = [uint32]0
                $parseEmpty = [PackwrightMsiRunner]::TryParseLogOptions('', [ref]$m, [ref]$a)
                $emptyMode = $m; $emptyAttr = $a

                $parseVerbose = [PackwrightMsiRunner]::TryParseLogOptions('/L*V', [ref]$m, [ref]$a)
                $verboseMode = $m; $verboseAttr = $a

                $parseError = [PackwrightMsiRunner]::TryParseLogOptions('-le', [ref]$m, [ref]$a)
                $errorMode = $m; $errorAttr = $a

                $parseDebugFlush = [PackwrightMsiRunner]::TryParseLogOptions('/L*vx+!', [ref]$m, [ref]$a)
                $debugMode = $m; $debugAttr = $a

                $parseBareL = [PackwrightMsiRunner]::TryParseLogOptions('/L', [ref]$m, [ref]$a)
                $parseAttrOnly = [PackwrightMsiRunner]::TryParseLogOptions('/L+', [ref]$m, [ref]$a)
                $parseExtraArg = [PackwrightMsiRunner]::TryParseLogOptions('/L*v /extra', [ref]$m, [ref]$a)
                $parseUnknown = [PackwrightMsiRunner]::TryParseLogOptions('/Lz', [ref]$m, [ref]$a)

                # 3. DisableLogging skips log-directory creation and custom logging option parsing.
                $adtSession.DisableLogging = $true
                $script:loggingOptions = '/Lz'
                $script:logEntries.Clear()
                $beforeDisabled = $script:fallbackMsiCalls.Count
                Invoke-PackwrightMsi -Action 'Install' -FilePath 'dummy.msi' -SkipMSIAlreadyInstalledCheck -IgnoreExitCodes '*'
                $disabledFallbackDelta = $script:fallbackMsiCalls.Count - $beforeDisabled
                $disabledDirCreated = Test-Path -LiteralPath $script:logPath
                $disabledLoggedMsiLogFile = ($script:logEntries | Where-Object { $_ -like 'MSI log file:*' }).Count -gt 0

                [pscustomobject]@{
                    invalidOptionFallbackCount = $invalidOptionFallbackCount
                    parseEmpty = $parseEmpty
                    emptyMode = $emptyMode
                    emptyAttr = $emptyAttr
                    parseVerbose = $parseVerbose
                    verboseMode = $verboseMode
                    verboseAttr = $verboseAttr
                    parseError = $parseError
                    errorMode = $errorMode
                    errorAttr = $errorAttr
                    parseDebugFlush = $parseDebugFlush
                    debugMode = $debugMode
                    debugAttr = $debugAttr
                    parseBareL = $parseBareL
                    parseAttrOnly = $parseAttrOnly
                    parseExtraArg = $parseExtraArg
                    parseUnknown = $parseUnknown
                    disabledFallbackDelta = $disabledFallbackDelta
                    disabledDirCreated = $disabledDirCreated
                    disabledLoggedMsiLogFile = $disabledLoggedMsiLogFile
                } | ConvertTo-Json -Compress
                """;

            File.WriteAllText(harnessPath, harness, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var (exitCode, stdout, stderr) = RunWindowsPowerShell(harnessPath);
            Assert.True(exitCode == 0, $"Harness exited {exitCode}.\nSTDOUT: {stdout}\nSTDERR: {stderr}");

            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("invalidOptionFallbackCount").GetInt32());
            Assert.True(root.GetProperty("parseEmpty").GetBoolean());
            Assert.Equal(0x1FDFu, root.GetProperty("emptyMode").GetUInt32());
            Assert.Equal(0u, root.GetProperty("emptyAttr").GetUInt32());
            Assert.True(root.GetProperty("parseVerbose").GetBoolean());
            Assert.Equal(0x1FDFu, root.GetProperty("verboseMode").GetUInt32());
            Assert.Equal(0u, root.GetProperty("verboseAttr").GetUInt32());
            Assert.True(root.GetProperty("parseError").GetBoolean());
            Assert.Equal(0x0002u, root.GetProperty("errorMode").GetUInt32());
            Assert.Equal(0u, root.GetProperty("errorAttr").GetUInt32());
            Assert.True(root.GetProperty("parseDebugFlush").GetBoolean());
            Assert.Equal(0x3FDFu, root.GetProperty("debugMode").GetUInt32());
            Assert.Equal(0x0003u, root.GetProperty("debugAttr").GetUInt32());
            Assert.False(root.GetProperty("parseBareL").GetBoolean());
            Assert.False(root.GetProperty("parseAttrOnly").GetBoolean());
            Assert.False(root.GetProperty("parseExtraArg").GetBoolean());
            Assert.False(root.GetProperty("parseUnknown").GetBoolean());
            Assert.Equal(0, root.GetProperty("disabledFallbackDelta").GetInt32());
            Assert.False(root.GetProperty("disabledDirCreated").GetBoolean());
            Assert.False(root.GetProperty("disabledLoggedMsiLogFile").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Theory]
    [InlineData(" Agent.Exec.exe ", "'Agent.Exec'")]
    [InlineData("Agent.Exec", "'Agent.Exec'")]
    [InlineData("CONTOSO.EXE", "'CONTOSO'")]
    public void ProcessRunningConditionPreservesMidNameExeAndStripsTrailingExe(string processName, string expectedQuotedName)
    {
        var step = StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "Running" });
        step.Condition = new StepCondition { Kind = ConditionKind.ProcessRunning, Value = processName };

        var code = string.Join("\r\n", StepEmitter.Emit(step));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(code));
        Assert.Contains($"Get-Process -Name {expectedQuotedName} -ErrorAction Ignore", code);
    }

    [Theory]
    [InlineData(@"Computer\HKEY_LOCAL_MACHINE\SOFTWARE\Contoso", @"HKLM:\SOFTWARE\Contoso")]
    [InlineData(@"Computer\HKCU\Software\Contoso", @"HKCU:\Software\Contoso")]
    [InlineData(@"HKCR:\.pwproj", @"Registry::HKEY_CLASSES_ROOT\.pwproj")]
    [InlineData(@"HKU:\.DEFAULT\Software", @"Registry::HKEY_USERS\.DEFAULT\Software")]
    [InlineData(@"HKCR\.pwproj", @"Registry::HKEY_CLASSES_ROOT\.pwproj")]
    [InlineData(@"HKU\.DEFAULT\Software", @"Registry::HKEY_USERS\.DEFAULT\Software")]
    public void RegistryProviderPathNormalizesComputerPrefixAndShortHives(string rawPath, string expectedProviderPath)
    {
        var step = StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "Found" });
        step.Condition = new StepCondition { Kind = ConditionKind.RegistryKeyExists, Value = rawPath };

        var code = string.Join("\r\n", StepEmitter.Emit(step));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(code));
        Assert.Contains($"Test-Path -LiteralPath '{expectedProviderPath}'", code);
    }

    [Theory]
    [InlineData("ARM64", "arm64")]
    [InlineData("Arm64", "arm64")]
    [InlineData(" arm64 ", "arm64")]
    [InlineData("X64", "x64")]
    [InlineData("x86", "x64")]
    [InlineData("", "x64")]
    public void RequirementArchitectureNormalizesCaseInsensitively(string input, string expected)
    {
        var settings = new RequirementSettings { Architecture = input };
        Assert.Equal(expected, settings.Architecture);
    }

    [Fact]
    public void MsixDetectionScriptUsesConvertToDetectionVersionForVariedVersionFormats()
    {
        var script = DetectionScriptGenerator.MsixScript("Contoso.App", "2");
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains("function ConvertTo-DetectionVersion", script);
        Assert.Contains("$requiredVersion = '2'", script);
        Assert.Contains("$required = ConvertTo-DetectionVersion $requiredVersion", script);
        Assert.Contains("{ ConvertTo-DetectionVersion $_.Version }", script);

        // Execute ConvertTo-DetectionVersion in PowerShell against 1-part, 3-part, 4-part, and suffixed versions.
        using var ps = PowerShell.Create();
        var ast = Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
        var fn = ast.FindAll(a => a is FunctionDefinitionAst { Name: "ConvertTo-DetectionVersion" }, true)
            .Cast<FunctionDefinitionAst>()
            .Single()
            .Extent.Text;
        ps.AddScript(fn + """

            $v1 = ConvertTo-DetectionVersion '2'
            $v2 = ConvertTo-DetectionVersion '1.2.3'
            $v3 = ConvertTo-DetectionVersion '2.0.0.1'
            $v4 = ConvertTo-DetectionVersion '2.1.0-beta'
            @($v1.ToString(), ($v3 -ge $v1), ($v2 -ge $v1), ($v4 -ge $v1))
            """);
        var results = ps.Invoke().Select(r => r.BaseObject?.ToString()).ToList();
        Assert.False(ps.HadErrors, string.Join(Environment.NewLine, ps.Streams.Error.Select(e => e.ToString())));
        Assert.Equal(["2.0.0.0", "True", "False", "True"], results);
    }
}
