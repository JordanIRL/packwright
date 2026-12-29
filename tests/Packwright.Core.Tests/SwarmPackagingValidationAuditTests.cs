using System.Diagnostics;
using System.Management.Automation.Language;
using System.Text;
using System.Text.Json.Nodes;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.Core.Tests;

public sealed class SwarmPackagingValidationAuditTests
{
    [Fact]
    public void ScriptSyntaxRestoresKeywordsAfterBacktickUnescapingAndHandlesCommentsBeforeConfigurationBraces()
    {
        var parsed = ScriptSyntax.Parse("""
            using namespace Configuration.Using.Models
            configuration EndpointBaseline # DSC baseline configuration
            {
            }
            $a = "using`s"
            $b = "item`configuration"
            $c = "configuration`s"
            """, remember: false);

        Assert.DoesNotContain(parsed.Problems, p => !p.IsWarning);

        var strings = parsed.Tree.FindAll(a => a is StringConstantExpressionAst, searchNestedScriptBlocks: true)
            .Cast<StringConstantExpressionAst>()
            .Select(s => ScriptSyntax.Restore(s.Value))
            .ToList();
        Assert.Contains("usings", strings);
        Assert.Contains("itemconfiguration", strings);
        Assert.Contains("configurations", strings);

        var badConfig = ScriptSyntax.Parse("configuration =\r\n{\r\n}", remember: false);
        Assert.Contains(badConfig.Problems, p => p.Message.Contains("A configuration needs a name"));

        // Trailing elements on 'using namespace' must stay swapped so the real parser never builds a ConfigurationDefinitionAst.
        var trailingConfig = ScriptSyntax.Parse("using namespace System.Text configuration Foo { }", remember: false);
        Assert.Empty(trailingConfig.Tree.FindAll(a => a is ConfigurationDefinitionAst, searchNestedScriptBlocks: true));
        Assert.NotEmpty(trailingConfig.Problems);
    }

    [Theory]
    [InlineData("[System.Array]::Empty[string]()")]
    [InlineData("$items = @('a'); $items.Where[string]({ $_ })")]
    public void GenericMethodTypeArgumentsFromNewerPowerShellAreFlaggedAndRejectedByWindowsPowerShell(string script)
    {
        var errors = ScriptAnalyzer.SyntaxErrors(script);
        var problem = Assert.Single(errors);
        Assert.Contains("Windows PowerShell 5.1", problem.Message);
        Assert.Contains("type arguments on a method call", problem.Message);

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.Script, Script = script });
        Assert.Contains(ProjectValidator.Validate(project, checkFilesOnDisk: false),
            i => i.Area == IssueArea.Detection && i.Severity == IssueSeverity.Error && i.Message.Contains("type arguments on a method call"));

        // Confirm real Windows PowerShell 5.1 also fails to parse the script.
        using var temp = TestPaths.Temp();
        var file = Path.Combine(temp, "generic.ps1");
        File.WriteAllText(file, script, new UTF8Encoding(true));
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", $"$t = $null; $e = $null; $null = [System.Management.Automation.Language.Parser]::ParseFile('{file}', [ref]$t, [ref]$e); $e.Count" })
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)!;
        var countText = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.True(int.Parse(countText) > 0);
    }

    [Fact]
    public void BracedKeywordVariablesAndScopedSetVariableCallsMatchAcrossStepsAndStaticSplats()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Install.Pre.Add(new Step("custom", new Dictionary<string, string>
        {
            ["Script"] = """
                $configuration = 'Release'
                $using = 'x64'
                Set-Variable -Name 'script:dropFolder' -Value 'Drop'
                Get-Item -LiteralPath $envWinDir -OutVariable 'global:winFolder' | Out-Null
                """,
        }));
        var copy = StepCatalog.Create("copy-file", new Dictionary<string, string>
        {
            ["Path"] = @"$($adtSession.DirSupportFiles)\${configuration}_${using}\app.dat",
            ["Destination"] = @"C:\${dropFolder}\${winFolder}",
        });
        project.Install.Post.Add(copy);

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);
        Assert.DoesNotContain(issues, i => ReferenceEquals(i.Step, copy) && i.Message.Contains("nothing sets $"));

        var splatProblems = ScriptAnalyzer.Analyze("""
            ${configuration} = @{ NotARealParameter = 'yes' }
            Show-ADTInstallationPrompt @configuration
            """);
        Assert.Contains(splatProblems, p => p.Message.Contains("NotARealParameter"));
    }

    [Theory]
    [InlineData("#Requires -RunAsAdministrator", "#Requires -Version 7.0")]
    [InlineData("#Requires -Version 5.1", "#Requires -PSEdition Core")]
    public void MultipleRequiresCommentsReportTheLineAskingForNewerPowerShell(string validFirst, string newerThird)
    {
        var script = $"{validFirst}\n$x = 1\n{newerThird}\nWrite-Output $x";

        var stepProblem = Assert.Single(ScriptAnalyzer.AnalyzeStep(script));
        Assert.Equal(3, stepProblem.Line);
        Assert.Contains("newer PowerShell", stepProblem.Message);

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.Script, Script = script });

        var detIssues = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false)
            .Where(i => i.Area == IssueArea.Detection)
            .ToList();
        Assert.Contains(detIssues, i => i.Message.Contains("line 3:") && i.Message.Contains("#Requires"));
    }

    [Fact]
    public void ExtensionLibraryRecognisesScopedAndKeywordRestoredFunctionsInSteps()
    {
        using var work = TestPaths.Temp();
        var extDir = Directory.CreateDirectory(Path.Combine(work, "PSAppDeployToolkit.ContosoExt")).FullName;
        File.WriteAllText(Path.Combine(extDir, "PSAppDeployToolkit.ContosoExt.psd1"), """
            @{
                RootModule = 'PSAppDeployToolkit.ContosoExt.psm1'
                ModuleVersion = '1.0.0'
                FunctionsToExport = '*'
            }
            """);
        File.WriteAllText(Path.Combine(extDir, "PSAppDeployToolkit.ContosoExt.psm1"), """
            function global:Invoke-ADTContosoTask { param([string]$Name) }
            function script:Set-ADTContosoState { }
            """);

        var exported = ExtensionLibrary.GetExportedFunctions(extDir);
        Assert.Contains("Invoke-ADTContosoTask", exported);
        Assert.Contains("Set-ADTContosoState", exported);

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Toolkit.Extensions.Add(extDir);
        project.Install.Post.Add(new Step("custom", new Dictionary<string, string>
        {
            ["Script"] = "Invoke-ADTContosoTask -Name 'Agent'\nSet-ADTContosoState",
        }));

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: true);
        Assert.DoesNotContain(issues, i => i.IsInScript);
    }

    [Fact]
    public void PackageFileValidationRejectsParentDirectoryTraversalOutOfAnAddedDirectory()
    {
        using var work = TestPaths.Temp();
        var outsideExe = Path.Combine(work, "outside.exe");
        File.WriteAllText(outsideExe, "MZ");
        var driversDir = Directory.CreateDirectory(Path.Combine(work, "Drivers")).FullName;
        File.WriteAllText(Path.Combine(driversDir, "inside.exe"), "MZ");

        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Contoso Drivers";
        project.Files.Add(new PackageFile { SourcePath = driversDir, Folder = PackageFolder.Files, IsDirectory = true });

        var insideStep = StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = @"Drivers\inside.exe" });
        var traversalStep = StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = @"Drivers\..\outside.exe" });
        project.Install.Main.Add(insideStep);
        project.Install.Main.Add(traversalStep);

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: false);
        Assert.DoesNotContain(issues, i => ReferenceEquals(i.Step, insideStep) && i.Message.Contains("isn't in Package files"));
        Assert.Contains(issues, i => ReferenceEquals(i.Step, traversalStep) && i.Message.Contains("isn't in Package files"));
    }

    [Fact]
    public void DeserializingLegacy32BitFileDetectionRulesPreservesLiteralProgramFilesAndConvertsVariablesAndSystem32Items()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules =
        [
            new DetectionRule
            {
                Kind = DetectionKind.File,
                Path = @"C:\Program Files\Contoso\Agent",
                Item = "agent.exe",
                Check32BitOn64System = true,
            },
            new DetectionRule
            {
                Kind = DetectionKind.File,
                Path = @"C:\Program Files\Common Files\Contoso",
                Item = "shared.dll",
                Check32BitOn64System = true,
            },
            new DetectionRule
            {
                Kind = DetectionKind.File,
                Path = @"%ProgramFiles%\Contoso\Agent",
                Item = "agent.exe",
                Check32BitOn64System = true,
            },
            new DetectionRule
            {
                Kind = DetectionKind.File,
                Path = @"C:\Windows",
                Item = @"System32\contoso.dll",
                Check32BitOn64System = true,
            },
        ];

        var loaded = ProjectSerializer.Deserialize(ProjectSerializer.Serialize(project));

        // Literal C:\Program Files paths are not redirected by Intune's 32-bit flag or WOW64, so they must stay unchanged.
        Assert.Equal(@"C:\Program Files\Contoso\Agent", loaded.Detection.Rules[0].Path);
        Assert.False(loaded.Detection.Rules[0].Check32BitOn64System);

        Assert.Equal(@"C:\Program Files\Common Files\Contoso", loaded.Detection.Rules[1].Path);
        Assert.False(loaded.Detection.Rules[1].Check32BitOn64System);

        Assert.Equal(@"%ProgramFiles(x86)%\Contoso\Agent", loaded.Detection.Rules[2].Path);
        Assert.False(loaded.Detection.Rules[2].Check32BitOn64System);

        Assert.Equal(@"C:\Windows", loaded.Detection.Rules[3].Path);
        Assert.Equal(@"SysWOW64\contoso.dll", loaded.Detection.Rules[3].Item);
        Assert.False(loaded.Detection.Rules[3].Check32BitOn64System);
    }

    [Fact]
    public void SavingAProjectWithATrailingSlashOnAnExtensionPathPreservesItsBuildFingerprint()
    {
        using var work = TestPaths.Temp();
        var msi = Path.Combine(work, "ContosoAgent.msi");
        File.Copy(TestPaths.Msi, msi);
        var extDir = Directory.CreateDirectory(Path.Combine(work, "PSAppDeployToolkit.Contoso")).FullName;
        File.WriteAllText(Path.Combine(extDir, "PSAppDeployToolkit.Contoso.psm1"), "function Invoke-ADTContoso { }");

        var project = ProjectFactory.CreateFromInstaller(msi);
        project.Toolkit.Extensions.Add(extDir + Path.DirectorySeparatorChar);

        var fingerprintBeforeSave = ProjectFingerprint.Compute(project);
        project.Status.LastBuilt = DateTimeOffset.UtcNow;
        project.Status.LastBuildFingerprint = fingerprintBeforeSave;

        ProjectSerializer.Save(project, Path.Combine(work, "Contoso.pwproj"));

        Assert.True(ProjectFingerprint.Matches(project, fingerprintBeforeSave));
        var workflow = PackageWorkflow.Evaluate(project, []);
        Assert.Equal(WorkflowStage.Built, workflow.Stage);
        Assert.False(workflow.ChangedSinceBuild);
    }

    [Fact]
    public void AppInfoNotifiesIconComputedPropertiesAndStepValuesNeverReturnNull()
    {
        var app = new AppInfo();
        var changed = new List<string>();
        app.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                changed.Add(e.PropertyName);
            }
        };

        app.InstallerIcon = [0x89, 0x50, 0x4E, 0x47];
        Assert.Contains(nameof(AppInfo.HasIcon), changed);
        Assert.Contains(nameof(AppInfo.UsesInstallerIcon), changed);
        Assert.True(app.HasIcon);
        Assert.True(app.UsesInstallerIcon);

        changed.Clear();
        app.IconPath = "custom.png";
        Assert.Contains(nameof(AppInfo.HasIcon), changed);
        Assert.Contains(nameof(AppInfo.UsesInstallerIcon), changed);
        Assert.True(app.HasIcon);
        Assert.False(app.UsesInstallerIcon);

        var rawValues = new Dictionary<string, string> { ["FilePath"] = null! };
        var step = new Step("exe", rawValues);
        Assert.Equal(string.Empty, step.Get("FilePath"));
        step.Values = new Dictionary<string, string> { ["ArgumentList"] = null! };
        Assert.Equal(string.Empty, step.Get("ArgumentList"));
    }

    [Fact]
    public void TemplateLinesCompareCanonicalValuesAndFilteredCopiesDoNotAliasExtensionArrays()
    {
        var source = ProjectFactory.CreateEmpty();
        source.Toolkit.FluentAccentColor = "0xFF0078D4";
        source.Experience.InstallWelcome.WindowLocation = "TopCenter";
        source.Toolkit.LanguageOverride = "en";
        source.Experience.InstallWelcome.DeferTimes = null;
        source.Toolkit.Extensions.Add("PSAppDeployToolkit.Shared");

        var template = PackageTemplate.Capture(source);

        var start = ProjectFactory.CreateEmpty();
        start.Toolkit.FluentAccentColor = "#0078d4";
        start.Experience.InstallWelcome.WindowLocation = "Top";
        start.Toolkit.LanguageOverride = "EN";
        start.Experience.InstallWelcome.DeferTimes = 0;

        var brandingLines = template.Lines(TemplateSection.Branding, start, "4.2.0");
        Assert.False(Assert.Single(brandingLines, l => l.Setting.Key == "accentColour").Changes);

        var promptLines = template.Lines(TemplateSection.Prompts, start, "4.2.0");
        Assert.False(Assert.Single(promptLines, l => l.Setting.Key == "installPrompt.location").Changes);
        Assert.False(Assert.Single(promptLines, l => l.Setting.Key == "installPrompt.deferTimes").Changes);

        var languageLines = template.Lines(TemplateSection.Language, start, "4.2.0");
        Assert.False(Assert.Single(languageLines, l => l.Setting.Key == "dialogLanguage").Changes);

        var filtered = template.Only([TemplateSection.Extensions]);
        var target = ProjectFactory.CreateEmpty();
        filtered.ApplyTo(target, "4.2.0");
        Assert.Equal(["PSAppDeployToolkit.Shared"], target.Toolkit.Extensions);
    }

    [Fact]
    public void SavedLibraryOverwritesAndDeletesReadOnlyItemsWhileProjectSaveAndExportRespectReadOnlyTargets()
    {
        using var work = TestPaths.Temp();

        // User-chosen destinations (.pwproj save, library export, default AtomicFile.WriteAllText) honour ReadOnly.
        var readOnlyTarget = Path.Combine(work, "readonly.json");
        File.WriteAllText(readOnlyTarget, "keep");
        File.SetAttributes(readOnlyTarget, FileAttributes.ReadOnly);
        Assert.Throws<UnauthorizedAccessException>(() => AtomicFile.WriteAllText(readOnlyTarget, "overwrite"));
        Assert.Equal("keep", File.ReadAllText(readOnlyTarget));

        var readOnlyPwproj = Path.Combine(work, "Protected.pwproj");
        File.WriteAllText(readOnlyPwproj, "{}");
        File.SetAttributes(readOnlyPwproj, FileAttributes.ReadOnly);
        Assert.Throws<UnauthorizedAccessException>(() => ProjectSerializer.Save(ProjectFactory.CreateEmpty(), readOnlyPwproj));

        // Packwright's own SavedLibrary storage replaces and deletes read-only item files.
        var snippets = new SavedLibrary<Snippet>(Path.Combine(work, "Snippets"), new SnippetFormat());
        var snippet = new Snippet { Name = "Read-only snippet", Prefix = "ro", Script = "Write-Host 'v1'" };
        snippets.Save(snippet);

        var readOnlyExport = Path.Combine(work, "Exported.pwsnippet");
        File.WriteAllText(readOnlyExport, "protected");
        File.SetAttributes(readOnlyExport, FileAttributes.ReadOnly);
        Assert.Throws<UnauthorizedAccessException>(() => snippets.Export(snippet, readOnlyExport));

        var savedPath = Path.Combine(snippets.Root, snippet.Id.ToString("N") + ".json");
        File.SetAttributes(savedPath, FileAttributes.ReadOnly);

        snippet.Script = "Write-Host 'v2'";
        snippets.Save(snippet);
        Assert.Equal("Write-Host 'v2'", snippets.Find(snippet.Id)!.Script);

        File.SetAttributes(savedPath, FileAttributes.ReadOnly);
        snippets.Delete(snippet.Id);
        Assert.Null(snippets.Find(snippet.Id));

        // Clean up ReadOnly test files so TestPaths.Temp disposal succeeds cleanly.
        File.SetAttributes(readOnlyTarget, FileAttributes.Normal);
        File.SetAttributes(readOnlyPwproj, FileAttributes.Normal);
        File.SetAttributes(readOnlyExport, FileAttributes.Normal);
    }

    [Fact]
    public void Psd1PatcherHandlesLeadingBomPreservesLfNewlinesPopsInlineClosingBracesAndOverwritesReadOnlyFiles()
    {
        const string lfWithBomAndInlineBraces = "\uFEFF@{\n    Nested = @{\n        Inner = @{\n            Flag = $false\n        } }\n    UI = @{\n        DialogStyle = 'Fluent'\n    }\n}\n";

        var patched = Psd1Patcher.Apply(lfWithBomAndInlineBraces, new Dictionary<string, string>
        {
            ["UI.DialogStyle"] = "'Classic'",
        }, out var notFound);

        Assert.Empty(notFound);
        Assert.StartsWith("\uFEFF@{", patched, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", patched, StringComparison.Ordinal);
        Assert.Equal("Classic", Psd1Reader.GetString(Psd1Reader.Read(patched.TrimStart('\uFEFF')), "UI.DialogStyle"));

        using var work = TestPaths.Temp();
        var psd1File = Path.Combine(work, "config.psd1");
        File.WriteAllText(psd1File, "@{\r\n    UI = @{\r\n        DialogStyle = 'Fluent'\r\n    }\r\n}\r\n");
        File.SetAttributes(psd1File, FileAttributes.ReadOnly);

        Assert.Empty(Psd1Patcher.PatchFile(psd1File, new Dictionary<string, string> { ["UI.DialogStyle"] = "'Classic'" }));
        Assert.Equal("Classic", Psd1Reader.GetString(Psd1Reader.Read(File.ReadAllText(psd1File)), "UI.DialogStyle"));
    }

    [Fact]
    public void ScriptSigningPreservesSingleByteAnsiCharactersWhenReplacingAnExistingSignature()
    {
        using var work = TestPaths.Temp();
        var scriptName = "AnsiHelper.ps1";
        var scriptPath = Path.Combine(work, scriptName);

        // 0xA9 is '©' in Windows-1252 / Latin-1 without a UTF-8 BOM (invalid standalone UTF-8 byte).
        var bodyBytes = Encoding.Latin1.GetBytes("# Copyright \u00A9 2026 Contoso\r\nWrite-Output 'ok'\r\n");
        var oldSigBytes = Encoding.ASCII.GetBytes("# SIG # Begin signature block\r\n# T0xE\r\n# SIG # End signature block\r\n");
        File.WriteAllBytes(scriptPath, [.. bodyBytes, .. oldSigBytes]);

        var signer = new FakeSigner();
        var settings = new SigningSettings { Enabled = true, Thumbprint = FakeSigner.Contoso.Thumbprint };
        var signed = ScriptSigning.Sign(
            work,
            [new SigningFile(SigningGroup.Extensions, scriptName)],
            FakeSigner.Contoso,
            settings,
            signer);

        signed.EnsureUnchanged();
        var resultBytes = File.ReadAllBytes(scriptPath);
        Assert.True(resultBytes.AsSpan().StartsWith(bodyBytes));
        Assert.DoesNotContain((byte)0xEF, resultBytes.AsSpan(0, bodyBytes.Length).ToArray());
    }

    [Fact]
    public void SigningPlanIncludesSignedConfigPsd1EvenWhenToolkitFolderIsNamedStrings()
    {
        using var work = TestPaths.Temp();
        var stringsNamedToolkit = Directory.CreateDirectory(Path.Combine(work, "Strings")).FullName;
        ToolkitLibrary.CopyDirectory(TestPaths.CreateToolkit(), stringsNamedToolkit);

        const string sig = "\r\n# SIG # Begin signature block\r\n# QUJD\r\n# SIG # End signature block\r\n";
        File.AppendAllText(Path.Combine(stringsNamedToolkit, "Config", "config.psd1"), sig);

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Signing.Enabled = true;
        project.Signing.SettingsFiles = true;
        project.Signing.Thumbprint = FakeSigner.Contoso.Thumbprint;

        var expected = SigningPlan.Expected(project, stringsNamedToolkit)
            .Where(f => SigningPlan.Includes(project, f.Group))
            .Select(f => f.Path)
            .ToList();

        Assert.Contains(@"Package\Config\config.psd1", expected);
    }

    [Fact]
    public async Task BuildStagingAndRemediationLibraryRejectDanglingJunctionsAndExtractArchiveOverwritesReadOnlyFiles()
    {
        using var work = TestPaths.Temp();

        // 1. BuildStaging rejects a dangling junction at Output\Package without following it.
        var vanishingTarget1 = Directory.CreateDirectory(Path.Combine(work, "VanishingPkgTarget")).FullName;
        var buildOut = Directory.CreateDirectory(Path.Combine(work, "BuildOut")).FullName;
        var pkgJunction = Path.Combine(buildOut, "Package");
        TestPaths.CreateJunction(pkgJunction, vanishingTarget1);
        Directory.Delete(vanishingTarget1);

        var buildErr = await Assert.ThrowsAsync<IOException>(() => PackageBuilder.BuildAsync(
            ProjectFactory.CreateFromInstaller(TestPaths.Msi),
            new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = buildOut }));
        Assert.Contains("is a link", buildErr.Message);
        Assert.False(Directory.Exists(vanishingTarget1));

        // 2. RemediationLibrary.Save rejects a dangling junction and never recreates the deleted target outside the library.
        var remRoot = Directory.CreateDirectory(Path.Combine(work, "RemRoot")).FullName;
        var remSource = Directory.CreateDirectory(Path.Combine(work, "RemSource")).FullName;
        var remProject = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var plan = RemovalPlan.For(remProject);
        RemovalRemediation.WriteTo(remSource, remProject, plan);

        var expectedRemFolder = RemediationLibrary.FolderFor(remRoot, plan);
        var outsideEscapeTarget = Directory.CreateDirectory(Path.Combine(work, "OutsideEscape")).FullName;
        TestPaths.CreateJunction(expectedRemFolder, outsideEscapeTarget);
        Directory.Delete(outsideEscapeTarget);

        var remErr = Assert.Throws<IOException>(() => RemediationLibrary.Save(remRoot, remSource, plan));
        Assert.Contains("is a link", remErr.Message);
        Assert.False(Directory.Exists(outsideEscapeTarget));

        // 3. IntuneWinPacker.ExtractAsync overwrites read-only files in an existing destination folder.
        var packSrc = Directory.CreateDirectory(Path.Combine(work, "PackSrc")).FullName;
        File.WriteAllText(Path.Combine(packSrc, "setup.exe"), "new-payload");
        var archive = await IntuneWinPacker.CreateAsync(packSrc, "setup.exe", Path.Combine(work, "Packed"), "Contoso");

        var extractDest = Directory.CreateDirectory(Path.Combine(work, "ExtractDest")).FullName;
        var existingSetup = Path.Combine(extractDest, "setup.exe");
        File.WriteAllText(existingSetup, "old-readonly-payload");
        File.SetAttributes(existingSetup, FileAttributes.ReadOnly);

        await IntuneWinPacker.ExtractAsync(archive, extractDest);
        Assert.Equal("new-payload", File.ReadAllText(existingSetup));
    }

    [Fact]
    public void SandboxAndUpgradeRunnerScriptsMatchBracketedLogNamesAndVersionsWithoutWildcardErrors()
    {
        using var work = TestPaths.Temp();
        var logDir = Directory.CreateDirectory(Path.Combine(work, "Logs")).FullName;
        var start = DateTime.Now;
        File.WriteAllText(
            Path.Combine(logDir, "Contoso[x64_Install.log"),
            "<![LOG[Installed cleanly]LOG]!><time=\"12:00:00.000+000\" date=\"12-29-2026\" component=\"Install\" context=\"\" type=\"1\" thread=\"1\" file=\"\">");

        var sandboxAst = Parser.ParseInput(SandboxConfig.RunnerScript, out _, out var sandboxErrors);
        Assert.Empty(sandboxErrors);
        var upgradeAst = Parser.ParseInput(UpgradeRunner.Script, out _, out var upgradeErrors);
        Assert.Empty(upgradeErrors);

        var neededSandboxFns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Read-LogSlice",
            "Read-CompressedToolkitLog",
            "Test-ToolkitLog",
        };
        var extractedSandbox = string.Join("\r\n", sandboxAst.EndBlock.Statements
            .OfType<FunctionDefinitionAst>()
            .Where(f => neededSandboxFns.Contains(f.Name))
            .Select(f => f.Extent.Text));
        var getEntryTextFn = upgradeAst.EndBlock.Statements
            .OfType<FunctionDefinitionAst>()
            .Single(f => f.Name == "Get-EntryText")
            .Extent.Text;

        var harnessPath = Path.Combine(work, "harness.ps1");
        File.WriteAllText(harnessPath, $$"""
            $ErrorActionPreference = 'Stop'
            $checks = [System.Collections.Generic.List[object]]::new()
            $config = [pscustomobject]@{
                customLogName = 'Contoso[x64.log'
                logStyle = 'CMTrace'
            }
            function Get-ToolkitFiles([string]$Filter)
            {
                Get-ChildItem -LiteralPath '{{logDir}}' -Filter $Filter -File
            }
            function Add-Check([string]$Id, [string]$Title, [string]$Status, [string]$Detail, [string]$Run)
            {
                $checks.Add([pscustomobject]@{ id = $Id; status = $Status; detail = $Detail })
            }
            {{extractedSandbox}}
            {{getEntryTextFn}}

            Test-ToolkitLog -Run 'Install' -Since ([datetime]'{{start.AddMinutes(-1):O}}')
            $entryText = Get-EntryText @([pscustomobject]@{ name = 'Contoso Agent'; version = '2.4 [beta1' })
            Write-Output "$($checks[0].status)|$($checks[0].detail)|$entryText"
            """, new UTF8Encoding(true));

        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", harnessPath })
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd().Trim();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        Assert.True(proc.ExitCode == 0, stderr);
        Assert.Equal("passed|0 errors and 0 warnings in Contoso[x64_Install.log.|Contoso Agent 2.4 [beta1", stdout);
    }

    [Fact]
    public void LeftoverVendorFolderCheckMatchesMultiAppBrandsIgnoresSubfoldersInsideAppAndFiltersUpgradeTestPaths()
    {
        var zoomProject = new PackageProject();
        zoomProject.App.Name = "Zoom";
        zoomProject.App.Vendor = "Zoom Video Communications, Inc.";
        Assert.True(LeftoverAnalysis.IsVendorFolder(@"$envProgramFiles\Zoom", zoomProject));

        var notepadProject = new PackageProject();
        notepadProject.App.Name = "Notepad++";
        notepadProject.App.Vendor = "Notepad++ Team";
        Assert.False(LeftoverAnalysis.IsVendorFolder(@"$envProgramFiles\Notepad++", notepadProject));

        var contosoProject = new PackageProject();
        contosoProject.App.Name = "Contoso Agent";
        contosoProject.App.Vendor = "Contoso Ltd";
        Assert.True(LeftoverAnalysis.IsVendorFolder(@"$envProgramFiles\Contoso", contosoProject));
        Assert.False(LeftoverAnalysis.IsVendorFolder(@"$envProgramFiles\Contoso Agent\Contoso", contosoProject));
        Assert.False(LeftoverAnalysis.IsVendorFolder(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Contoso", contosoProject));

        var filesAppProject = new PackageProject();
        filesAppProject.App.Name = "Files";
        filesAppProject.App.Vendor = "Contoso Ltd";
        Assert.True(LeftoverAnalysis.IsVendorFolder(@"C:\Program Files\Contoso", filesAppProject));

        // Forward slashes in remove-leftovers Folders still detect missing known plug-ins.
        var citrixProject = new PackageProject();
        citrixProject.App.Name = "Citrix Workspace";
        citrixProject.App.Vendor = "Citrix Systems";
        var cleanup = new Step("remove-leftovers", new Dictionary<string, string> { ["Folders"] = "$envProgramFiles/Citrix/ICA Client" });
        Assert.NotEmpty(LeftoverAnalysis.MissingPlugIns(cleanup, citrixProject));

        // Upgrade test mount and IMECache folders are ignored as test files.
        var report = new TestReport
        {
            Scenario = "Upgrade",
            AppName = "Contoso Agent",
            Leftovers = [@"C:\PreviousPackage\", @"C:\Windows\IMECache\Previous\Invoke-AppDeployToolkit.exe"],
            Checks = [new TestCheck { Id = "uninstall-leftovers", Status = "warning" }],
        };
        var analysis = LeftoverAnalysis.Analyze(report, "Contoso Agent", "Contoso Ltd");
        Assert.Equal(0, analysis.LeftBehindCount);
        Assert.Equal(2, analysis.Ignored.Items.Count);
        Assert.All(analysis.Ignored.Items, i => Assert.Equal("The test's own files", i.Detail));
    }
}
