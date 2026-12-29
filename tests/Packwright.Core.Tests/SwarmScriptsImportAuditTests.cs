using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Packwright.Core.Catalog;
using Packwright.Core.Editing;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>Regression tests for PowerShell 5.1 generation, import fidelity, step catalogue formatting, and editor completions.</summary>
public sealed class SwarmScriptsImportAuditTests
{
    private static readonly ScriptCommands DefaultCommands = new(PsadtCommandCatalog.Default, new HashSet<string>(), HasExtensions: false);

    private static PowerShell CreateStrictShell(string? preloadScript = null)
    {
        var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.AddScript("Set-StrictMode -Version 1\n$ErrorActionPreference = 'Stop'");
        if (!string.IsNullOrEmpty(preloadScript))
        {
            ps.AddScript(preloadScript);
        }

        _ = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join("\n", ps.Streams.Error.Select(e => e.ToString())));
        ps.Commands.Clear();
        return ps;
    }

    private static List<string> InvokeLines(PowerShell ps, string script)
    {
        ps.Commands.Clear();
        ps.Streams.ClearStreams();
        var output = ps.AddScript(script).Invoke();
        Assert.Empty(ps.Streams.Error);
        return output.Select(o => o?.BaseObject?.ToString() ?? string.Empty).ToList();
    }

    private sealed class DisposableResult : IDisposable
    {
        public int ExitCode { get; init; }

        public string[] StdOut { get; init; } = [];

        public string[] StdErr { get; init; } = [];

        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    // ------------------------------------------------------------------ Editing / ScriptSuggestions

    [Theory]
    [InlineData("", -5, false)]
    [InlineData("", 0, false)]
    [InlineData("", 1, false)]
    [InlineData("", 10, false)]
    [InlineData("x ", 5, false)]
    [InlineData("- ", 10, false)]
    [InlineData("Wri", 99, true)]
    [InlineData("Write-ADTLogEntry -", 99, true)]
    public void MayStartHereClampsOutOfRangeCaretsWithoutThrowing(string script, int caret, bool expected)
    {
        Assert.Equal(expected, ScriptSuggestions.MayStartHere(script, caret));
    }

    [Fact]
    public void CompletionAtCrLfBoundaryNeverSplitsTheLineBreak()
    {
        const string script = "Write-ADTL\r\nGet-Date";
        var lfIndex = script.IndexOf('\n');

        // Caret sitting between \r and \n should snap before \r rather than inserting inside \r\n.
        var atBoundary = ScriptSuggestions.At(script, lfIndex, 0, DefaultCommands, []);
        Assert.NotNull(atBoundary);
        var boundaryEdit = atBoundary.Edit(atBoundary.Matches.First(m => m.Label == "Write-ADTLogEntry"), "\r\n");
        var updatedBoundary = boundaryEdit.ApplyTo(script);
        Assert.Equal("Write-ADTLogEntry\r\nGet-Date", updatedBoundary);
        Assert.DoesNotContain("\rWrite", updatedBoundary, StringComparison.Ordinal);

        // A 1-char selection covering only the \n of \r\n must also keep the CRLF pair intact.
        var atLfSelection = ScriptSuggestions.At(script, lfIndex, 1, DefaultCommands, []);
        Assert.NotNull(atLfSelection);
        var lfSelectionEdit = atLfSelection.Edit(atLfSelection.Matches.First(m => m.Label == "Write-ADTLogEntry"), "\r\n");
        Assert.Equal("Write-ADTLogEntry\r\nGet-Date", lfSelectionEdit.ApplyTo(script));

        // A selection ending right between \r and \n trims back to before \r.
        var atWordToCr = ScriptSuggestions.At(script, 0, lfIndex, DefaultCommands, []);
        Assert.NotNull(atWordToCr);
        var wordEdit = atWordToCr.Edit(atWordToCr.Matches.First(m => m.Label == "Write-ADTLogEntry"), "\r\n");
        Assert.Equal("Write-ADTLogEntry\r\nGet-Date", wordEdit.ApplyTo(script));
    }

    [Fact]
    public void ColonBoundParameterValuesAreSuggestedAndInsertedInQuotes()
    {
        const string emptyColon = "Copy-ADTFile -FileCopyMode:";
        var list = ScriptSuggestions.At(emptyColon, emptyColon.Length, 0, DefaultCommands, []);
        Assert.NotNull(list);
        Assert.All(list.Matches, m => Assert.Equal(SuggestionKind.Value, m.Kind));
        Assert.Contains(list.Matches, m => m.Label == "Robocopy");
        var edit = list.Edit(list.Matches.First(m => m.Label == "Robocopy"));
        Assert.Equal("Copy-ADTFile -FileCopyMode:'Robocopy'", edit.ApplyTo(emptyColon));

        const string partialColon = "Copy-ADTFile -FileCopyMode:Rob";
        var partialList = ScriptSuggestions.At(partialColon, partialColon.Length, 0, DefaultCommands, []);
        Assert.NotNull(partialList);
        Assert.Equal("Robocopy", Assert.Single(partialList.Matches).Label);
        var partialEdit = partialList.Edit(partialList.Matches[0]);
        Assert.Equal("Copy-ADTFile -FileCopyMode:'Robocopy'", partialEdit.ApplyTo(partialColon));

        // Switches, unknown parameters, common parameters, and foreign-module calls do not fall back to suggesting parameter names after ':'.
        Assert.Null(ScriptSuggestions.At("Copy-ADTFile -Recurse:", "Copy-ADTFile -Recurse:".Length, 0, DefaultCommands, []));
        Assert.Null(ScriptSuggestions.At("Copy-ADTFile -NoSuchParam:", "Copy-ADTFile -NoSuchParam:".Length, 0, DefaultCommands, []));
        Assert.Null(ScriptSuggestions.At("Copy-ADTFile -ErrorAction:", "Copy-ADTFile -ErrorAction:".Length, 0, DefaultCommands, []));
        Assert.Null(ScriptSuggestions.At(@"Contoso\Copy-ADTFile -FileCopyMode:", @"Contoso\Copy-ADTFile -FileCopyMode:".Length, 0, DefaultCommands, []));
    }

    // ------------------------------------------------------------------ Catalog

    [Fact]
    public void CommandCatalogExtractsArrayValidateSetAndRestoresRewrittenDynamicAttributeVariables()
    {
        var toolkitDir = ScriptSuggestionTests.StandIn("4.2.9", """
            function Invoke-ADTCustomAction
            {
                [CmdletBinding()]
                param
                (
                    [Parameter(Mandatory = $true, ParameterSetName = 'StaticSet')]
                    [ValidateSet(('Fast', 'Thorough', 'fast'))]
                    [System.String]$Mode
                )

                dynamicparam
                {
                    ${configuration} = [System.Management.Automation.ParameterAttribute]@{
                        Mandatory = $true
                    }
                    ${configuration}.ParameterSetName = 'DynamicSet'
                    $attrs = [System.Collections.ObjectModel.Collection[System.Attribute]]::new()
                    $attrs.Add(${configuration})
                    $attrs.Add([System.Management.Automation.ValidateSetAttribute]::new('Machine', 'User'))
                    $param = [System.Management.Automation.RuntimeDefinedParameter]::new('Scope', [System.String], $attrs)
                    $dict = [System.Management.Automation.RuntimeDefinedParameterDictionary]::new()
                    $dict.Add('Scope', $param)
                    return $dict
                }
            }
            """);

        var catalog = PsadtCommandCatalog.ForToolkit(toolkitDir);
        var cmd = catalog.Get("Invoke-ADTCustomAction");
        Assert.NotNull(cmd);

        var mode = cmd.Find("Mode");
        Assert.NotNull(mode);
        Assert.Equal(["Fast", "Thorough"], mode.ValidValues);

        var scope = cmd.Find("Scope");
        Assert.NotNull(scope);
        Assert.Equal(["Machine", "User"], scope.ValidValues);
        Assert.True(scope.Sets.TryGetValue("DynamicSet", out var mandatory) && mandatory);
    }

    [Fact]
    public void PackageFilePathsWithLeadingSlashesStayUnderDirFilesWhileQualifiedPathsStayLiteral()
    {
        var slashStep = StepCatalog.Create("msi", new Dictionary<string, string>
        {
            ["Action"] = "Install",
            ["FilePath"] = "/x64/ContosoAgent.msi",
        });
        var backslashStep = StepCatalog.Create("msi", new Dictionary<string, string>
        {
            ["Action"] = "Install",
            ["FilePath"] = @"\x64\ContosoAgent.msi",
        });
        var driveStep = StepCatalog.Create("exe", new Dictionary<string, string>
        {
            ["FilePath"] = @"C:\Installers\setup.exe",
        });
        var uncStep = StepCatalog.Create("exe", new Dictionary<string, string>
        {
            ["FilePath"] = @"\\server\share\setup.exe",
        });

        Assert.Contains("\"$($adtSession.DirFiles)\\x64\\ContosoAgent.msi\"", string.Join('\n', StepEmitter.Emit(slashStep)));
        Assert.Contains("\"$($adtSession.DirFiles)\\x64\\ContosoAgent.msi\"", string.Join('\n', StepEmitter.Emit(backslashStep)));
        Assert.Contains("'C:\\Installers\\setup.exe'", string.Join('\n', StepEmitter.Emit(driveStep)));
        Assert.Contains("'\\\\server\\share\\setup.exe'", string.Join('\n', StepEmitter.Emit(uncStep)));
    }

    [Fact]
    public void RegistryStepsNormalizeTypeCasingQuoteLeadingPlusNumbersAndSplitCarriageReturnMultiStrings()
    {
        var multiStep = StepCatalog.Create("set-reg", new Dictionary<string, string>
        {
            ["LiteralPath"] = @"HKLM\SOFTWARE\Contoso",
            ["Name"] = "Endpoints",
            ["Type"] = "multistring",
            ["Value"] = "https://one.contoso.test\rhttps://two.contoso.test",
        });
        var multiLiteralStep = StepCatalog.Create("set-reg", new Dictionary<string, string>
        {
            ["LiteralPath"] = @"HKLM\SOFTWARE\Contoso",
            ["Name"] = "Endpoints",
            ["Type"] = "multistring",
            ["Value"] = "a$1\rb$2",
            ["LiteralData"] = "true",
        });
        var plusDwordStep = StepCatalog.Create("set-reg", new Dictionary<string, string>
        {
            ["LiteralPath"] = @"HKLM\SOFTWARE\Contoso",
            ["Name"] = "Count",
            ["Type"] = "dword",
            ["Value"] = "+1",
        });
        var binaryStep = StepCatalog.Create("set-reg", new Dictionary<string, string>
        {
            ["LiteralPath"] = @"HKLM\SOFTWARE\Contoso",
            ["Name"] = "Payload",
            ["Type"] = "binary",
            ["Value"] = "0A 1B 2C",
        });

        var multiCode = string.Join('\n', StepEmitter.Emit(multiStep));
        var multiLiteralCode = string.Join('\n', StepEmitter.Emit(multiLiteralStep));
        var plusDwordCode = string.Join('\n', StepEmitter.Emit(plusDwordStep));
        var binaryCode = string.Join('\n', StepEmitter.Emit(binaryStep));

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(multiCode));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(multiLiteralCode));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(plusDwordCode));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(binaryCode));

        Assert.Contains("-Value @('https://one.contoso.test', 'https://two.contoso.test') -Type MultiString", multiCode);
        Assert.Contains("-Value ([string[]]@('a$1', 'b$2')) -Type MultiString", multiLiteralCode);
        Assert.Contains("-Value '+1' -Type DWord", plusDwordCode);
        Assert.Contains("-Value ([byte[]]@(0x0A, 0x1B, 0x2C)) -Type Binary", binaryCode);
    }

    [Fact]
    public void CodeFieldsWithInlineCommentsOrCarriageReturnsEmitValidPowerShell()
    {
        var inlineCommentStep = StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = "Contoso Agent",
            ["FilterScript"] = "$_.DisplayVersion -lt '2.0' # only legacy 1.x builds",
        });
        var crStep = StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = "Contoso Agent",
            ["FilterScript"] = "$ver = $_.DisplayVersion\r$ver -lt '2.0'",
        });

        var inlineCode = string.Join('\n', StepEmitter.Emit(inlineCommentStep));
        var crCode = string.Join('\n', StepEmitter.Emit(crStep));

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(inlineCode));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(crCode));
        Assert.Contains("# only legacy 1.x builds\n", inlineCode);
        Assert.Contains("$ver = $_.DisplayVersion\n", crCode);
    }

    // ------------------------------------------------------------------ Import

    [Fact]
    public void AllUsersRegistryWrapperFallsBackToCustomStepWhenInnerCommandUsesSplatPositionalOrMissingPath()
    {
        const string steps = """
            $dynamicReg = @{ LiteralPath = 'HKCU:\Software\Contoso'; Name = 'Mode'; Value = 'Auto'; Type = 'String' }
            Invoke-ADTAllUsersRegistryAction -ScriptBlock { Set-ADTRegistryKey @dynamicReg -SID $_.SID }
            Invoke-ADTAllUsersRegistryAction -ScriptBlock { Remove-ADTRegistryKey 'HKCU:\Software\Contoso' -SID $_.SID }
            Invoke-ADTAllUsersRegistryAction -ScriptBlock { Set-ADTRegistryKey -Name 'Orphan' -Value '1' -SID $_.SID }
            """;

        var script = File.ReadAllText(TestPaths.V4Template).Replace("## <Perform Installation tasks here>", steps);
        var result = ScriptImporter.ImportText(script);
        Assert.True(result.Success);

        Assert.DoesNotContain(result.Project.Install.Main, s => s.Type is "set-reg-allusers" or "remove-reg-allusers");
        var regenerated = ScriptGenerator.Generate(result.Project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(regenerated));
        Assert.Contains("@dynamicReg", regenerated);
        Assert.Contains("Remove-ADTRegistryKey 'HKCU:\\Software\\Contoso'", regenerated);
    }

    [Fact]
    public void SplatBlockStaysCustomWhenTargetCommandAlsoReadsTheSplatVariable()
    {
        const string steps = """
            $procParams = @{
                FilePath = 'setup.exe'
                WorkingDirectory = 'C:\Temp\Stage'
            }
            Start-ADTProcess @procParams -ArgumentList "/stage=$($procParams.WorkingDirectory)"
            """;

        var script = File.ReadAllText(TestPaths.V4Template).Replace("## <Perform Installation tasks here>", steps);
        var result = ScriptImporter.ImportText(script);
        Assert.True(result.Success);

        var custom = Assert.Single(result.Project.Install.Main);
        Assert.Equal("custom", custom.Type);
        Assert.Contains("$procParams = @{", custom.Get("Script"));
        Assert.Contains("$($procParams.WorkingDirectory)", custom.Get("Script"));

        var regenerated = ScriptGenerator.Generate(result.Project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(regenerated));
    }

    [Fact]
    public void ModuleQualifiedToolkitCallsAndAsUserGuidFilePathsImportCleanly()
    {
        const string steps = """
            PSAppDeployToolkit\Start-ADTProcess -FilePath 'setup.exe' -NoWait -ArgumentList '/S'
            Start-ADTMsiProcessAsUser -Action Uninstall -FilePath '{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}'
            Start-ADTMsiProcessAsUser -Action Repair -FilePath 'agent.msi' -ProductCode '{11111111-2222-3333-4444-555555555555}'
            """;

        var script = File.ReadAllText(TestPaths.V4Template).Replace("## <Perform Installation tasks here>", steps);
        var result = ScriptImporter.ImportText(script);
        Assert.True(result.Success);
        Assert.Equal(3, result.Project.Install.Main.Count);

        var exe = result.Project.Install.Main[0];
        Assert.Equal("exe", exe.Type);
        Assert.Equal("true", exe.Get("NoWait"));
        Assert.Equal("/S", exe.Get("ArgumentList"));

        var asUserUninstall = result.Project.Install.Main[1];
        Assert.Equal("msi-user", asUserUninstall.Type);
        Assert.Equal("{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", asUserUninstall.Get("ProductCode"));
        Assert.Equal(string.Empty, asUserUninstall.Get("FilePath"));

        var asUserBoth = result.Project.Install.Main[2];
        Assert.Equal("msi-user", asUserBoth.Type);
        Assert.Equal("{11111111-2222-3333-4444-555555555555}", asUserBoth.Get("ProductCode"));
        Assert.Equal("agent.msi", asUserBoth.Get("FilePath"));
    }

    [Fact]
    public void V3CopyFilePreservesDynamicContinueFileCopyOnErrorVariable()
    {
        const string steps = """
            $keepGoing = $false
            Copy-File -Path "$dirSupportFiles\app.cfg" -Destination 'C:\ProgramData\Contoso\app.cfg' -ContinueFileCopyOnError $keepGoing
            """;

        var v3 = File.ReadAllText(TestPaths.V3Template).Replace("## <Perform Installation tasks here>", steps);
        var result = ScriptImporter.ImportText(v3);
        Assert.True(result.Success);

        var regenerated = ScriptGenerator.Generate(result.Project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(regenerated));
        Assert.Contains("-ContinueFileCopyOnError:$keepGoing", regenerated);
    }

    [Fact]
    public void ScriptsAndManifestsWithCarriageReturnOnlyLineEndingsImportCleanly()
    {
        var waitStep = StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = "Legacy Contoso Agent",
            ["WaitUntilRemoved"] = "true",
        });
        waitStep.Note = "Clean old copy before install";
        var steps = string.Join("\n", StepEmitter.Emit(waitStep)) + "\n" + """
            if ($env:CONTOSO_EXTRA -eq '1')
            {
                ${configuration} = 'standard'
                Write-ADTLogEntry -Message "Mode: ${configuration}"
            }
            """;

        var crScript = File.ReadAllText(TestPaths.V4Template)
            .Replace("## <Perform Installation tasks here>", steps)
            .Replace("\r\n", "\r")
            .Replace("\n", "\r");

        var result = ScriptImporter.ImportText(crScript);
        Assert.True(result.Success);
        Assert.Equal(2, result.Project.Install.Main.Count);

        var uninstall = result.Project.Install.Main[0];
        Assert.Equal("uninstall-app", uninstall.Type);
        Assert.Equal("true", uninstall.Get("WaitUntilRemoved"));
        Assert.Equal("Clean old copy before install", uninstall.Note);

        var custom = result.Project.Install.Main[1];
        Assert.Equal("custom", custom.Type);
        Assert.DoesNotContain("\r", custom.Get("Script"));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(ScriptGenerator.Generate(result.Project)));

        var data = Psd1Reader.Read("@{\r    Greeting = @\"\rTab:`tand $expanded\r\"@\r}");
        Assert.Equal("Tab:\tand $expanded", Psd1Reader.GetString(data, "Greeting"));

        var logScript = File.ReadAllText(TestPaths.V4Template)
            .Replace("## <Perform Installation tasks here>", "Write-ADTLogEntry -Message @\"\nLiteral `$token and $expanded\n\"@")
            .Replace("\r\n", "\r")
            .Replace("\n", "\r");
        var logStep = Assert.Single(ScriptImporter.ImportText(logScript).Project.Install.Main);
        Assert.Equal("Literal `$token and $expanded", logStep.Get("Message"));
    }

    [Fact]
    public void RegistryImportTrimsTrailingBackslashAndRejectsEmptyOrDoubleSlashSubkeys()
    {
        var entries = RegistryImport.Parse("""
            Windows Registry Editor Version 5.00

            [HKEY_LOCAL_MACHINE\SOFTWARE\Contoso\Agent\]
            "Channel"="Stable"
            """);

        var entry = Assert.Single(entries);
        Assert.Equal(@"HKLM\SOFTWARE\Contoso\Agent", entry.Key);
        Assert.Equal("Channel", entry.Name);
        Assert.Equal("Stable", entry.Value);

        Assert.Throws<FormatException>(() => RegistryImport.Parse("Windows Registry Editor Version 5.00\r\n\r\n[HKEY_LOCAL_MACHINE\\\\]\r\n\"A\"=\"B\""));
        Assert.Throws<FormatException>(() => RegistryImport.Parse("Windows Registry Editor Version 5.00\r\n\r\n[HKEY_LOCAL_MACHINE\\\\SOFTWARE\\Contoso]\r\n\"A\"=\"B\""));
    }

    // ------------------------------------------------------------------ Generation

    [Fact]
    public void CurrentConfigHiveIsHandledConsistentlyAcrossRegistryStepsDetectionAndRemoval()
    {
        Assert.Equal(@"Registry::HKEY_CURRENT_CONFIG\Software\Fonts", StepEmitter.NormalizeRegistryProviderPath(@"HKCC\Software\Fonts"));
        Assert.Equal(@"Registry::HKEY_CURRENT_CONFIG\Software\Fonts", StepEmitter.NormalizeRegistryProviderPath(@"HKEY_CURRENT_CONFIG\Software\Fonts"));
        Assert.Equal(@"Registry::HKEY_CURRENT_CONFIG\Software\Fonts", StepEmitter.NormalizeRegistryProviderPath(@"Registry::HKCC:\Software\Fonts"));

        // DetectionTestGenerator supports HKCC / HKEY_CURRENT_CONFIG without syntax errors.
        var project = ProjectFactory.CreateEmpty();
        project.App.Vendor = "Contoso";
        project.App.Name = "Display Helper";
        project.App.Version = "1.0.0";
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.Registry,
            Path = @"HKCC\Software\Fonts",
            Item = "LogPixels",
            RegistryType = RegistryDetectionType.Exists,
        });

        var detectionTest = DetectionTestGenerator.Script(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(detectionTest));
        Assert.Contains("[Microsoft.Win32.RegistryHive]::CurrentConfig", detectionTest);

        // RemovalPlan does not mistake HKCC for a per-user HKCU subkey.
        project.Uninstall.Post.Add(StepCatalog.Create("remove-leftovers", new Dictionary<string, string>
        {
            ["UserKeys"] = "HKCC\\Software\\Fonts\\Contoso\nHKCU\\Software\\Contoso",
        }));
        var plan = RemovalPlan.For(project);
        Assert.Equal([@"Software\Contoso"], plan.Cleanup.UserKeys);

        // RemovalRemediation treats Registry::HKEY_CURRENT_CONFIG as a registry path and protects SYSTEM under it.
        var remediation = RemovalRemediation.RemediationScript(project, plan);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(remediation));
        using var ps = RemovalRemediationTests.Shell(remediation);
        var outcome = InvokeLines(ps, """
            $cleanupProblems = [System.Collections.Generic.List[string]]::new()
            $script:removedPaths = [System.Collections.Generic.List[string]]::new()
            function Test-Path($LiteralPath) { return -not $script:removedPaths.Contains($LiteralPath) }
            function Remove-Item($LiteralPath, [switch]$Recurse, [switch]$Force) { $script:removedPaths.Add($LiteralPath) }
            $logs = [System.Collections.Generic.List[string]]::new()
            function Write-Log([string]$Message) { $logs.Add($Message) }
            Remove-Leftover 'Registry::HKEY_CURRENT_CONFIG\SYSTEM'
            Remove-Leftover 'Registry::HKEY_CURRENT_CONFIG\Software\Contoso'
            "$($script:removedPaths.Count)|$($script:removedPaths[0])|$($cleanupProblems.Count)|$($logs.Count)"
            """);
        Assert.Equal(["1|Registry::HKEY_CURRENT_CONFIG\\Software\\Contoso|1|1"], outcome);
    }

    [Theory]
    [InlineData(false, "1", "ran")]
    [InlineData(false, "0", "skipped")]
    [InlineData(true, "0", "ran")]
    [InlineData(true, "1", "skipped")]
    public void StepConditionsEndingWithInlineCommentsEmitValidPowerShellAndExecuteCorrectly(bool negate, string flagValue, string expected)
    {
        var step = StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "Conditional step" });
        step.Condition = new StepCondition
        {
            Kind = ConditionKind.Expression,
            Value = "$flag -eq '1' # tenant gate",
            Negate = negate,
        };

        var emitted = string.Join('\n', StepEmitter.Emit(step));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(emitted));

        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Contoso Agent";
        project.Install.Main.Add(step);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(ScriptGenerator.Generate(project)));

        using var ps = CreateStrictShell();
        var result = InvokeLines(ps, $$"""
            $flag = '{{flagValue}}'
            $state = 'skipped'
            function Write-ADTLogEntry($Message) { $script:state = 'ran' }
            {{emitted}}
            $state
            """);
        Assert.Equal([expected], result);
    }

    [Fact]
    public void UpgradeRedirectedSysWow64UninstallerForwardsAdditionalArgumentsAndWaitForChildProcesses()
    {
        using var ps = CreateStrictShell(UpgradeScript.Functions);
        var output = InvokeLines(ps, """
            $adtSession = [pscustomobject]@{ Code = 0 }
            $adtSession | Add-Member -MemberType ScriptMethod -Name GetExitCode -Value { $this.Code }
            $adtSession | Add-Member -MemberType ScriptMethod -Name SetExitCode -Value { param([int]$Code) $this.Code = $Code }

            $sys32 = 'C:\Windows\system32\config\systemprofile\AppData\Local\Fabrikam\unins000.exe'
            $wow64 = 'C:\Windows\SysWOW64\config\systemprofile\AppData\Local\Fabrikam\unins000.exe'
            $regPath = 'Microsoft.PowerShell.Core\Registry::HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Fabrikam'
            $script:stillPresent = $true
            $script:captured = $null

            function Write-ADTLogEntry($Message, $Severity) { }
            function Close-ADTSession($ExitCode) { throw "Unexpected Close-ADTSession $ExitCode" }
            function Get-Process { @() }
            function Start-Sleep($Seconds) { }
            function Test-Path($LiteralPath) {
                if ($LiteralPath -eq $sys32) { return $false }
                if ($LiteralPath -eq $wow64) { return $true }
                if ($LiteralPath -eq $regPath) { return $script:stillPresent }
                return $false
            }
            function Start-ADTProcess {
                param($FilePath, $ArgumentList, [switch]$WaitForChildProcesses, $ErrorAction)
                $script:captured = [pscustomobject]@{
                    FilePath = $FilePath
                    ArgType = $ArgumentList.GetType().FullName
                    ArgumentList = $ArgumentList
                    WaitForChildProcesses = [bool]$WaitForChildProcesses
                }
                $script:stillPresent = $false
            }

            $item = [pscustomobject]@{
                Text = 'Fabrikam Notes 4.0'
                Path = $regPath
                App = [pscustomobject]@{
                    WindowsInstaller = $false
                    QuietUninstallStringFilePath = ''
                    UninstallStringFilePath = $sys32
                }
                Rule = @{
                    ArgumentList = '/VERYSILENT /SUPPRESSMSGBOXES'
                    AdditionalArgumentList = '/NORESTART'
                    WaitForChildProcesses = $true
                }
            }

            Remove-PackwrightUpgradeApp -Application @($item)
            "$($script:captured.FilePath)|$($script:captured.ArgType)|$($script:captured.ArgumentList)|$($script:captured.WaitForChildProcesses)"
            """);

        Assert.Equal([@"C:\Windows\SysWOW64\config\systemprofile\AppData\Local\Fabrikam\unins000.exe|System.String|/VERYSILENT /SUPPRESSMSGBOXES /NORESTART|True"], output);
    }

    [Fact]
    public void LiveProgressRecordsFailingExitCodeOnThrowHandlesNullShellExecuteAndDisposesProcessResult()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe).WithProgressWindow();
        var helperScript = string.Join("\n\n", LiveProgress.HelperFunctionsFor(project));
        Assert.NotEmpty(helperScript);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(helperScript));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(LiveProgress.InvokeProcessFunction));

        var disposableResult = new DisposableResult { ExitCode = 0, StdOut = ["ok"] };
        using var ps = CreateStrictShell(helperScript);
        ps.Runspace.SessionStateProxy.SetVariable("disposableResult", disposableResult);

        var lines = InvokeLines(ps, """
            $adtSession = [pscustomobject]@{
                Code = 0
                AppSuccessExitCodes = @(0)
                AppRebootExitCodes = @(1641, 3010)
                SuppressRebootPassThru = $false
            }
            $adtSession | Add-Member -MemberType ScriptMethod -Name IsSilent -Value { $false }
            $adtSession | Add-Member -MemberType ScriptMethod -Name SetExitCode -Value { param([int]$Code) $this.Code = $Code }
            $adtSession | Add-Member -MemberType ScriptMethod -Name GetExitCode -Value { $this.Code }
            function Write-ADTLogEntry($Message, $Severity) { }
            function Show-ADTInstallationProgress($StatusMessage, $StatusMessageDetail, $StatusBarPercentage) { }
            function Close-ADTSession($ExitCode) { throw "Unexpected Close-ADTSession $ExitCode" }

            # 1. Exhausted failure with -ThrowOnFailure records the real process exit code on $adtSession.
            $threw = $false
            try { Complete-PackwrightExitCode -ExitCode 1618 -ThrowOnFailure } catch { $threw = $true }
            $recordedOnThrow = $adtSession.GetExitCode()

            # 2. ContinueOnError pattern restores $exitCodeBefore after catching.
            $adtSession.SetExitCode(0)
            $exitCodeBefore = $adtSession.GetExitCode()
            try { Complete-PackwrightExitCode -ExitCode 1603 -ThrowOnFailure } catch { $adtSession.SetExitCode($exitCodeBefore) }
            $restoredAfterCatch = $adtSession.GetExitCode()

            # 3. UseShellExecute returning $null from Start-ADTProcess returns early without evaluating exit code 0 against @(3010).
            function Start-ADTProcess {
                param($FilePath, [switch]$UseShellExecute, [switch]$NoWait, [switch]$PassThru)
                if ($UseShellExecute) { return $null }
                return [pscustomobject]@{ Task = [System.Threading.Tasks.Task]::FromResult([object]$disposableResult) }
            }
            Invoke-PackwrightProcess -FilePath 'readme.html' -UseShellExecute -SuccessExitCodes @(3010) -ProgressMessage 'Opening'

            # 4. Non-ShellExecute awaits the task and disposes an IDisposable result in finally.
            Invoke-PackwrightProcess -FilePath 'setup.exe' -ProgressMessage 'Installing'
            "$threw|$recordedOnThrow|$restoredAfterCatch|$($disposableResult.Disposed)"
            """);

        Assert.Equal(["True|1618|0|True"], lines);
        Assert.True(disposableResult.Disposed);
    }

    [Fact]
    public void RemovalRemediationScriptsRemainPureAsciiWithoutBomAndCleanReadOnlyStagesAndPublishPages()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.App.Vendor = "Fabrikam — Café’s";
        project.App.Name = "Notes “Pro”";
        project.Intune.ScopeTags = "Europe — West";
        project.Uninstall.Post.Add(StepCatalog.Create("remove-leftovers", new Dictionary<string, string>
        {
            ["Folders"] = @"C:\ProgramData\Fabrikam\Notes",
            ["ProfilePaths"] = @"AppData\Local\Fabrikam\Notes",
            ["UserKeys"] = @"HKCU\Software\Fabrikam\Notes",
            ["Tasks"] = @"\Fabrikam\Notes Updater",
        }));

        using var temp = TestPaths.Temp();
        RemovalRemediation.Export(temp.Path, project);

        foreach (var fileName in new[] { RemovalRemediation.DetectionFile, RemovalRemediation.RemediationFile })
        {
            var path = Path.Combine(temp.Path, fileName);
            var bytes = File.ReadAllBytes(path);
            Assert.False(bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }), $"{fileName} must not have a UTF-8 BOM.");
            Assert.True(bytes.All(b => b <= 0x7F), $"{fileName} must remain pure 7-bit ASCII.");
            Assert.True(bytes.Length < RemovalRemediation.WarnScriptBytes, $"{fileName} exceeded warning size ({bytes.Length} B).");
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(File.ReadAllText(path)));
        }

        var remediationText = File.ReadAllText(Path.Combine(temp.Path, RemovalRemediation.RemediationFile));
        Assert.Contains("FinalReleaseComObject($shell)", remediationText);

        var publishPath = Path.Combine(temp.Path, RemovalRemediation.PublishFile);
        var publishText = File.ReadAllText(publishPath);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(publishText));
        Assert.Contains("ConvertTo-Json -InputObject $scriptPackage -Depth 5 -Compress", publishText);

        // Verify @odata.nextLink pagination works when Invoke-MgGraphRequest returns PSCustomObject pages under StrictMode.
        using var ps = CreateStrictShell();
        var paged = InvokeLines(ps, """
            $calls = 0
            function Invoke-MgGraphRequest($Method, $Uri) {
                $script:calls++
                if ($script:calls -eq 1) {
                    return [pscustomobject]@{
                        value = @([pscustomobject]@{ id = '1'; displayName = 'Default' })
                        '@odata.nextLink' = 'https://graph.microsoft.com/beta/next'
                    }
                }
                return [pscustomobject]@{
                    value = @([pscustomobject]@{ id = '42'; displayName = 'Europe - West' })
                }
            }
            $scopeTags = @()
            $next = 'https://graph.microsoft.com/beta/deviceManagement/roleScopeTags'
            while ($next)
            {
                $page = Invoke-MgGraphRequest -Method GET -Uri $next
                if ($null -ne $page -and $page.value) { $scopeTags += @($page.value) }
                $next = if ($null -eq $page) { $null } elseif ($page -is [System.Collections.IDictionary]) { $page['@odata.nextLink'] } elseif ($page.PSObject.Properties['@odata.nextLink']) { $page.'@odata.nextLink' } else { $null }
            }
            "$($scopeTags.Count)|$($scopeTags[1].id)"
            """);
        Assert.Equal(["2|42"], paged);

        // Verify ReadOnly staged file + directory cleanup succeeds cleanly in PowerShell 5.1.
        var stageDir = Path.Combine(temp.Path, "Packwright-ROStage");
        Directory.CreateDirectory(stageDir);
        var stagedScript = Path.Combine(stageDir, "Remediate.ps1");
        File.WriteAllText(stagedScript, "# staged");
        File.SetAttributes(stagedScript, FileAttributes.ReadOnly);
        File.SetAttributes(stageDir, File.GetAttributes(stageDir) | FileAttributes.ReadOnly);

        ps.Runspace.SessionStateProxy.SetVariable("stagePath", stageDir);
        var cleaned = InvokeLines(ps, """
            $item = Get-Item -LiteralPath $stagePath -Force -ErrorAction SilentlyContinue
            if ($item -and $item.PSIsContainer -and !($item.Attributes -band [IO.FileAttributes]::ReparsePoint))
            {
                $scriptPath = Join-Path $stagePath 'Remediate.ps1'
                if ([System.IO.File]::Exists($scriptPath))
                {
                    $scriptAttrs = [System.IO.File]::GetAttributes($scriptPath)
                    if ($scriptAttrs -band [IO.FileAttributes]::ReadOnly)
                    {
                        [System.IO.File]::SetAttributes($scriptPath, ($scriptAttrs -band (-bnot [IO.FileAttributes]::ReadOnly)))
                    }
                    [System.IO.File]::Delete($scriptPath)
                }
                if ($item.Attributes -band [IO.FileAttributes]::ReadOnly)
                {
                    $item.Attributes = $item.Attributes -band (-bnot [IO.FileAttributes]::ReadOnly)
                }
                [System.IO.Directory]::Delete($stagePath)
            }
            [System.IO.Directory]::Exists($stagePath).ToString()
            """);
        Assert.Equal(["False"], cleaned);
    }

    [Fact]
    public void EveryStepChoiceFieldMatchesTheBundledCommandCatalogValidValues()
    {
        var catalog = PsadtCommandCatalog.Default;
        var serviceStartMode = catalog.Get("Set-ADTServiceStartMode")?.Find("StartMode");
        Assert.NotNull(serviceStartMode);
        Assert.Equal(["Automatic", "Automatic (Delayed Start)", "Manual", "Disabled", "Boot", "System"], serviceStartMode.ValidValues);

        const string prompt = "Set-ADTServiceStartMode -StartMode ";
        var suggestions = ScriptSuggestions.At(prompt, prompt.Length, 0, DefaultCommands, []);
        Assert.NotNull(suggestions);
        Assert.Equal(
            ["Automatic", "Automatic (Delayed Start)", "Boot", "Disabled", "Manual", "System"],
            suggestions.Matches.Select(m => m.Label).OrderBy(l => l, StringComparer.Ordinal).ToArray());

        var checkedFields = 0;
        foreach (var stepDef in StepCatalog.All)
        {
            if (stepDef.Command is not { Length: > 0 } commandName || catalog.Get(commandName) is not { } cmdInfo)
            {
                continue;
            }

            foreach (var field in stepDef.Fields)
            {
                if (field.Kind != FieldKind.Choice
                    || field.Parameter is not { Length: > 0 } paramName
                    || cmdInfo.Find(paramName) is not { ValidValues.Count: > 0 } paramInfo)
                {
                    continue;
                }

                checkedFields++;
                foreach (var choice in field.Choices)
                {
                    if (string.IsNullOrEmpty(choice))
                    {
                        continue;
                    }

                    Assert.True(
                        paramInfo.ValidValues.Contains(choice, StringComparer.OrdinalIgnoreCase),
                        $"Step '{stepDef.Id}' field '{field.Name}' ({commandName} -{paramName}) offers choice '{choice}', which is missing from bundled ValidValues [{string.Join(", ", paramInfo.ValidValues)}].");
                }
            }
        }

        Assert.True(checkedFields > 0);
    }
}
