using System.Management.Automation.Language;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public sealed class CoreGenerationBugFixTests
{
    [Fact]
    public void ConditionalRestartPromptInPostInstallDoesNotEnableUnconditionalRestart()
    {
        var script = """
            $adtSession = @{ AppName = 'Contoso' }
            function Install-ADTDeployment
            {
                $adtSession.InstallPhase = 'Post-Install'
                if ($needsReboot)
                {
                    Show-ADTInstallationRestartPrompt -CountdownSeconds 60
                }
            }
            """;

        var result = ScriptImporter.ImportText(script);

        Assert.False(result.Project.Experience.RestartPrompt.Enabled);
        var step = Assert.Single(result.Project.Install.Post);
        Assert.Equal("restart-prompt", step.Type);
        Assert.Equal(ConditionKind.Expression, step.Condition.Kind);
        Assert.Equal("$needsReboot", step.Condition.Value);

        var regenerated = ScriptGenerator.Generate(result.Project);
        Assert.Single(regenerated.Split("Show-ADTInstallationRestartPrompt").Skip(1));
    }

    [Fact]
    public void TryWrappedWelcomeDialogDoesNotDuplicateWelcomeOrProcessesToClose()
    {
        var script = """
            $adtSession = @{ AppName = 'Contoso' }
            function Install-ADTDeployment
            {
                $adtSession.InstallPhase = 'Pre-Install'
                try
                {
                    Show-ADTInstallationWelcome -CloseProcesses 'notepad' -AllowDefer -DeferTimes 3
                }
                catch
                {
                    Write-ADTLogEntry -Message "Ignored: $($_.Exception.Message)" -Severity 2
                }
            }
            """;

        var result = ScriptImporter.ImportText(script);

        Assert.Equal(WelcomeMode.Never, result.Project.Experience.InstallWelcome.Mode);
        Assert.Empty(result.Project.Experience.ProcessesToClose);
        var step = Assert.Single(result.Project.Install.Pre);
        Assert.Equal("custom", step.Type);

        var regenerated = ScriptGenerator.Generate(result.Project);
        Assert.Single(regenerated.Split("Show-ADTInstallationWelcome").Skip(1));
    }

    [Fact]
    public void RejectedConditionalProgressAndLiveWrapperDoNotMutateExperienceSettings()
    {
        var script = """
            $adtSession = @{ AppName = 'Contoso' }
            function Install-ADTDeployment
            {
                $adtSession.InstallPhase = 'Pre-Install'
                if ($Is64Bit)
                {
                    Show-ADTInstallationProgress -StatusMessage 'Working...'
                }

                $adtSession.InstallPhase = 'Install'
                if ($Is64Bit)
                {
                    Invoke-PackwrightMsi -Action 'Install' -FilePath 'app.msi' -ProgressStart 0 -ProgressEnd 100
                    Write-ADTLogEntry -Message 'After MSI'
                }
            }
            """;

        var result = ScriptImporter.ImportText(script);

        Assert.False(result.Project.Experience.InstallProgress.Enabled);
        Assert.False(result.Project.Experience.InstallProgress.LiveProgress);
        var progressStep = Assert.Single(result.Project.Install.Pre);
        Assert.Equal("progress", progressStep.Type);
        Assert.Equal(ConditionKind.OperatingSystem64Bit, progressStep.Condition.Kind);
    }

    [Fact]
    public void CompletionPromptWithDynamicOrVariableButtonTextIsNotCorruptedOnImport()
    {
        var variableScript = """
            $adtSession = @{ AppName = 'Contoso' }
            function Install-ADTDeployment
            {
                $adtSession.InstallPhase = 'Post-Install'
                Show-ADTInstallationPrompt -Message 'Done' -ButtonRightText "$btnLabel" -NoWait
            }
            """;

        var varResult = ScriptImporter.ImportText(variableScript);
        Assert.False(varResult.Project.Experience.CompletionPrompt.Enabled);
        var promptStep = Assert.Single(varResult.Project.Install.Post);
        Assert.Equal("prompt", promptStep.Type);
        Assert.Equal("$btnLabel", promptStep.Get("ButtonRightText"));
        Assert.Contains("-ButtonRightText \"$btnLabel\"", ScriptGenerator.Generate(varResult.Project));

        var exprScript = """
            $adtSession = @{ AppName = 'Contoso' }
            function Install-ADTDeployment
            {
                $adtSession.InstallPhase = 'Post-Install'
                Show-ADTInstallationPrompt -Message 'Done' -ButtonRightText (Get-Label) -NoWait
            }
            """;

        var exprResult = ScriptImporter.ImportText(exprScript);
        Assert.False(exprResult.Project.Experience.CompletionPrompt.Enabled);
        var customStep = Assert.Single(exprResult.Project.Install.Post);
        Assert.Equal("custom", customStep.Type);
        Assert.Contains("(Get-Label)", customStep.Get("Script"));
    }

    [Fact]
    public void CompletionPromptWithNonInformationIconDoesNotDropTheIcon()
    {
        var script = """
            $adtSession = @{ AppName = 'Contoso' }
            function Install-ADTDeployment
            {
                $adtSession.InstallPhase = 'Post-Install'
                Show-ADTInstallationPrompt -Message 'Check settings' -ButtonRightText 'OK' -Icon 'Exclamation' -NoWait
            }
            """;

        var result = ScriptImporter.ImportText(script);

        Assert.False(result.Project.Experience.CompletionPrompt.Enabled);
        var step = Assert.Single(result.Project.Install.Post);
        Assert.Equal("custom", step.Type);
        Assert.Contains("-Icon 'Exclamation'", step.Get("Script"));
    }

    [Fact]
    public void RestartPromptWithSilentRestartOnlyRoundTripsWithoutInventedCountdowns()
    {
        var project = new PackageProject();
        project.App.Name = "Contoso Agent";
        project.Experience.RestartPrompt.Enabled = true;
        project.Experience.RestartPrompt.SilentRestart = true;
        project.Experience.RestartPrompt.CountdownSeconds = null;
        project.Experience.RestartPrompt.CountdownNoHideSeconds = null;

        var script = ScriptGenerator.Generate(project);
        Assert.Contains("Show-ADTInstallationRestartPrompt -SilentRestart", script);
        Assert.DoesNotContain("-CountdownSeconds", script);

        var imported = ScriptImporter.ImportText(script);

        Assert.True(imported.Project.Experience.RestartPrompt.Enabled);
        Assert.True(imported.Project.Experience.RestartPrompt.SilentRestart);
        Assert.Null(imported.Project.Experience.RestartPrompt.CountdownSeconds);
        Assert.Null(imported.Project.Experience.RestartPrompt.CountdownNoHideSeconds);

        var regenerated = ScriptGenerator.Generate(imported.Project);
        Assert.Contains("Show-ADTInstallationRestartPrompt -SilentRestart", regenerated);
        Assert.DoesNotContain("-CountdownSeconds", regenerated);
    }

    [Fact]
    public void DynamicSwitchOrExpressionOnExperienceDialogsStaysCustomPowerShell()
    {
        var script = """
            $adtSession = @{ AppName = 'Contoso' }
            function Install-ADTDeployment
            {
                $adtSession.InstallPhase = 'Pre-Install'
                Show-ADTInstallationProgress -StatusMessage 'Installing' -NotTopMost:$notTopMost

                $adtSession.InstallPhase = 'Post-Install'
                Show-ADTInstallationPrompt -Message 'Done' -NoWait:$noWait
                Show-ADTInstallationRestartPrompt -ShutdownReasonText (Get-Reason) -SilentRestart:$isSilent
            }
            """;

        var result = ScriptImporter.ImportText(script);

        Assert.False(result.Project.Experience.InstallProgress.Enabled);
        Assert.False(result.Project.Experience.CompletionPrompt.Enabled);
        Assert.False(result.Project.Experience.RestartPrompt.Enabled);
        Assert.Single(result.Project.Install.Pre, s => s.Type == "custom" && s.Get("Script").Contains("-NotTopMost:$notTopMost"));
        Assert.Contains(result.Project.Install.Post, s => s.Type == "custom" && s.Get("Script").Contains("-NoWait:$noWait"));
        Assert.Contains(result.Project.Install.Post, s => s.Type == "custom" && s.Get("Script").Contains("(Get-Reason)"));
    }

    [Fact]
    public void ScriptSyntaxParsesDotNetConfigurationTypesInClassesWithoutFalseTypeNotFound()
    {
        var parsed = ScriptSyntax.Parse("class MyHelper { [System.Configuration.Assemblies.AssemblyHashAlgorithm]$Alg }");

        Assert.Empty(parsed.Errors);
        Assert.Empty(parsed.Problems);
    }

    [Fact]
    public void ScriptSyntaxPreservesUsingScopeExpressionAstInScriptBlock()
    {
        var parsed = ScriptSyntax.Parse("Start-Job { Write-Output $using:myVar }");

        Assert.Empty(parsed.Errors);
        Assert.Empty(parsed.Problems);
        var usingExpr = Assert.IsType<UsingExpressionAst>(parsed.Tree.Find(a => a is UsingExpressionAst, searchNestedScriptBlocks: true));
        Assert.Equal("$using:myVar", usingExpr.Extent.Text);
    }

    [Fact]
    public void ScriptSyntaxPreservesFreezeProtectionForUsingAndConfigurationKeywords()
    {
        var subexprUsing = ScriptSyntax.Parse("""Write-Output "$(using module \\192.0.2.1\share\Unreachable.psd1)" """);
        Assert.NotEmpty(subexprUsing.Usings);

        var afterSemicolon = ScriptSyntax.Parse("1; configuration MyCfg { Node localhost { } }");
        Assert.Empty(afterSemicolon.Errors);

        var afterBrace = ScriptSyntax.Parse("if ($true){using module \\\\192.0.2.1\\share\\Unreachable.psd1}");
        Assert.NotEmpty(afterBrace.Usings);
    }

    [Fact]
    public void V3CommandsWithRuntimeBooleanVariablesStayCustomPowerShell()
    {
        var script = """
            Try {
                [String]$appName = 'Contoso'
                If ($deploymentType -ine 'Uninstall' -and $deploymentType -ine 'Repair') {
                    [String]$installPhase = 'Installation'
                    Execute-Process -Path 'setup.exe' -Parameters '/S' -ContinueOnError $allowFail
                    Copy-File -Path "$dirFiles\a.txt" -Destination 'C:\Temp' -UseRobocopy $useRobo
                    Show-InstallationPrompt -Message 'Done' -TopMost $keepOnTop
                }
                ElseIf ($deploymentType -ieq 'Uninstall') {
                }
            }
            Catch { }
            """;

        var result = ScriptImporter.ImportText(script);

        Assert.All(result.Project.Install.Main, step => Assert.Equal("custom", step.Type));
        var combined = string.Join('\n', result.Project.Install.Main.Select(s => s.Get("Script")));
        Assert.Contains("$allowFail", combined);
        Assert.Contains("$useRobo", combined);
        Assert.Contains("$keepOnTop", combined);
    }

    [Fact]
    public void ProjectSerializerHandlesExplicitNullPublishingCollectionsAndOptionLists()
    {
        var json = """
            {
              "schemaVersion": 1,
              "publishing": {
                "history": null,
                "remediations": null
              },
              "files": [
                {
                  "sourcePath": "setup.exe",
                  "analysis": {
                    "options": {
                      "options": null
                    }
                  }
                },
                {
                  "sourcePath": "other.exe",
                  "analysis": {
                    "options": {
                      "options": [null]
                    }
                  }
                }
              ]
            }
            """;

        var project = ProjectSerializer.Deserialize(json);

        Assert.NotNull(project.Publishing.History);
        Assert.NotNull(project.Publishing.Remediations);
        Assert.Empty(project.Publishing.History);
        Assert.Empty(project.Publishing.Remediations);
        Assert.Empty(project.Files[1].Analysis!.Options!.Options);
    }

    [Fact]
    public void LeftoverCleanupNormalizesTaskSlashesAndEscapesWildcards()
    {
        var step = StepCatalog.Create("remove-leftovers", new Dictionary<string, string>
        {
            ["Tasks"] = "Contoso/Updater\n\\Vendor\\Agent [x64] Task",
        });

        var script = string.Join('\n', StepEmitter.Emit(step));

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains("Get-ScheduledTask -TaskPath ([System.Management.Automation.WildcardPattern]::Escape('\\Contoso\\')) -TaskName ([System.Management.Automation.WildcardPattern]::Escape('Updater'))", script);
        Assert.Contains("Get-ScheduledTask -TaskPath ([System.Management.Automation.WildcardPattern]::Escape('\\Vendor\\')) -TaskName ([System.Management.Automation.WildcardPattern]::Escape('Agent [x64] Task'))", script);
    }

    [Fact]
    public void GeneratedScriptsContainNoBareCarriageReturnsFromDescriptionNotesOrConditions()
    {
        var project = new PackageProject();
        project.App.Vendor = "Contoso";
        project.App.Name = "Agent";
        project.App.Version = "1.0.0";
        project.App.Description = "Line one\rLine two";
        project.Intune.Notes = "Note one\rNote two";
        var step = StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "Hello" });
        step.Condition = new StepCondition { Kind = ConditionKind.Expression, Value = "$true -and\r$Is64Bit" };
        project.Install.Main.Add(step);

        var deployScript = ScriptGenerator.Generate(project);
        var publishScript = IntuneArtifacts.PublishScript(project, "Contoso.intunewin", null, null);

        Assert.DoesNotContain("\r", deployScript.Replace("\r\n", string.Empty, StringComparison.Ordinal));
        Assert.DoesNotContain("\r", publishScript.Replace("\r\n", string.Empty, StringComparison.Ordinal));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(deployScript));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(publishScript));
    }

    [Fact]
    public void ImporterKeepsFractionalAndOverflowingTimeSpansAsCustomPowerShell()
    {
        var script = """
            $adtSession = @{ AppName = 'Contoso' }
            function Install-ADTDeployment
            {
                $adtSession.InstallPhase = 'Install'
                Start-ADTProcess -FilePath 'a.exe' -Timeout ([TimeSpan]::FromMilliseconds(500))
                Start-ADTProcess -FilePath 'b.exe' -Timeout ([TimeSpan]::FromSeconds(1.5))
                Start-ADTProcess -FilePath 'c.exe' -Timeout ([TimeSpan]::FromDays(30000))
                Start-ADTProcess -FilePath 'd.exe' -Timeout (New-TimeSpan -Seconds 1.5)
                Start-ADTProcess -FilePath 'e.exe' -Timeout '00:00:00.500'
                # Valid whole-second timeout
                Start-ADTProcess -FilePath 'f.exe' -Timeout ([TimeSpan]::FromSeconds(30))
            }
            """;

        var result = ScriptImporter.ImportText(script);

        var exeSteps = result.Project.Install.Main.Where(s => s.Type == "exe").ToList();
        var onlyExe = Assert.Single(exeSteps);
        Assert.Equal("f.exe", onlyExe.Get("FilePath"));
        Assert.Equal("30", onlyExe.Get("Timeout"));

        var customText = string.Join('\n', result.Project.Install.Main.Where(s => s.Type == "custom").Select(s => s.Get("Script")));
        Assert.Contains("FromMilliseconds(500)", customText);
        Assert.Contains("FromSeconds(1.5)", customText);
        Assert.Contains("FromDays(30000)", customText);
        Assert.Contains("New-TimeSpan -Seconds 1.5", customText);
        Assert.Contains("00:00:00.500", customText);
    }
}
