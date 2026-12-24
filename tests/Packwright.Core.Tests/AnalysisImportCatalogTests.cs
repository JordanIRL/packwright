using System.IO.Compression;
using System.Text;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.Core.Tests;

public class AnalysisImportCatalogTests
{
    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"packwright-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static PsadtCommandCatalog CreateCatalog42(string root)
    {
        var modDir = Path.Combine(root, "PSAppDeployToolkit");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "PSAppDeployToolkit.psd1"), """
            @{
                ModuleVersion = '4.2.0'
                FunctionsToExport = @(
                    'Remove-ADTDesktopShortcut',
                    'Show-ADTInstallationPrompt',
                    'Show-ADTInstallationRestartPrompt',
                    'Show-ADTNotifyIcon',
                    'Mount-ADTWimFile',
                    'Set-ADTRegistryKey',
                    'Show-ADTDialogBox',
                    'Set-ADTActiveSetup'
                )
            }
            """);
        File.WriteAllText(Path.Combine(modDir, "PSAppDeployToolkit.psm1"), """
            function Remove-ADTDesktopShortcut {
                [CmdletBinding()]
                param(
                    [string[]]$Scope,
                    [Parameter(Mandatory, ParameterSetName='Since')][switch]$SinceSessionStart,
                    [Parameter(Mandatory, ParameterSetName='All')][switch]$RemoveAllShortcuts,
                    [Parameter(Mandatory, ParameterSetName='Filter')][scriptblock]$FilterScript
                )
            }
            function Show-ADTInstallationPrompt {
                [CmdletBinding(DefaultParameterSetName='ShowCustomDialog')]
                param(
                    [Parameter(Mandatory)][string]$Message,
                    [Parameter(Mandatory, ParameterSetName='ShowInputDialog')][switch]$RequestInput,
                    [Parameter(ParameterSetName='ShowInputDialog')][string]$DefaultValue,
                    [Parameter(ParameterSetName='ShowInputDialog')][switch]$SecureInput,
                    [Parameter(Mandatory, ParameterSetName='ShowListDialog')][string[]]$ListItems,
                    [Parameter(ParameterSetName='ShowListDialog')][int]$DefaultIndex,
                    [string]$ButtonRightText,
                    [string]$ButtonLeftText,
                    [string]$ButtonMiddleText,
                    [string]$DefaultButton,
                    [string]$WindowLocation,
                    [switch]$PersistPrompt,
                    [switch]$NoExitOnTimeout,
                    [switch]$NotTopMost,
                    [switch]$AllowMove
                )
            }
            function Show-ADTInstallationRestartPrompt {
                [CmdletBinding(DefaultParameterSetName='Interactive')]
                param(
                    [Parameter(ParameterSetName='Interactive')][Alias('CountdownSeconds', 'Countdown')][timespan]$InteractiveCountdown,
                    [Parameter(ParameterSetName='Interactive')][Alias('CountdownNoHideSeconds', 'CountdownNoHide')][timespan]$InteractiveCountdownNoHide,
                    [Parameter(Mandatory, ParameterSetName='NoCountdown')][Alias('NoCountdown')][switch]$NoInteractiveCountdown,
                    [Parameter(Mandatory, ParameterSetName='Silent')][Alias('SilentRestart')][switch]$AllowSilentRestart,
                    [Parameter(ParameterSetName='Silent')][Alias('SilentCountdownSeconds')][timespan]$SilentCountdown,
                    [switch]$AllowCancel,
                    [switch]$NoForceCloseApps,
                    [switch]$PersistPrompt,
                    [string]$ShutdownReasonText
                )
            }
            function Show-ADTNotifyIcon {
                [CmdletBinding()]
                param([string]$ToolTipText, [switch]$Force)
            }
            function Mount-ADTWimFile {
                [CmdletBinding()]
                param(
                    [Parameter(Mandatory, ParameterSetName='Index')][Parameter(Mandatory, ParameterSetName='Name')][string]$ImagePath,
                    [Parameter(Mandatory, ParameterSetName='Index')][Parameter(Mandatory, ParameterSetName='Name')][string]$Path,
                    [Parameter(Mandatory, ParameterSetName='Index')][int]$Index,
                    [Parameter(Mandatory, ParameterSetName='Name')][string]$Name,
                    [switch]$Force
                )
            }
            function Set-ADTRegistryKey {
                [CmdletBinding()]
                param([Parameter(Mandatory)][Alias('Key')][string]$LiteralPath, [string]$Name, [object]$Value, [string]$Type, [switch]$Wow6432Node, [string]$SID)
            }
            function Show-ADTDialogBox {
                [CmdletBinding()]
                param([Parameter(Mandatory)][string]$Text, [string]$Buttons, [string]$DefaultButton, [string]$Icon, [switch]$NotTopMost)
            }
            function Set-ADTActiveSetup {
                [CmdletBinding(DefaultParameterSetName='Create')]
                param(
                    [Parameter(Mandatory, ParameterSetName='Create')][Parameter(Mandatory, ParameterSetName='CreateNoExecute')][string]$StubExePath,
                    [Parameter(ParameterSetName='Create')][Parameter(ParameterSetName='CreateNoExecute')][string]$Arguments,
                    [switch]$Wow6432Node,
                    [Parameter(Mandatory, ParameterSetName='Purge')][switch]$PurgeActiveSetupKey
                )
            }
            """);
        return PsadtCommandCatalog.ForToolkit(root);
    }

    // ================================================================== Catalog

    [Fact]
    public void ActiveSetupPurgeValidatesAndEmitsOnlyPurgeParameters()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var purge = StepCatalog.Create("active-setup", new Dictionary<string, string>
        {
            ["StubExePath"] = @"$envProgramFiles\Contoso\UserSetup.exe",
            ["Arguments"] = "/configure",
            ["Wow6432Node"] = "true",
            ["PurgeActiveSetupKey"] = "true",
        });
        project.Uninstall.Post.Add(purge);

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);
        Assert.DoesNotContain(issues, i => i.Severity == IssueSeverity.Error && i.Step == purge);

        var emitted = string.Join('\n', StepEmitter.Emit(purge, includeComment: false));
        Assert.Contains("-PurgeActiveSetupKey", emitted, StringComparison.Ordinal);
        Assert.Contains("-Wow6432Node", emitted, StringComparison.Ordinal);
        Assert.DoesNotContain("-StubExePath", emitted, StringComparison.Ordinal);
        Assert.DoesNotContain("-Arguments", emitted, StringComparison.Ordinal);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(emitted));

        // Purge without StubExePath also validates cleanly.
        var purgeOnly = StepCatalog.Create("active-setup", new Dictionary<string, string> { ["PurgeActiveSetupKey"] = "true" });
        project.Uninstall.Post.Add(purgeOnly);
        var issues2 = ProjectValidator.Validate(project, checkFilesOnDisk: false);
        Assert.DoesNotContain(issues2, i => i.Severity == IssueSeverity.Error && i.Step == purgeOnly);

        // Register mode still requires StubExePath.
        var createMissing = StepCatalog.Create("active-setup");
        project.Install.Post.Add(createMissing);
        var issues3 = ProjectValidator.Validate(project, checkFilesOnDisk: false);
        Assert.Contains(issues3, i => i.Severity == IssueSeverity.Error && i.Step == createMissing);
    }

    [Fact]
    public void CustomEmitCommandStepsExposeBuildParametersAndValidateConflicts()
    {
        foreach (var id in new[] { "mount-wim", "set-reg", "remove-desktop-shortcut", "prompt-list", "dialog-box" })
        {
            Assert.NotNull(StepCatalog.Get(id).BuildParameters);
        }

        // mount-wim with both Index and Name now triggers a parameter-set conflict error.
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var badWim = StepCatalog.Create("mount-wim", new Dictionary<string, string>
        {
            ["ImagePath"] = "payload.wim",
            ["Path"] = @"$($adtSession.DirFiles)\Mounted",
            ["Index"] = "1",
            ["Name"] = "MainImage",
        });
        project.Install.Pre.Add(badWim);

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Step == badWim && i.Message.Contains("can't be used together", StringComparison.OrdinalIgnoreCase));

        // remove-desktop-shortcut and prompt-list validate cleanly against a PSADT 4.2 catalog.
        var dir = CreateTempDir("cat42");
        try
        {
            var cat42 = CreateCatalog42(dir);
            var p42 = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            p42.Install.Post.Add(StepCatalog.Create("remove-desktop-shortcut", new Dictionary<string, string> { ["Mode"] = "Since install started", ["Scope"] = "AllUsersDesktop" }));
            p42.Install.Post.Add(StepCatalog.Create("remove-desktop-shortcut", new Dictionary<string, string> { ["Mode"] = "All desktop shortcuts" }));
            p42.Install.Post.Add(StepCatalog.Create("remove-desktop-shortcut", new Dictionary<string, string> { ["Mode"] = "Matching filter", ["FilterScript"] = "$_.Name -like 'Contoso*'" }));
            p42.Install.Post.Add(StepCatalog.Create("prompt-list", new Dictionary<string, string> { ["Message"] = "Pick edition", ["ListItems"] = "Standard\nPro" }));

            var issues42 = ProjectValidator.Validate(p42, checkFilesOnDisk: false, catalog: cat42, toolkitVersion: "4.2.0");
            Assert.DoesNotContain(issues42, i => i.Severity == IssueSeverity.Error && i.Step is not null && p42.Install.Post.Contains(i.Step));
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public void HashtableLiteralDeduplicatesKeysCaseInsensitivelyAndBinaryRegistryHandlesSeparators()
    {
        var literal = StepCatalog.HashtableLiteral("Server=old.contoso.com\nserver=new.contoso.com\nPort=443");
        Assert.DoesNotContain("old.contoso.com", literal, StringComparison.Ordinal);
        Assert.Contains("'server' = 'new.contoso.com'", literal, StringComparison.Ordinal);
        Assert.Contains("'Port' = '443'", literal, StringComparison.Ordinal);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors("$h = " + literal));

        var binStep = StepCatalog.Create("set-reg", new Dictionary<string, string>
        {
            ["LiteralPath"] = @"HKLM:\SOFTWARE\Contoso",
            ["Name"] = "Raw",
            ["Type"] = "Binary",
            ["Value"] = "01-0a\n0xFF, 10",
        });
        var binScript = string.Join('\n', StepEmitter.Emit(binStep, includeComment: false));
        Assert.Contains("([byte[]]@(0x01, 0x0A, 0xFF, 0x10))", binScript, StringComparison.Ordinal);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(binScript));

        var invalidBin = StepCatalog.Create("set-reg", new Dictionary<string, string>
        {
            ["LiteralPath"] = @"HKLM:\SOFTWARE\Contoso",
            ["Name"] = "Bad",
            ["Type"] = "Binary",
            ["Value"] = "not-hex-zz",
        });
        var invalidBinScript = string.Join('\n', StepEmitter.Emit(invalidBin, includeComment: false));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(invalidBinScript));
    }

    [Fact]
    public void CommandCatalogHandlesCaseInsensitiveSetsDuplicateAliasesAndVariableBackedDynamicParams()
    {
        var dir = CreateTempDir("dyncat");
        try
        {
            var modDir = Path.Combine(dir, "PSAppDeployToolkit");
            Directory.CreateDirectory(modDir);
            File.WriteAllText(Path.Combine(modDir, "PSAppDeployToolkit.psd1"), """
                @{
                    ModuleVersion = '4.2.0'
                    FunctionsToExport = @('Invoke-ADTTestDynamic')
                }
                """);
            File.WriteAllText(Path.Combine(modDir, "PSAppDeployToolkit.psm1"), """
                function Invoke-ADTTestDynamic {
                    [CmdletBinding(DefaultParameterSetName = 'ByPath')]
                    param(
                        [Parameter(Mandatory, ParameterSetName = 'bypath')]
                        [Alias('Key')]
                        [string]$LiteralPath
                    )
                    dynamicparam {
                        $dict = [System.Management.Automation.RuntimeDefinedParameterDictionary]::new()

                        $attrs = [System.Collections.ObjectModel.Collection[System.Attribute]]::new()
                        $pAttr = [System.Management.Automation.ParameterAttribute]@{ ParameterSetName = 'ByPath'; Mandatory = $false }
                        $attrs.Add($pAttr)
                        $attrs.Add([System.Management.Automation.AliasAttribute]::new(@('ModeAlias', 'LegacyMode')))
                        $attrs.Add([System.Management.Automation.ValidateSetAttribute]::new(@('Fast', 'Slow')))
                        $dict.Add('Mode', [System.Management.Automation.RuntimeDefinedParameter]::new('Mode', [string], $attrs))

                        # Reassign $attrs for a second dynamic param; SetB must not inherit ByPath or ModeAlias.
                        $attrs = [System.Collections.ObjectModel.Collection[System.Attribute]]::new()
                        $pAttr2 = [System.Management.Automation.ParameterAttribute]::new()
                        $pAttr2.ParameterSetName = 'SetB'
                        $pAttr2.Mandatory = $true
                        $attrs.Add($pAttr2)
                        $dict.Add('Other', [System.Management.Automation.RuntimeDefinedParameter]::new('Other', [string], $attrs))

                        return $dict
                    }
                }
                """);

            var catalog = PsadtCommandCatalog.ForToolkit(dir);
            Assert.True(catalog.IsFromToolkit);

            // Case-insensitive parameter set matching (DefaultParameterSetName='ByPath' vs ParameterSetName='bypath').
            Assert.True(catalog.Check("Invoke-ADTTestDynamic", ["LiteralPath", "Mode"]).IsValid);
            Assert.True(catalog.Check("Invoke-ADTTestDynamic", ["LiteralPath", "ModeAlias"]).IsValid);
            Assert.True(catalog.Check("Invoke-ADTTestDynamic", ["Other"]).IsValid);

            // Reused $attrs variable did not leak ByPath/SetB across parameters.
            Assert.False(catalog.Check("Invoke-ADTTestDynamic", ["LiteralPath", "Other"]).IsValid);

            // Duplicate canonical parameter via alias is rejected.
            var dup = catalog.Check("Invoke-ADTTestDynamic", ["LiteralPath", "Key"]);
            Assert.False(dup.IsValid);
            Assert.Contains("same parameter", dup.Message, StringComparison.OrdinalIgnoreCase);

            // ArrayExpressionAst (@(...)) aliases and ValidateSet values were extracted.
            var modeParam = catalog.Get("Invoke-ADTTestDynamic")!.Find("Mode")!;
            Assert.Contains("ModeAlias", modeParam.Aliases);
            Assert.Contains("LegacyMode", modeParam.Aliases);
            Assert.Equal(["Fast", "Slow"], modeParam.ValidValues);
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    // ================================================================== Import

    [Fact]
    public void ImportingV42RestartPromptPreservesTimeSpanCountdownsAndFallsBackWhenUnparseable()
    {
        const string validScript = """
            $adtSession = @{ AppVendor = 'Contoso'; AppName = 'Tool'; AppVersion = '1.0' }
            function Install-ADTDeployment {
                $adtSession.InstallPhase = "Post-$($adtSession.DeploymentType)"
                Show-ADTInstallationRestartPrompt -InteractiveCountdown ([System.TimeSpan]::FromSeconds(600)) -InteractiveCountdownNoHide (New-TimeSpan -Minutes 2) -AllowSilentRestart -SilentCountdown '00:05:00'
            }
            function Uninstall-ADTDeployment { }
            """;

        var imported = ScriptImporter.ImportText(validScript);
        var restart = imported.Project.Experience.RestartPrompt;
        Assert.True(restart.Enabled);
        Assert.Equal(600, restart.CountdownSeconds);
        Assert.Equal(120, restart.CountdownNoHideSeconds);
        Assert.True(restart.SilentRestart);
        Assert.Equal(300, restart.SilentCountdownSeconds);
        Assert.Empty(imported.Project.Install.Post);

        // An unparseable dynamic countdown must stay as custom code instead of silently becoming 60s.
        const string dynamicCountdownScript = """
            $adtSession = @{ AppVendor = 'Contoso'; AppName = 'Tool'; AppVersion = '1.0' }
            function Install-ADTDeployment {
                $adtSession.InstallPhase = "Post-$($adtSession.DeploymentType)"
                Show-ADTInstallationRestartPrompt -InteractiveCountdown $customCountdown
            }
            function Uninstall-ADTDeployment { }
            """;

        var fallback = ScriptImporter.ImportText(dynamicCountdownScript);
        Assert.False(fallback.Project.Experience.RestartPrompt.Enabled);
        var customStep = Assert.Single(fallback.Project.Install.Post);
        Assert.Equal("custom", customStep.Type);
        Assert.Contains("$customCountdown", customStep.Get("Script"), StringComparison.Ordinal);
    }

    [Fact]
    public void ImportingPromptResultAssignmentKeepsStandardPromptsAsCustomSteps()
    {
        const string script = """
            $adtSession = @{ AppVendor = 'Contoso'; AppName = 'Tool'; AppVersion = '1.0' }
            function Install-ADTDeployment {
                $adtSession.InstallPhase = $adtSession.DeploymentType
                ## Inline standard prompt whose answer is captured
                $promptResult = Show-ADTInstallationPrompt -Message 'Continue?' -ButtonRightText 'Yes' -ButtonLeftText 'No'
                ## Log separator
                Write-ADTLogEntry -Message 'Separator'
                ## Splatted standard prompt whose answer is captured
                $p = @{
                    Message = 'Proceed with upgrade?'
                    ButtonRightText = 'Yes'
                    ButtonLeftText = 'No'
                }
                $promptResult = Show-ADTInstallationPrompt @p
                ## Input prompt still becomes prompt-input
                $promptResult = Show-ADTInstallationPrompt -RequestInput -Message 'Enter server:' -ButtonRightText 'OK'
            }
            function Uninstall-ADTDeployment { }
            """;

        var result = ScriptImporter.ImportText(script);
        var main = result.Project.Install.Main;
        Assert.Equal(["custom", "log", "custom", "prompt-input"], main.Select(s => s.Type));
        Assert.Contains("$promptResult = Show-ADTInstallationPrompt", main[0].Get("Script"), StringComparison.Ordinal);
        Assert.Contains("$promptResult = Show-ADTInstallationPrompt @p", main[2].Get("Script"), StringComparison.Ordinal);
        Assert.Equal("Enter server:", main[3].Get("Message"));
    }

    [Fact]
    public void ImportingResolvesV42AliasesAllUsersRegistryTerminalServerModeAndWildcardConditions()
    {
        var dir = CreateTempDir("imp42");
        try
        {
            _ = CreateCatalog42(dir);
            const string script = """
                [CmdletBinding()]
                param(
                    [switch]$TerminalServerMode = $true
                )
                $adtSession = @{
                    AppVendor = 'Contoso'
                    AppName = 'Tool'
                    AppVersion = '1.0'
                    TerminalServerMode = $TerminalServerMode
                }
                function Install-ADTDeployment {
                    $adtSession.InstallPhase = $adtSession.DeploymentType
                    Show-ADTInstallationRestartPrompt -InteractiveCountdown ([TimeSpan]::FromSeconds(300))
                    Invoke-ADTAllUsersRegistryAction {
                        Set-ADTRegistryKey -Key 'HKCU\Software\Contoso' -Name 'Enabled' -Value 1 -Type 'DWord' -SID $_.SID
                    }
                    Invoke-ADTAllUsersRegistryAction -ScriptBlock {
                        Remove-ADTRegistryKey -Path 'HKCU\Software\Contoso\Old' -SID $_.SID
                    }
                    if (Test-Path -Path 'C:\Apps\*.exe' -PathType 'Leaf') {
                        Write-ADTLogEntry -Message 'Wildcard matched'
                    }
                    Remove-ADTFileFromUserProfiles -Path 'AppData\Roaming\Contoso' -IncludeSystemProfiles -IncludeServiceProfiles
                }
                function Uninstall-ADTDeployment { }
                """;

            var result = ScriptImporter.ImportText(script, dir);
            Assert.True(result.Project.Toolkit.TerminalServerMode);

            var main = result.Project.Install.Main;
            Assert.Equal(["restart-prompt", "set-reg-allusers", "remove-reg-allusers", "log", "remove-from-profiles"], main.Select(s => s.Type));
            Assert.Equal("300", main[0].Get("CountdownSeconds"));
            Assert.Equal(@"HKCU\Software\Contoso", main[1].Get("LiteralPath"));
            Assert.Equal("1", main[1].Get("Value"));
            Assert.Equal(@"HKCU\Software\Contoso\Old", main[2].Get("LiteralPath"));
            Assert.Equal(ConditionKind.Expression, main[3].Condition.Kind);
            Assert.Contains("-Path 'C:\\Apps\\*.exe'", main[3].Condition.Value, StringComparison.Ordinal);
            Assert.True(main[4].GetBool("IncludeSystemProfiles"));
            Assert.True(main[4].GetBool("IncludeServiceProfiles"));
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public void V3ImportAndCustomRewritingHandleRunLevelWaitExactWildCardAndProfileSwitches()
    {
        const string script = """
            Try {
                [String]$appVendor = 'Contoso'
                [String]$appName = 'Legacy'
                [String]$appVersion = '1.0'
                If ($deploymentType -ine 'Uninstall' -and $deploymentType -ine 'Repair') {
                    [String]$installPhase = 'Installation'
                    Execute-ProcessAsUser -Path 'C:\Tools\cfg.exe' -RunLevel 'HighestAvailable' -Wait
                    Remove-FileFromUserProfiles -Path 'AppData\Local\Contoso' -ExcludeSystemProfiles $false -ExcludeServiceProfiles $false
                    ## Custom v3 block that falls back to RewriteV3
                    $flag = $true
                    if ($flag) {
                        Execute-ProcessAsUser -Path "$dirFiles\helper.exe" -RunLevel 'HighestAvailable'
                        Execute-ProcessAsUser -Path "$dirFiles\sync.exe" -Wait
                        Remove-MSIApplications -Name 'Old Contoso' -Exact
                        Remove-MSIApplications -Name 'Old*' -WildCard
                    }
                }
                ElseIf ($deploymentType -ieq 'Uninstall') {
                    [String]$installPhase = 'Uninstallation'
                }
            }
            Catch { }
            """;

        var result = ScriptImporter.ImportText(script);
        var main = result.Project.Install.Main;
        Assert.Equal(["exe-user", "remove-from-profiles", "custom"], main.Select(s => s.Type));
        Assert.True(main[0].GetBool("UseHighestAvailableToken"));
        Assert.False(main[0].GetBool("NoWait"));
        Assert.True(main[1].GetBool("IncludeSystemProfiles"));
        Assert.True(main[1].GetBool("IncludeServiceProfiles"));

        var rewritten = main[2].Get("Script");
        Assert.Contains("Start-ADTProcessAsUser -FilePath \"$($adtSession.DirFiles)\\helper.exe\" -UseHighestAvailableToken -NoWait", rewritten, StringComparison.Ordinal);
        Assert.Contains("Start-ADTProcessAsUser -FilePath \"$($adtSession.DirFiles)\\sync.exe\"", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("-RunLevel", rewritten, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" -Wait", rewritten, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Uninstall-ADTApplication -Name 'Old Contoso' -NameMatch 'Exact'", rewritten, StringComparison.Ordinal);
        Assert.Contains("Uninstall-ADTApplication -Name 'Old*' -NameMatch 'Wildcard'", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("-Exact", rewritten, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-WildCard", rewritten, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(rewritten));
    }

    [Fact]
    public void CuratedStepsAndRetryWrappersRoundTripThroughScriptImporter()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Install.Pre.Add(StepCatalog.Create("new-mst", new Dictionary<string, string>
        {
            ["MsiPath"] = "ContosoAgent-2.4.1-x64.msi",
            ["NewTransformPath"] = @"$($adtSession.DirFiles)\custom.mst",
            ["TransformProperties"] = "ALLUSERS=1\nREBOOT=ReallySuppress",
        }));
        project.Install.Post.Add(StepCatalog.Create("ini-set-section", new Dictionary<string, string>
        {
            ["FilePath"] = @"$envProgramData\Contoso\settings.ini",
            ["Section"] = "Server",
            ["Content"] = "Host=app.contoso.com\nPort=443",
            ["Force"] = "true",
        }));
        project.Install.Post.Add(StepCatalog.Create("zip-files", new Dictionary<string, string>
        {
            ["Path"] = @"$envProgramData\Contoso\Logs",
            ["DestinationPath"] = @"$envProgramData\Contoso\backup.zip",
            ["Force"] = "true",
        }));
        project.Install.Post.Add(StepCatalog.Create("prompt-input", new Dictionary<string, string>
        {
            ["Message"] = "Enter licence key:",
            ["DefaultValue"] = "XXXX-YYYY",
            ["ButtonRightText"] = "OK",
            ["ButtonLeftText"] = "Cancel",
        }));
        project.Install.Post.Add(StepCatalog.Create("prompt-list", new Dictionary<string, string>
        {
            ["Message"] = "Choose profile:",
            ["ListItems"] = "Standard\nDeveloper",
            ["ButtonRightText"] = "OK",
        }));
        project.Install.Post.Add(StepCatalog.Create("show-notify-icon", new Dictionary<string, string>
        {
            ["ToolTipText"] = "Installing Contoso...",
        }));

        var retried = StepCatalog.Create("exe", new Dictionary<string, string>
        {
            ["FilePath"] = "helper.exe",
            ["ArgumentList"] = "/S",
        });
        retried.RetryCount = 3;
        retried.RetryDelaySeconds = 10;
        retried.ContinueOnError = true;
        retried.Condition.Kind = ConditionKind.FileExists;
        retried.Condition.Value = @"$envProgramFiles\Contoso\helper.exe";
        project.Install.Post.Add(retried);

        var script = ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = "4.2.0" });
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        var imported = ScriptImporter.ImportText(script);
        Assert.Equal(["new-mst"], imported.Project.Install.Pre.Select(s => s.Type));
        Assert.Equal(["ini-set-section", "zip-files", "prompt-input", "prompt-list", "show-notify-icon", "exe"],
            imported.Project.Install.Post.Select(s => s.Type));

        var importedRetried = imported.Project.Install.Post[^1];
        Assert.Equal("helper.exe", importedRetried.Get("FilePath"));
        Assert.Equal("/S", importedRetried.Get("ArgumentList"));
        Assert.Equal(3, importedRetried.RetryCount);
        Assert.Equal(10, importedRetried.RetryDelaySeconds);
        Assert.True(importedRetried.ContinueOnError);
        Assert.Equal(ConditionKind.FileExists, importedRetried.Condition.Kind);
        Assert.Equal(@"C:\Program Files\Contoso\helper.exe".Replace(@"C:\Program Files", "$envProgramFiles"), importedRetried.Condition.Value);
    }

    [Fact]
    public void ImportingFolderDetectsCustomDefaultExtensionsWithOneFunctionOrPs1Files()
    {
        var stockFolder = TestPaths.CreateToolkit();
        var oneFnFolder = TestPaths.CreateToolkit();
        var ps1Folder = TestPaths.CreateToolkit();
        try
        {
            // Stock PSAppDeployToolkit.Extensions with comments only is skipped.
            var stockExt = Directory.CreateDirectory(Path.Combine(stockFolder, "PSAppDeployToolkit.Extensions")).FullName;
            File.WriteAllText(Path.Combine(stockExt, "PSAppDeployToolkit.Extensions.psd1"), "@{ ModuleVersion = '4.1.8'; RootModule = 'PSAppDeployToolkit.Extensions.psm1'; FunctionsToExport = @() }");
            File.WriteAllText(Path.Combine(stockExt, "PSAppDeployToolkit.Extensions.psm1"), "# function Invoke-Example { }\nExport-ModuleMember");
            var stockImported = ScriptImporter.ImportFolder(stockFolder);
            Assert.Empty(stockImported.Project.Toolkit.Extensions);

            // Adding a single indented function in .psm1 is detected and imported.
            var oneFnExt = Directory.CreateDirectory(Path.Combine(oneFnFolder, "PSAppDeployToolkit.Extensions")).FullName;
            File.WriteAllText(Path.Combine(oneFnExt, "PSAppDeployToolkit.Extensions.psd1"), "@{ ModuleVersion = '4.1.8'; RootModule = 'PSAppDeployToolkit.Extensions.psm1'; FunctionsToExport = @() }");
            File.WriteAllText(Path.Combine(oneFnExt, "PSAppDeployToolkit.Extensions.psm1"), "if ($true) {\n    function Invoke-CompanyHelper { param($x) $x }\n}");
            var oneFnImported = ScriptImporter.ImportFolder(oneFnFolder);
            Assert.Single(oneFnImported.Project.Toolkit.Extensions, oneFnExt);

            // Placing custom functions under Public\*.ps1 is also detected and imported.
            var ps1Ext = Directory.CreateDirectory(Path.Combine(ps1Folder, "PSAppDeployToolkit.Extensions")).FullName;
            File.WriteAllText(Path.Combine(ps1Ext, "PSAppDeployToolkit.Extensions.psd1"), "@{ ModuleVersion = '4.1.8'; RootModule = 'PSAppDeployToolkit.Extensions.psm1'; FunctionsToExport = @() }");
            File.WriteAllText(Path.Combine(ps1Ext, "PSAppDeployToolkit.Extensions.psm1"), "# loader");
            var pub = Directory.CreateDirectory(Path.Combine(ps1Ext, "Public")).FullName;
            File.WriteAllText(Path.Combine(pub, "Invoke-CompanySetup.ps1"), "function Invoke-CompanySetup { }");
            var ps1Imported = ScriptImporter.ImportFolder(ps1Folder);
            Assert.Single(ps1Imported.Project.Toolkit.Extensions, ps1Ext);
        }
        finally
        {
            SafeDeleteDir(stockFolder);
            SafeDeleteDir(oneFnFolder);
            SafeDeleteDir(ps1Folder);
        }
    }

    // ================================================================== Analysis

    [Fact]
    public void MsiStringTablePreservesSequentialIdsAfterStringsOverSixtyFourKilobytes()
    {
        var enc = Encoding.GetEncoding(1252);
        var s1 = enc.GetBytes("First");
        var big = new byte[70_000];
        Array.Fill(big, (byte)'X');
        var s3 = enc.GetBytes("ProductName");
        var s4 = enc.GetBytes("Contoso App");

        using var poolMs = new MemoryStream();
        using var pw = new BinaryWriter(poolMs);
        // Header: codepage=1252, flags=0
        pw.Write((ushort)1252);
        pw.Write((ushort)0);
        // ID 1: "First"
        pw.Write((ushort)s1.Length);
        pw.Write((ushort)1);
        // ID 2: >64KB string occupies two 4-byte _StringPool records (len=0, refs=1; then 32-bit length low, high), ID advances by 1
        pw.Write((ushort)0);
        pw.Write((ushort)1);
        pw.Write((ushort)(big.Length & 0xFFFF));
        pw.Write((ushort)(big.Length >> 16));
        // ID 3: "ProductName"
        pw.Write((ushort)s3.Length);
        pw.Write((ushort)1);
        // ID 4: "Contoso App"
        pw.Write((ushort)s4.Length);
        pw.Write((ushort)1);

        var data = s1.Concat(big).Concat(s3).Concat(s4).ToArray();
        var (strings, _, _) = MsiReader.LoadStringTable(poolMs.ToArray(), data);

        Assert.Equal("First", strings[1]);
        Assert.Equal(70_000, strings[2]!.Length);
        Assert.Equal("ProductName", strings[3]);
        Assert.Equal("Contoso App", strings[4]);
    }

    [Fact]
    public void DetectionSuggestionsHandle32BitMsiPerUserPathsSandboxVersionAndScriptNormalization()
    {
        // 32-bit MSI uses WOW6432Node in Registry detection rule.
        var msiProject = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        msiProject.Files[0].Analysis!.Architecture = "x86";
        var regRule = DetectionSuggestions.Create(msiProject, DetectionKind.Registry).Rule;
        Assert.Contains(@"\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", regRule.Path, StringComparison.OrdinalIgnoreCase);

        // Per-user Sandbox paths name the signed-in user, never WDAGUtilityAccount or the System account's %LocalAppData%, and leave Public intact.
        var exeProject = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        exeProject.App.Version = "5.2.0.100";
        exeProject.Intune.InstallExperience = "user";
        var installedApp = new InstalledAppRecord
        {
            DisplayName = "Fabrikam Notes 5.2",
            DisplayVersion = "5.2",
            Publisher = "Fabrikam, Inc.",
            InstallLocation = @"C:\Users\WDAGUtilityAccount\AppData\Local\Programs\FabrikamNotes",
        };
        exeProject.Files[0].Analysis!.InstalledApp = installedApp;

        var fileRule = DetectionSuggestions.Create(exeProject, DetectionKind.File).Rule;
        Assert.Equal(@"C:\Users\%username%\AppData\Local\Programs", fileRule.Path);
        Assert.Equal("FabrikamNotes", fileRule.Item);

        installedApp.InstallLocation = @"C:\Users\WDAGUtilityAccount\AppData\Roaming\Fabrikam\Notes";
        var roamingRule = DetectionSuggestions.Create(exeProject, DetectionKind.File).Rule;
        Assert.Equal(@"C:\Users\%username%\AppData\Roaming\Fabrikam", roamingRule.Path);

        installedApp.InstallLocation = @"C:\Users\Public\Fabrikam\Notes";
        var publicRule = DetectionSuggestions.Create(exeProject, DetectionKind.File).Rule;
        Assert.Equal(@"C:\Users\Public\Fabrikam", publicRule.Path);

        // UninstallEntry prefers Sandbox InstalledApp.DisplayVersion over installer BestVersion.
        var entryRule = DetectionSuggestions.Create(exeProject, DetectionKind.UninstallEntry).Rule;
        Assert.Equal("5.2", entryRule.MinimumVersion);
        Assert.Equal("Fabrikam, Inc.", entryRule.PublisherFilter);

        // ScriptRule includes HKCU for user-context installs, PublisherFilter, and 4-part version normalization.
        installedApp.DisplayVersion = "2.4.1.0";
        var scriptRule = DetectionSuggestions.Create(exeProject, DetectionKind.Script).Rule;
        Assert.Contains("HKCU:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*", scriptRule.Script, StringComparison.Ordinal);
        Assert.Contains("$publisher = 'Fabrikam, Inc.'", scriptRule.Script, StringComparison.Ordinal);
        Assert.Contains("ConvertTo-DetectionVersion", scriptRule.Script, StringComparison.Ordinal);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(scriptRule.Script));
    }

    [Fact]
    public void InstallerOptionsRespectQuotesTrailingBackslashesEqualsHelpArgsAndMixedBooleans()
    {
        var userFlag = new InstallerOption { Name = "User", Prefix = "/", Kind = OptionKind.Flag };
        var userVal = new InstallerOption { Name = "User", Prefix = "/", Kind = OptionKind.Value };
        const string quotedArgs = @"/silent /DIR=""C:\Program Files\My App\User Guide""";

        // Quoted path containing "User" must not match or be corrupted by Apply.
        Assert.Null(InstallerOptions.CurrentValue(quotedArgs, userFlag));
        Assert.Null(InstallerOptions.CurrentValue(quotedArgs, userVal));
        Assert.Equal(quotedArgs, InstallerOptions.Apply(quotedArgs, userFlag, null));
        Assert.Equal(quotedArgs, InstallerOptions.Apply(quotedArgs, userVal, null));

        // Bare unprefixed word does not match prefixed flag or value option.
        Assert.Null(InstallerOptions.CurrentValue("/silent User", userFlag));
        Assert.Null(InstallerOptions.CurrentValue("/silent User", userVal));

        // Trailing backslash before closing quote is trimmed so CommandLineToArgvW won't escape the quote.
        var dirOption = new InstallerOption { Name = "INSTALLDIR", Prefix = string.Empty, Kind = OptionKind.Value };
        Assert.Equal(@"INSTALLDIR=""C:\Program Files\Contoso""", InstallerOptions.Token(dirOption, @"C:\Program Files\Contoso\"));

        // FromHelp keeps =<placeholder> value options while still skipping space-separated /extract <folder>.
        const string help = """
            Usage: setup.exe [options]
              /silent               Install silently
              /DIR=<path>           Choose the installation folder
              /STORE0=<url>         Configure the store address
              /extract <folder>     Extract package contents
            """;
        var parsed = InstallerOptions.FromHelp(help, "help.txt");
        Assert.Contains(parsed, o => o.Name == "DIR" && o.Kind == OptionKind.Value);
        Assert.Contains(parsed, o => o.Name == "STORE0" && o.Kind == OptionKind.Value);
        Assert.DoesNotContain(parsed, o => o.Name.Equals("extract", StringComparison.OrdinalIgnoreCase));

        // Mixed boolean families in Finish produce a complete pair in the primary family instead of collapsing to 1 choice.
        const string mixedHelp = """
            Usage: setup.exe [options]
              /silent               Install silently
              /noreboot             Do not reboot
              /EnableFeature        Toggle feature
            Example: setup.exe EnableFeature=Yes EnableFeature=0
            """;
        var mixedParsed = InstallerOptions.FromHelp(mixedHelp, "help.txt");
        var finished = Assert.Single(mixedParsed, o => o.Name == "EnableFeature");
        Assert.Equal(["Yes", "No"], finished.Choices.Select(c => c.Value));
    }

    private sealed class MockWingetRepo : IWingetRepository
    {
        public Dictionary<string, string[]> Folders { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Folders.TryGetValue(path, out var f) ? f : []);

        public Task<string?> ReadAsync(string path, CancellationToken ct) =>
            Task.FromResult(Files.GetValueOrDefault(path));

        public string UrlOf(string path) => "https://example.test/" + path;
    }

    [Fact]
    public async Task WingetCatalogHandlesLocalizedSearchNumericFoldersEncodedUrlsAndKnownIdFallback()
    {
        // Localized German and Japanese winget search outputs parse cleanly.
        const string german = """
            Name                   ID                      Version       Quelle
            -----------------------------------------------------------------------
            Citrix Workspace       Citrix.Workspace        26.10.0.31    winget
            """;
        Assert.Equal(["Citrix.Workspace"], WingetCatalog.ParseSearchOutput(german));

        const string japanese = """
            名前                   ID                      バージョン    ソース
            -----------------------------------------------------------------------
            Notepad++              Notepad++.Notepad++     8.7.0         winget
            """;
        Assert.Equal(["Notepad++.Notepad++"], WingetCatalog.ParseSearchOutput(japanese));

        // Multi-level numeric folder (Python.Python.3.12) resolves when BestVersion is "3.12.0" (TrimVersion -> "3.12").
        var pyRepo = new MockWingetRepo();
        pyRepo.Folders["manifests/p"] = ["Python"];
        pyRepo.Folders["manifests/p/Python"] = ["Python"];
        pyRepo.Folders["manifests/p/Python/Python"] = ["3"];
        pyRepo.Folders["manifests/p/Python/Python/3"] = ["11", "12"];
        pyRepo.Folders["manifests/p/Python/Python/3/12"] = ["3.12.7"];
        pyRepo.Files["manifests/p/Python/Python/3/12/3.12.7/Python.Python.3.12.installer.yaml"] = """
            PackageIdentifier: Python.Python.3.12
            PackageVersion: 3.12.7
            InstallerType: exe
            Installers:
            - Architecture: x64
              InstallerUrl: https://example.test/Other%20Installer.exe
              InstallerSwitches:
                Silent: /other
            - Architecture: x64
              InstallerUrl: https://example.test/Python%203.12%20Setup.exe
              InstallerSwitches:
                Silent: /quiet InstallAllUsers=1
            """;

        var pyAnalysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe,
            FileName = "Python 3.12 Setup.exe",
            ProductName = "Python",
            CompanyName = "Python Software Foundation",
            Manufacturer = "Python Software Foundation",
            ProductVersion = "3.12.0",
            Architecture = "x64",
        };

        // Unknown knownId falls back to SearchAsync, resolves 3/12, and matches percent-encoded filename.
        var finding = await WingetCatalog.FindAsync(pyAnalysis, null, pyRepo, ["NonExistent.Package"]);
        Assert.True(finding.Found, finding.Problem);
        Assert.Equal("Python.Python.3.12", finding.Id);
        Assert.Equal("3.12.7", finding.Version);
        Assert.Equal("/quiet InstallAllUsers=1", finding.Silent);
    }

    [Fact]
    public void InstalledAppNamesPreserveTrailingVAndMatchVersionBoundaries()
    {
        Assert.Equal("OpenTV*", InstalledAppNames.DetectionName("OpenTV 2.4.1", "2.4.1"));
        Assert.Equal("Hyper-V*", InstalledAppNames.DetectionName("Hyper-V 10.0", "10.0"));
        Assert.Equal("Contoso App*", InstalledAppNames.DetectionName("Contoso App v2.4.1", "2.4.1"));
        Assert.Equal("Contoso App*", InstalledAppNames.DetectionName("Contoso App (v2.4.1)", "2.4.1"));
        Assert.Equal("App 10.1.0", InstalledAppNames.DetectionName("App 10.1.0", "1.0.2"));
    }

    [Fact]
    public void InstallerAnalyzerSupportsCaseInsensitiveMsixAndWixBurnAndSwitchTextSupportsUnattendedAndQn()
    {
        // Case-insensitive AppxManifest.xml inside MSIX.
        var dir = CreateTempDir("msix");
        try
        {
            var msixPath = Path.Combine(dir, "sample.msix");
            using (var zip = ZipFile.Open(msixPath, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("appxmanifest.xml");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("""
                    <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
                      <Identity Name="Contoso.Sample" Publisher="CN=Contoso" Version="1.2.3.0" ProcessorArchitecture="x64" />
                      <Properties>
                        <DisplayName>Contoso Sample</DisplayName>
                        <PublisherDisplayName>Contoso Ltd</PublisherDisplayName>
                      </Properties>
                    </Package>
                    """);
            }

            var analyzed = InstallerAnalyzer.Analyze(msixPath);
            Assert.Equal("Contoso.Sample", analyzed.PackageIdentityName);
            Assert.Equal("Contoso Sample", analyzed.ProductName);
            Assert.Equal("1.2.3.0", analyzed.ProductVersion);
        }
        finally
        {
            SafeDeleteDir(dir);
        }

        // Case-insensitive .WIXBURN PE section detection.
        var peBytes = File.ReadAllBytes(TestPaths.NsisExe);
        var textName = Encoding.ASCII.GetBytes(".text\0\0\0");
        var nameOffset = peBytes.AsSpan().IndexOf(textName);
        Assert.True(nameOffset > 0);
        Encoding.ASCII.GetBytes(".WIXBURN").CopyTo(peBytes, nameOffset);
        using var wixStream = new MemoryStream(peBytes);
        var wixPe = PeInfo.Read(wixStream);
        Assert.NotNull(wixPe);
        Assert.Contains(".WIXBURN", wixPe.SectionNames);
        var wixResult = new InstallerAnalysis { Kind = InstallerKind.Exe };
        InstallerAnalyzer.Detect(wixResult, wixPe, new InstallerAnalyzer.ScanResult(string.Empty, string.Empty, false, false));
        Assert.Equal(InstallerFramework.WixBurn, wixResult.Framework);

        var qnCandidate = SwitchText.Suggest(SwitchText.FromHelp("/qn  Quiet install with no UI"), SwitchSource.InstallerHelp, "help");
        Assert.NotNull(qnCandidate);
        Assert.Equal("/qn", qnCandidate.Install);
        Assert.Equal(Confidence.Medium, qnCandidate.Confidence);

        var unattended = SwitchText.Suggest(SwitchText.FromHelp("--unattended  Install without prompts"), SwitchSource.InstallerHelp, "help");
        Assert.NotNull(unattended);
        Assert.Equal("--unattended", unattended.Install);
        Assert.Equal(Confidence.Medium, unattended.Confidence);

        // KnownInstallers deduplicates reordered equivalent switches.
        var knownTest = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe,
            ProductName = "Notepad++",
            FileName = "npp.exe",
            SwitchCandidates =
            [
                new SwitchCandidate { Install = "/S", Uninstall = "/S /extra", Source = SwitchSource.Framework, Confidence = Confidence.High },
            ],
        };
        KnownInstallers.Apply(knownTest);
        Assert.Single(knownTest.SwitchCandidates, c => SwitchSuggestions.Same(c.Install, "/S"));
    }

    [Fact]
    public async Task InstallerHelpCapturesConsoleHelpCleanlyWithJobObject()
    {
        var whereExe = Path.Combine(Environment.SystemDirectory, "where.exe");
        var finding = await InstallerHelp.ReadAsync(whereExe, "/?");
        Assert.Contains("/R", finding.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/Q", finding.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CabinetDisposesStreamWhenCallbackThrowsAndBinaryStringsGuardsMalformedPe()
    {
        var cabBytes = CabWriter.Write([("sample.txt", Encoding.UTF8.GetBytes("hello"))], CabWriter.Method.None);
        using var cabStream = new MemoryStream(cabBytes);
        var cab = Cabinet.TryOpen(cabStream, 0)!;
        var disposed = false;
        Assert.Throws<InvalidOperationException>(() => cab.Extract(
            _ => true,
            _ => new TrackingMemoryStream(() => disposed = true),
            (_, _) => throw new InvalidOperationException("boom")));
        Assert.True(disposed);

        // InstallerContents handles invalid CAB entry filenames and short (<50 null bytes) BOM-less UTF-16LE help files.
        var dir = CreateTempDir("cab-contents");
        try
        {
            const string shortHelpText = "/q  Quiet\n/nr  No reboot\n/DIR=<p>  Dir\n";
            var shortUtf16Help = Encoding.Unicode.GetBytes(shortHelpText);
            Assert.True(shortUtf16Help.Length < 100);
            var msiBytes = File.ReadAllBytes(TestPaths.Msi);
            var payloadCab = CabWriter.Write(
                [
                    ("usage.txt", shortUtf16Help),
                    ("bad:name*.msi", msiBytes),
                ],
                CabWriter.Method.None);
            var exePath = Path.Combine(dir, "bundle.exe");
            File.WriteAllBytes(exePath, [.. new byte[64], .. payloadCab]);

            var finding = InstallerContents.FindOptions(exePath);
            Assert.Contains(finding.Options, o => o.Name == "DIR" && o.Kind == OptionKind.Value);
            Assert.Contains(finding.Msis, m => m.File == "bad:name*.msi" && !string.IsNullOrWhiteSpace(m.ProductCode));
        }
        finally
        {
            SafeDeleteDir(dir);
        }

        // Malformed PE with NumberOfRvaAndSizes = 0 must not throw or crash BinaryStrings.Read.
        var bogusPe = new byte[512];
        bogusPe[0] = (byte)'M';
        bogusPe[1] = (byte)'Z';
        BitConverter.TryWriteBytes(bogusPe.AsSpan(0x3C), 0x80);
        BitConverter.TryWriteBytes(bogusPe.AsSpan(0x80), 0x00004550u); // PE\0\0
        BitConverter.TryWriteBytes(bogusPe.AsSpan(0x80 + 20), (ushort)224); // optional header size
        BitConverter.TryWriteBytes(bogusPe.AsSpan(0x80 + 24), (ushort)0x10B); // PE32
        var strings = BinaryStrings.Read(bogusPe);
        Assert.False(strings.IsDotNet);
    }

    // ================================================================== Workflow

    [Fact]
    public void PackageWorkflowAttributesSwitchesToMatchingCandidateAndSummarizesAllDeferralKinds()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var installer = project.Files[0];
        var analysis = installer.Analysis!;
        analysis.SwitchCandidates.Clear();
        analysis.SwitchCandidates.Add(new SwitchCandidate { Install = "/S", Source = SwitchSource.Tested, Confidence = Confidence.High });
        analysis.SwitchCandidates.Add(new SwitchCandidate { Install = "/silent", Source = SwitchSource.Winget, Confidence = Confidence.High });

        // Custom edited switches must not be falsely attributed to Tested / Winget.
        InstallerSwitches.SetInstallArguments(project, installer, "/CUSTOM /NORESTART");
        var customState = PackageWorkflow.Evaluate(project, []);
        var customInstallerStep = customState.Steps.Single(s => s.Key == "installer");
        Assert.Contains("/CUSTOM /NORESTART", customInstallerStep.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("confirmed in Windows Sandbox", customInstallerStep.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("winget", customInstallerStep.Summary, StringComparison.OrdinalIgnoreCase);

        // Selecting candidate #2 attributes candidate #2's source (Winget), not candidate #1 (Tested).
        InstallerSwitches.SetInstallArguments(project, installer, "/silent");
        var wingetState = PackageWorkflow.Evaluate(project, []);
        var wingetInstallerStep = wingetState.Steps.Single(s => s.Key == "installer");
        Assert.Contains("from the winget catalogue", wingetInstallerStep.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("confirmed in Windows Sandbox", wingetInstallerStep.Summary, StringComparison.OrdinalIgnoreCase);

        // ExperienceSummary reflects DeferDays and DeferDeadline when DeferTimes is not set.
        project.Experience.InstallWelcome = new WelcomeOptions
        {
            Mode = WelcomeMode.Always,
            Silent = false,
            AllowDefer = true,
            DeferDays = 3,
        };
        var daysSummary = PackageWorkflow.Evaluate(project, []).Steps.Single(s => s.Key == "experience").Summary;
        Assert.Contains("3 days", daysSummary, StringComparison.Ordinal);

        project.Experience.InstallWelcome.DeferDays = null;
        project.Experience.InstallWelcome.DeferDeadline = new DateTime(2027, 6, 15);
        var deadlineSummary = PackageWorkflow.Evaluate(project, []).Steps.Single(s => s.Key == "experience").Summary;
        Assert.Contains("15 Jun 2027", deadlineSummary, StringComparison.Ordinal);
    }

    private sealed class TrackingMemoryStream(Action onDispose) : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                onDispose();
            }

            base.Dispose(disposing);
        }
    }
}
