using System.Diagnostics;
using System.IO.Compression;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using SharpCompress.Archives.SevenZip;

namespace Packwright.Core.Tests;

public sealed class PackagingValidationTests
{
    // -------------------------------------------------------------------------
    // P0-3: WelcomeMode.WhenAppsToClose with no processes
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WelcomeWhenAppsToCloseWithNoProcessesSkipsValidationAndCompatibilityChecks()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        project.Experience.ProcessesToClose.Clear();
        project.Experience.InstallWelcome.Mode = WelcomeMode.WhenAppsToClose;
        project.Experience.InstallWelcome.Silent = false;
        project.Experience.InstallWelcome.AllowMinimize = true;
        project.Experience.InstallWelcome.ContinueOnProcessClosure = true;
        project.Experience.InstallWelcome.AllowDefer = true;
        project.Experience.InstallWelcome.DeferTimes = 0;
        project.Experience.InstallWelcome.DeferDeadline = DateTime.Now.AddDays(-1);

        var toolkit = CreateToolkitWithModule("4.1.8");
        var catalog = PsadtCommandCatalog.ForToolkit(toolkit);
        Assert.True(catalog.IsFromToolkit);
        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: true, catalog: catalog, toolkitVersion: "4.1.8");

        Assert.DoesNotContain(issues, i => i.Area == IssueArea.Experience && i.Message.Contains("Install welcome", StringComparison.OrdinalIgnoreCase));

        var build = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = toolkit,
            OutputPath = Path.Combine(TestPaths.NewTempDirectory(), "Output"),
        });
        Assert.DoesNotContain(build.Warnings, w => w.Contains("Install welcome", StringComparison.OrdinalIgnoreCase));

        // Enabling Always (or adding a process) turns the welcome dialog on and surfaces both validation and compatibility findings.
        project.Experience.InstallWelcome.Mode = WelcomeMode.Always;
        var activeIssues = ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: true, catalog: catalog, toolkitVersion: "4.1.8");
        Assert.Contains(activeIssues, i => i.Severity == IssueSeverity.Error && i.Area == IssueArea.Experience && i.Message.Contains("Install welcome", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(activeIssues, i => i.Severity == IssueSeverity.Warning && i.Area == IssueArea.Experience && i.Message.Contains("in the past", StringComparison.OrdinalIgnoreCase));

        var activeBuild = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = toolkit,
            OutputPath = Path.Combine(TestPaths.NewTempDirectory(), "Output"),
        });
        Assert.Contains(activeBuild.Warnings, w => w.Contains("Install welcome", StringComparison.OrdinalIgnoreCase));
    }

    // -------------------------------------------------------------------------
    // P0-4 & #7: ExtensionLibrary safety, validation, inspection, serialization
    // -------------------------------------------------------------------------

    [Fact]
    public void ExtensionLibraryValidateFolderAndInspectRequireMatchingModuleFile()
    {
        var work = TestPaths.NewTempDirectory();

        var missing = Path.Combine(work, "PSAppDeployToolkit.Missing");
        Assert.NotNull(ExtensionLibrary.ValidateFolder(missing));
        Assert.Null(ExtensionLibrary.Inspect(missing));

        var badName = Directory.CreateDirectory(Path.Combine(work, "Contoso.Helper")).FullName;
        File.WriteAllText(Path.Combine(badName, "Contoso.Helper.psm1"), "function Invoke-ADTBad {}");
        Assert.NotNull(ExtensionLibrary.ValidateFolder(badName));
        Assert.Null(ExtensionLibrary.Inspect(badName));

        // Loose .ps1 or mismatched .psm1 must not satisfy PSADT's module layout requirement.
        var mismatched = Directory.CreateDirectory(Path.Combine(work, "PSAppDeployToolkit.Contoso")).FullName;
        File.WriteAllText(Path.Combine(mismatched, "helper.ps1"), "function Invoke-ADTLoose {}");
        File.WriteAllText(Path.Combine(mismatched, "OtherName.psm1"), "function Invoke-ADTOther {}");
        Assert.Contains("PSAppDeployToolkit.Contoso.psd1", ExtensionLibrary.ValidateFolder(mismatched)!);
        Assert.Null(ExtensionLibrary.Inspect(mismatched));

        // Adding the matching .psm1 makes it valid.
        var psm1Path = Path.Combine(mismatched, "PSAppDeployToolkit.Contoso.psm1");
        File.WriteAllText(psm1Path, "function Invoke-ADTContosoTask { param([string]$Target) }");
        Assert.Null(ExtensionLibrary.ValidateFolder(mismatched));
        var fromPsm1 = ExtensionLibrary.Inspect(mismatched);
        Assert.NotNull(fromPsm1);
        Assert.Equal("PSAppDeployToolkit.Contoso", fromPsm1!.Name);
        Assert.Contains("Invoke-ADTContosoTask", ExtensionLibrary.GetExportedFunctions(mismatched));

        // Adding a matching .psd1 populates Description and FunctionsToExport.
        File.WriteAllText(Path.Combine(mismatched, "PSAppDeployToolkit.Contoso.psd1"), """
            @{
                RootModule = 'PSAppDeployToolkit.Contoso.psm1'
                ModuleVersion = '1.4.2'
                Description = 'Contoso helpers'
                FunctionsToExport = @('Invoke-ADTContosoManifest', 'Invoke-ADTContosoTask')
            }
            """);
        var fromPsd1 = ExtensionLibrary.Inspect(mismatched);
        Assert.NotNull(fromPsd1);
        Assert.Equal("Contoso helpers", fromPsd1!.Description);
        var exported = ExtensionLibrary.GetExportedFunctions(mismatched);
        Assert.Contains("Invoke-ADTContosoManifest", exported);
        Assert.Contains("Invoke-ADTContosoTask", exported);
    }

    [Fact]
    public void ExtensionLibraryListReturnsSortedValidExtensionsAndSkipsInvalidEntries()
    {
        var root = TestPaths.NewTempDirectory();
        CreateExtensionFolder(root, "PSAppDeployToolkit.Zeta", "function Invoke-ADTZeta {}");
        CreateExtensionFolder(root, "PSAppDeployToolkit.Alpha", "function Invoke-ADTAlpha {}");
        Directory.CreateDirectory(Path.Combine(root, "NotAnExtension"));
        Directory.CreateDirectory(Path.Combine(root, ".packwright-import-temp"));
        var broken = Directory.CreateDirectory(Path.Combine(root, "PSAppDeployToolkit.Broken")).FullName;
        File.WriteAllText(Path.Combine(broken, "readme.txt"), "not a module");

        var library = new ExtensionLibrary(root);
        var names = library.List().Select(e => e.Name).ToArray();

        Assert.Equal(["PSAppDeployToolkit.Alpha", "PSAppDeployToolkit.Zeta"], names);
    }

    [Fact]
    public void ExtensionLibraryRemoveDeletesValidExtensionAndRejectsTraversalNames()
    {
        var parent = TestPaths.NewTempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(parent, "Library")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(parent, "Sibling")).FullName;
        var siblingMarker = Path.Combine(sibling, "keep.txt");
        File.WriteAllText(siblingMarker, "protected");

        var extDir = CreateExtensionFolder(root, "PSAppDeployToolkit.Demo", "function Invoke-ADTDemo {}");
        var library = new ExtensionLibrary(root);

        foreach (var bad in new[] { "", " ", ".", "..", @"..\Sibling", @"PSAppDeployToolkit.Demo\..\..\Sibling", "PSAppDeployToolkit.Foo/Bar", "OtherFolder" })
        {
            Assert.Throws<ArgumentException>(() => library.Remove(bad));
        }

        Assert.True(File.Exists(siblingMarker));
        Assert.True(Directory.Exists(extDir));

        library.Remove("PSAppDeployToolkit.Demo");
        Assert.False(Directory.Exists(extDir));
        Assert.True(File.Exists(siblingMarker));

        // Removing an already-removed valid extension name is a safe no-op.
        library.Remove("PSAppDeployToolkit.Demo");
    }

    [Fact]
    public void ExtensionLibraryImportFolderGuardsInPlaceReimportAndReplacesSafely()
    {
        var work = TestPaths.NewTempDirectory();
        var libraryRoot = Path.Combine(work, "Library");
        var library = new ExtensionLibrary(libraryRoot);

        var sourceV1 = CreateExtensionFolder(Path.Combine(work, "v1"), "PSAppDeployToolkit.Demo", "function Invoke-ADTDemoV1 {}", description: "Demo v1");
        var imported = library.ImportFolder(sourceV1);
        Assert.Equal("Demo v1", imported.Description);

        // Re-importing the already-installed library folder must not delete it.
        var reimported = library.ImportFolder(imported.Path);
        Assert.Equal(imported.Path, reimported.Path);
        Assert.Equal("Demo v1", reimported.Description);
        Assert.True(File.Exists(Path.Combine(imported.Path, "PSAppDeployToolkit.Demo.psm1")));

        // Importing a newer version replaces cleanly without leaving staging/backup directories behind.
        var sourceV2 = CreateExtensionFolder(Path.Combine(work, "v2"), "PSAppDeployToolkit.Demo", "function Invoke-ADTDemoV2 {}", description: "Demo v2");
        var updated = library.ImportFolder(sourceV2);
        Assert.Equal("Demo v2", updated.Description);
        Assert.Contains("Invoke-ADTDemoV2", File.ReadAllText(Path.Combine(updated.Path, "PSAppDeployToolkit.Demo.psm1")));
        Assert.DoesNotContain(Directory.GetDirectories(libraryRoot), d => Path.GetFileName(d).StartsWith(".packwright-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ExtensionLibraryResolveAndProjectSerializerDistinguishLocalAndCentralExtensions()
    {
        var work = TestPaths.NewTempDirectory();
        var centralRoot = Path.Combine(work, "Central");
        var projectDirA = Directory.CreateDirectory(Path.Combine(work, "ProjectA")).FullName;
        var projectDirB = Directory.CreateDirectory(Path.Combine(work, "ProjectB")).FullName;

        var centralExt = CreateExtensionFolder(centralRoot, "PSAppDeployToolkit.Shared", "function Invoke-ADTCentral {}", description: "Central copy");
        var localExt = CreateExtensionFolder(projectDirA, "PSAppDeployToolkit.Shared", "function Invoke-ADTLocal {}", description: "Local copy");
        var library = new ExtensionLibrary(centralRoot);

        // Bare folder name resolves to central library; .\ prefixed path resolves to project-local copy.
        var resolvedCentral = library.Resolve("PSAppDeployToolkit.Shared", p => Path.Combine(projectDirA, p));
        Assert.Equal(Path.GetFullPath(centralExt), Path.GetFullPath(resolvedCentral!));
        Assert.Equal(Path.GetFullPath(centralExt), Path.GetFullPath(ExtensionLibrary.ResolvePath("PSAppDeployToolkit.Shared", projectDirA, centralRoot)!));

        var resolvedLocal = library.Resolve(@".\PSAppDeployToolkit.Shared", p => Path.Combine(projectDirA, p));
        Assert.Equal(Path.GetFullPath(localExt), Path.GetFullPath(resolvedLocal!));
        Assert.Equal(Path.GetFullPath(localExt), Path.GetFullPath(ExtensionLibrary.ResolvePath(@".\PSAppDeployToolkit.Shared", projectDirA, centralRoot)!));

        Assert.Null(library.Resolve("PSAppDeployToolkit.NonExistent", p => Path.Combine(projectDirA, p)));
        Assert.Null(ExtensionLibrary.ResolvePath("PSAppDeployToolkit.NonExistent", projectDirA, centralRoot));

        // Saving a project with a sibling local extension writes .\PSAppDeployToolkit.Shared and keeps fingerprint + Save As stable.
        var msi = Path.Combine(projectDirA, Path.GetFileName(TestPaths.Msi));
        File.Copy(TestPaths.Msi, msi);
        var project = ProjectFactory.CreateFromInstaller(msi, "Packaging team", "Contoso IT");
        project.Toolkit.Extensions.Add(localExt);

        var fingerprintBeforeSave = ProjectFingerprint.Compute(project);
        var pathA = Path.Combine(projectDirA, "App.pwproj");
        ProjectSerializer.Save(project, pathA);

        var savedJson = File.ReadAllText(pathA);
        Assert.Contains(@".\\PSAppDeployToolkit.Shared", savedJson);

        var loadedA = ProjectSerializer.Load(pathA);
        Assert.Equal(@".\PSAppDeployToolkit.Shared", Assert.Single(loadedA.Toolkit.Extensions));
        Assert.Equal(Path.GetFullPath(localExt), Path.GetFullPath(ExtensionLibrary.ResolvePath(loadedA.Toolkit.Extensions[0], loadedA.ProjectDirectory, centralRoot)!));
        Assert.Equal(fingerprintBeforeSave, ProjectFingerprint.Compute(loadedA));

        // Save As to a different directory must rebase to ProjectA's local folder rather than matching Central.
        var pathB = Path.Combine(projectDirB, "App.pwproj");
        ProjectSerializer.Save(loadedA, pathB);
        var loadedB = ProjectSerializer.Load(pathB);
        Assert.Equal(Path.GetFullPath(localExt), Path.GetFullPath(ExtensionLibrary.ResolvePath(loadedB.Toolkit.Extensions[0], loadedB.ProjectDirectory, centralRoot)!));
    }

    // -------------------------------------------------------------------------
    // P0-5: ScriptAnalyzer local functions, extension commands & colon-bound args
    // -------------------------------------------------------------------------

    [Fact]
    public void ScriptAnalyzerExemptsLocalFunctionsAndAllowedExtensionCommands()
    {
        const string localScript = """
            function Invoke-ADTLocalHelper {
                param([string]$Message)
                Write-ADTLogEntry -Message $Message
            }
            Invoke-ADTLocalHelper -Message 'hello'
            """;
        Assert.Empty(ScriptAnalyzer.Analyze(localScript));

        const string extScript = "Invoke-ADTCustomAction -Target 'contoso'";
        var unknownProblems = ScriptAnalyzer.Analyze(extScript);
        var unknown = Assert.Single(unknownProblems);
        Assert.True(unknown.IsUnknownCommand);

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Invoke-ADTCustomAction" };
        Assert.Empty(ScriptAnalyzer.Analyze(extScript, allowedCommands: allowed));
    }

    [Fact]
    public void ScriptAnalyzerHandlesPositionalArgumentsWithColonBoundNamedParameters()
    {
        Assert.Empty(ScriptAnalyzer.Analyze("Start-ADTProcess 'setup.exe' -ArgumentList:'/S'"));
        Assert.Empty(ScriptAnalyzer.Analyze("Start-ADTProcess -NoWait 'setup.exe'"));
        Assert.Empty(ScriptAnalyzer.Analyze("Start-ADTProcess -FilePath:'setup.exe' -ArgumentList:'/S'"));

        var missingFilePath = ScriptAnalyzer.Analyze("Start-ADTProcess -ArgumentList:'/S'");
        Assert.Contains(missingFilePath, p => !p.IsUnknownCommand && p.Message.Contains("FilePath", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ProjectValidatorRecognisesExtensionCommandsAndDowngradesUnknownAdtCallsWhenExtensionsAttached()
    {
        var work = TestPaths.NewTempDirectory();
        var centralRoot = Path.Combine(work, "Extensions");
        CreateExtensionFolder(centralRoot, "PSAppDeployToolkit.Contoso", "function Invoke-ADTContosoSync { param([string]$Mode) }");

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        project.Toolkit.Extensions.Add("PSAppDeployToolkit.Contoso");

        var knownStep = StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = "Invoke-ADTContosoSync -Mode 'Fast'" });
        var unknownStep = StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = "Invoke-ADTUndiscoveredHelper -Flag" });
        project.Install.Post.Add(knownStep);
        project.Install.Post.Add(unknownStep);

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: true, extensionLibraryRoot: centralRoot);
        Assert.DoesNotContain(issues, i => i.Step == knownStep);

        var unknownIssue = Assert.Single(issues, i => i.Step == unknownStep);
        Assert.Equal(IssueSeverity.Warning, unknownIssue.Severity);

        // Without extensions attached, an unknown -ADT command remains a build-blocking error.
        project.Toolkit.Extensions.Clear();
        var withoutExtIssues = ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: true, extensionLibraryRoot: centralRoot);
        var blockingIssue = Assert.Single(withoutExtIssues, i => i.Step == unknownStep);
        Assert.Equal(IssueSeverity.Error, blockingIssue.Severity);
    }

    // -------------------------------------------------------------------------
    // P0-6 & P2-18: Psd1Patcher multi-line safety, accent colours & localized strings
    // -------------------------------------------------------------------------

    [Fact]
    public void Psd1PatcherSafelyPatchesMultilineStringsHereStringsAndArrays()
    {
        const string original = """
            @{
                CloseAppsPrompt = @{
                    CustomMessage = 'Line 1
            } not a closing brace
            Line 3'
                    HereNote = @'
            } inside here-string
            second line
            '@
                    Items = @(
                        'alpha'
                        'beta'
                    )
                    Fluent = @{
                        DialogMessage = @{
                            Install = 'Old install text'
                        }
                    }
                }
                RestartPrompt = @{
                    Message = @{
                        Install = 'Old restart text'
                    }
                }
            }
            """;

        var patches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CloseAppsPrompt.CustomMessage"] = Ps.DataString("First line\nSecond line"),
            ["CloseAppsPrompt.Fluent.DialogMessage.Install"] = Ps.DataString("New install text"),
            ["RestartPrompt.Message.Install"] = Ps.DataString("New restart text"),
        };

        var patchedOnce = Psd1Patcher.Apply(original, patches, out var missingOnce);
        Assert.Empty(missingOnce);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(patchedOnce));

        var parsedOnce = Psd1Reader.Read(patchedOnce);
        Assert.Equal("First line\nSecond line", Psd1Reader.GetString(parsedOnce, "CloseAppsPrompt.CustomMessage")?.Replace("\r\n", "\n"));
        Assert.Equal("New install text", Psd1Reader.GetString(parsedOnce, "CloseAppsPrompt.Fluent.DialogMessage.Install"));
        Assert.Equal("New restart text", Psd1Reader.GetString(parsedOnce, "RestartPrompt.Message.Install"));

        // Re-patching the already multi-line value must stay clean and keep subsequent sections intact.
        var repatched = Psd1Patcher.Apply(patchedOnce, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CloseAppsPrompt.CustomMessage"] = Ps.DataString("Single replacement"),
            ["RestartPrompt.Message.Install"] = Ps.DataString("Second restart text"),
        }, out var missingTwice);
        Assert.Empty(missingTwice);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(repatched));

        var parsedTwice = Psd1Reader.Read(repatched);
        Assert.Equal("Single replacement", Psd1Reader.GetString(parsedTwice, "CloseAppsPrompt.CustomMessage"));
        Assert.Equal("Second restart text", Psd1Reader.GetString(parsedTwice, "RestartPrompt.Message.Install"));
    }

    [Theory]
    [InlineData("#0078D4", "0xFF0078D4")]
    [InlineData("#800078d4", "0x800078D4")]
    [InlineData("0x0078D4", "0xFF0078D4")]
    [InlineData("0xFF0078D4", "0xFF0078D4")]
    [InlineData("0X80abcdef", "0x80ABCDEF")]
    public void Psd1PatcherAcceptsAndNormalizesValidAccentColors(string input, string expected)
    {
        Assert.True(Psd1Patcher.IsValidAccentColor(input));
        Assert.Equal(expected, Psd1Patcher.NormalizeAccent(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("#0x0078D4")]
    [InlineData("0078D4")]
    [InlineData("#12345")]
    [InlineData("#GGGGGG")]
    [InlineData("0x12345")]
    [InlineData("blue")]
    public void Psd1PatcherRejectsInvalidAccentColors(string input)
    {
        Assert.False(Psd1Patcher.IsValidAccentColor(input));
        Assert.Null(Psd1Patcher.NormalizeAccent(input));
    }

    [Fact]
    public async Task PackageBuilderPatchesCustomWelcomeAndWordingIntoLocalizedStringsFiles()
    {
        var toolkit = TestPaths.CreateToolkit();
        var deDir = Directory.CreateDirectory(Path.Combine(toolkit, "Strings", "de")).FullName;
        File.WriteAllText(Path.Combine(deDir, "strings.psd1"), """
            @{
                BlockExecutionText = @{
                    Subtitle = @{
                        Install = '{Toolkit\CompanyName} - Installation'
                        Repair = '{Toolkit\CompanyName} - Reparatur'
                        Uninstall = '{Toolkit\CompanyName} - Deinstallation'
                    }
                    Message = @{
                        Install = 'DE Block Install'
                        Repair = 'DE Block Repair'
                        Uninstall = 'DE Block Uninstall'
                    }
                }
                CloseAppsPrompt = @{
                    CustomMessage = ''
                    Fluent = @{
                        Subtitle = @{
                            Install = '{Toolkit\CompanyName} - Installation'
                            Repair = '{Toolkit\CompanyName} - Reparatur'
                            Uninstall = '{Toolkit\CompanyName} - Deinstallation'
                        }
                        DialogMessage = @{
                            Install = 'DE Standard Willkommen'
                            Repair = 'DE Standard Reparatur'
                            Uninstall = 'DE Standard Deinstallation'
                        }
                        DialogMessageNoProcesses = @{
                            Install = 'DE Keine Prozesse Install'
                            Repair = 'DE Keine Prozesse Repair'
                            Uninstall = 'DE Keine Prozesse Uninstall'
                        }
                    }
                }
                InstallationPrompt = @{
                    Subtitle = @{
                        Install = '{Toolkit\CompanyName} - Installation'
                        Repair = '{Toolkit\CompanyName} - Reparatur'
                        Uninstall = '{Toolkit\CompanyName} - Deinstallation'
                    }
                }
                ProgressPrompt = @{
                    Subtitle = @{
                        Install = '{Toolkit\CompanyName} - Installation'
                        Repair = '{Toolkit\CompanyName} - Reparatur'
                        Uninstall = '{Toolkit\CompanyName} - Deinstallation'
                    }
                }
                RestartPrompt = @{
                    Subtitle = @{
                        Install = '{Toolkit\CompanyName} - Installation'
                        Repair = '{Toolkit\CompanyName} - Reparatur'
                        Uninstall = '{Toolkit\CompanyName} - Deinstallation'
                    }
                    Message = @{
                        Install = 'DE Standard Neustart'
                        Repair = 'DE Standard Neustart Repair'
                        Uninstall = 'DE Standard Neustart Uninstall'
                    }
                }
            }
            """);

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        project.Experience.WelcomeCustomMessage = "Bitte alle Dokumente speichern.";
        project.Experience.Wording.RestartMessage = "Custom restart prompt";
        project.Experience.Wording.WelcomeCloseMessage = string.Empty;

        var result = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = toolkit,
            OutputPath = Path.Combine(TestPaths.NewTempDirectory(), "Output"),
        });

        var builtDe = Path.Combine(result.PackagePath, "Strings", "de", "strings.psd1");
        var text = File.ReadAllText(builtDe);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(text));

        var parsed = Psd1Reader.Read(text);
        Assert.Equal("Bitte alle Dokumente speichern.", Psd1Reader.GetString(parsed, "CloseAppsPrompt.CustomMessage"));
        Assert.Equal("Custom restart prompt", Psd1Reader.GetString(parsed, "RestartPrompt.Message.Install"));
        Assert.Equal("DE Standard Willkommen", Psd1Reader.GetString(parsed, "CloseAppsPrompt.Fluent.DialogMessage.Install"));
        Assert.Contains("Installation", Psd1Reader.GetString(parsed, "CloseAppsPrompt.Fluent.Subtitle.Install"));
    }

    // -------------------------------------------------------------------------
    // P0-7 & P2-20: LeftoverAnalysis file classification & per-user vendor guard
    // -------------------------------------------------------------------------

    [Fact]
    public void LeftoverAnalysisClassifiesFilesDirectlyWhenFolderMarkersArePresent()
    {
        var modernReport = new TestReport
        {
            Scenario = "Lifecycle",
            AppName = "Contoso Agent",
            Leftovers =
            [
                @"C:\Program Files\Contoso\",
                @"C:\Program Files\Contoso\LICENSE",
                @"C:\Program Files\Contoso\config.yaml",
                @"C:\Program Files\Contoso\logo.svg",
                @"C:\ProgramData\Contoso\state",
            ],
        };

        var analysis = LeftoverAnalysis.Analyze(modernReport, "Contoso Agent", "Contoso Ltd");
        var leftBehind = analysis.Group(LeftoverGroupKind.LeftBehind)!;
        var step = Assert.Single(leftBehind.Fix);

        var files = Ps.SplitList(step.Get("Files")).ToList();
        var folders = Ps.SplitList(step.Get("Folders")).ToList();

        Assert.Contains(@"$envProgramFiles\Contoso\LICENSE", files);
        Assert.Contains(@"$envProgramFiles\Contoso\config.yaml", files);
        Assert.Contains(@"$envProgramFiles\Contoso\logo.svg", files);
        Assert.Contains(@"$envProgramData\Contoso\state", files);
        Assert.DoesNotContain(@"$envProgramData\Contoso\state", folders);

        // Legacy report without trailing-slash folder markers keeps the extensionless folder heuristic.
        var legacyReport = new TestReport
        {
            Scenario = "Lifecycle",
            AppName = "Contoso Agent",
            Leftovers =
            [
                @"C:\ProgramData\Contoso\Cache",
            ],
        };
        var legacyAnalysis = LeftoverAnalysis.Analyze(legacyReport, "Contoso Agent", "Contoso Ltd");
        var legacyStep = Assert.Single(legacyAnalysis.Group(LeftoverGroupKind.LeftBehind)!.Fix);
        Assert.Contains(@"$envProgramData\Contoso\Cache", Ps.SplitList(legacyStep.Get("Folders")));
    }

    [Fact]
    public void LeftoverAnalysisProtectsPerUserVendorContainersFromWholesaleDeletion()
    {
        var report = new TestReport
        {
            Scenario = "Lifecycle",
            AppName = "Contoso Agent",
            Leftovers =
            [
                @"C:\Users\WDAGUtilityAccount\AppData\Local\Contoso\",
                @"C:\Users\WDAGUtilityAccount\AppData\Local\Contoso\Agent\",
                @"C:\Users\WDAGUtilityAccount\AppData\Local\Contoso\Agent\settings.json",
                @"HKEY_CURRENT_USER\Software\Contoso",
                @"HKEY_CURRENT_USER\Software\Contoso\Agent",
            ],
        };

        var analysis = LeftoverAnalysis.Analyze(report, "Contoso Agent", "Contoso Ltd");
        var step = Assert.Single(analysis.Group(LeftoverGroupKind.LeftBehind)!.Fix);

        var profilePaths = Ps.SplitList(step.Get("ProfilePaths")).ToList();
        var userKeys = Ps.SplitList(step.Get("UserKeys")).ToList();

        Assert.Equal([@"AppData\Local\Contoso\Agent"], profilePaths);
        Assert.DoesNotContain(@"AppData\Local\Contoso", profilePaths);
        Assert.Equal([@"HKCU\Software\Contoso\Agent"], userKeys);
        Assert.DoesNotContain(@"HKCU\Software\Contoso", userKeys);
    }

    // -------------------------------------------------------------------------
    // P0-8 & P1-15: SandboxConfig custom logs, legacy/compressed, append offsets, brackets
    // -------------------------------------------------------------------------

    [Fact]
    public void SandboxTestConfigIncludesLogSettingsAndRunnerScriptParsesCleanly()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        project.Toolkit.CustomLogName = "ContosoSetup.log";
        project.Toolkit.LogStyle = "Legacy";
        project.Toolkit.CompressLogs = true;

        var json = JsonSerializer.Deserialize<JsonElement>(SandboxConfig.TestConfigJson(project));
        Assert.Equal("ContosoSetup.log", json.GetProperty("customLogName").GetString());
        Assert.Equal("Legacy", json.GetProperty("logStyle").GetString());
        Assert.True(json.GetProperty("compressLogs").GetBoolean());

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(SandboxConfig.RunnerScript));
        Assert.Contains("\"$target.tmp\"", SandboxConfig.RunnerScript, StringComparison.Ordinal);
        Assert.Contains("-LiteralPath", SandboxConfig.RunnerScript, StringComparison.Ordinal);
    }

    [Fact]
    public void SandboxRunnerTestToolkitLogHandlesCustomNameLegacyCompressedAppendOffsetsAndBracketPaths()
    {
        var root = Path.Combine(TestPaths.NewTempDirectory(), "Logs[1]");
        var logDir = Directory.CreateDirectory(Path.Combine(root, "ToolkitLogs")).FullName;
        var zipLogDir = Directory.CreateDirectory(Path.Combine(root, "ZipLogs")).FullName;
        var outDir = Directory.CreateDirectory(Path.Combine(root, "Out")).FullName;

        // Build a zip archive containing a CMTrace log with 1 warning (type="2") and 1 error (type="3").
        var zipPath = Path.Combine(zipLogDir, "Contoso_Install_20261217.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("Contoso_Install.log");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.WriteLine("""<![LOG[Warn message]LOG]!><time="10:00:00.000+00" date="12-17-2026" component="PSAppDeployToolkit" context="SYSTEM" type="2" thread="1" file="">""");
            writer.WriteLine("""<![LOG[Error message]LOG]!><time="10:00:01.000+00" date="12-17-2026" component="PSAppDeployToolkit" context="SYSTEM" type="3" thread="1" file="">""");
        }

        var ast = Parser.ParseInput(SandboxConfig.RunnerScript, out _, out var parseErrors);
        Assert.Empty(parseErrors);
        var functions = string.Join("\n", ast.EndBlock.Statements.OfType<FunctionDefinitionAst>().Select(f => f.Extent.Text));

        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.Runspace.SessionStateProxy.SetVariable("logDir", logDir);
        ps.Runspace.SessionStateProxy.SetVariable("zipLogDir", zipLogDir);
        ps.Runspace.SessionStateProxy.SetVariable("outDir", outDir);
        ps.AddScript(functions + "\n" + """
            $ErrorActionPreference = 'Stop'
            function Write-Host {}
            function Get-ToolkitLogFolders { @([System.String]$config.logPath) }
            $resultsDir = $outDir
            $report = [ordered]@{ heartbeat = $null; runs = [System.Collections.Generic.List[System.Object]]::new(); checks = [System.Collections.Generic.List[System.Object]]::new() }
            $since = (Get-Date).AddMinutes(-1)

            # Case A: CustomLogName + Legacy style + append-mode byte offset slicing inside a [bracket] folder.
            $config = [pscustomobject]@{
                logPath = $logDir
                customLogName = 'ContosoCustom.log'
                logStyle = 'Legacy'
                compressLogs = $false
                installName = 'ContosoAgent'
                appName = 'Contoso Agent'
            }
            $logFile = Join-Path $logDir 'ContosoCustom.log'
            [System.IO.File]::WriteAllText($logFile, "[2026-12-17 10:00:00] [Install] [Warning] :: First warning`r`n[2026-12-17 10:00:01] [Install] [Error] :: First failure`r`n")
            Test-ToolkitLog -Run 'Install' -Since $since

            $offsets = Get-ToolkitLogOffsets
            [System.IO.File]::AppendAllText($logFile, "[2026-12-17 10:01:00] [Install] [Info] :: Clean reinstall`r`n")
            Test-ToolkitLog -Run 'Reinstall' -Since $since -BeforeOffsets $offsets

            # Case B: Compressed zip log fallback with CMTrace format.
            $config = [pscustomobject]@{
                logPath = $zipLogDir
                customLogName = ''
                logStyle = 'CMTrace'
                compressLogs = $true
                installName = 'Contoso'
                appName = 'Contoso Agent'
            }
            Test-ToolkitLog -Run 'CompressedInstall' -Since $since

            # Case C: Atomic Save-Report in [bracket] path.
            Save-Report

            "$($report.checks[0].status)|$($report.checks[0].detail)"
            "$($report.checks[1].status)|$($report.checks[1].detail)"
            "$($report.checks[2].status)|$($report.checks[2].detail)"
            (Test-Path -LiteralPath (Join-Path $outDir 'results.json')).ToString()
            (Test-Path -LiteralPath (Join-Path $outDir 'results.json.tmp')).ToString()
            """);

        var output = ps.Invoke<string>();
        Assert.Empty(ps.Streams.Error);

        Assert.StartsWith("warning|", output[0]);
        Assert.Contains("1 errors and 1 warnings", output[0]);

        Assert.StartsWith("passed|", output[1]);
        Assert.Contains("0 errors and 0 warnings", output[1]);

        Assert.StartsWith("warning|", output[2]);
        Assert.Contains("1 errors and 1 warnings", output[2]);

        Assert.Equal("True", output[3]);
        Assert.Equal("False", output[4]);
    }

    // -------------------------------------------------------------------------
    // P1-9: IntuneWinPacker streaming ExtractAsync
    // -------------------------------------------------------------------------

    [Fact]
    public async Task IntuneWinPackerStreamingExtractRoundTripsLargePayloadAndRejectsTampering()
    {
        var work = TestPaths.NewTempDirectory();
        var src = Directory.CreateDirectory(Path.Combine(work, "Src")).FullName;
        var largeBytes = new byte[300 * 1024];
        new Random(42).NextBytes(largeBytes);
        File.WriteAllBytes(Path.Combine(src, "payload.bin"), largeBytes);
        File.WriteAllText(Path.Combine(src, "Invoke-AppDeployToolkit.exe"), "MZ");

        var outDir = Directory.CreateDirectory(Path.Combine(work, "Out")).FullName;
        var intuneWin = await IntuneWinPacker.CreateAsync(src, "Invoke-AppDeployToolkit.exe", outDir, "LargeApp");

        var extracted = Path.Combine(work, "Extracted");
        await IntuneWinPacker.ExtractAsync(intuneWin, extracted);
        Assert.Equal(largeBytes, File.ReadAllBytes(Path.Combine(extracted, "payload.bin")));
        Assert.Equal("MZ", File.ReadAllText(Path.Combine(extracted, "Invoke-AppDeployToolkit.exe")));

        // Tamper ciphertext byte -> must fail HMAC before writing extracted files.
        var tamperedMac = Path.Combine(work, "tampered-mac.intunewin");
        File.Copy(intuneWin, tamperedMac);
        using (var zip = ZipFile.Open(tamperedMac, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("IntuneWinPackage/Contents/IntunePackage.intunewin")!;
            byte[] data;
            using (var s = entry.Open())
            {
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                data = ms.ToArray();
            }

            data[^1] ^= 0xFF;
            entry.Delete();
            var replacement = zip.CreateEntry("IntuneWinPackage/Contents/IntunePackage.intunewin", CompressionLevel.NoCompression);
            using var ws = replacement.Open();
            ws.Write(data, 0, data.Length);
        }

        var failedMacDest = Path.Combine(work, "FailedMac");
        await Assert.ThrowsAsync<CryptographicException>(() => IntuneWinPacker.ExtractAsync(tamperedMac, failedMacDest));
        Assert.False(File.Exists(Path.Combine(failedMacDest, "payload.bin")));

        // Tamper InitializationVector in Detection.xml -> must fail IV verification.
        var tamperedIv = Path.Combine(work, "tampered-iv.intunewin");
        File.Copy(intuneWin, tamperedIv);
        using (var zip = ZipFile.Open(tamperedIv, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("IntuneWinPackage/Metadata/Detection.xml")!;
            XDocument doc;
            using (var s = entry.Open())
            {
                doc = XDocument.Load(s);
            }

            var ivEl = doc.Descendants("InitializationVector").Single();
            var ivBytes = Convert.FromBase64String(ivEl.Value);
            ivBytes[0] ^= 0x01;
            ivEl.Value = Convert.ToBase64String(ivBytes);
            entry.Delete();
            var replacement = zip.CreateEntry("IntuneWinPackage/Metadata/Detection.xml");
            using var ws = replacement.Open();
            doc.Save(ws);
        }

        await Assert.ThrowsAsync<CryptographicException>(() => IntuneWinPacker.ExtractAsync(tamperedIv, Path.Combine(work, "FailedIv")));

        // Truncate payload -> must throw InvalidDataException.
        var truncated = Path.Combine(work, "truncated.intunewin");
        File.Copy(intuneWin, truncated);
        using (var zip = ZipFile.Open(truncated, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("IntuneWinPackage/Contents/IntunePackage.intunewin")!;
            entry.Delete();
            var replacement = zip.CreateEntry("IntuneWinPackage/Contents/IntunePackage.intunewin", CompressionLevel.NoCompression);
            using var ws = replacement.Open();
            ws.Write([1, 2, 3, 4], 0, 4);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => IntuneWinPacker.ExtractAsync(truncated, Path.Combine(work, "FailedTrunc")));
    }

    // -------------------------------------------------------------------------
    // P1-12 & #6: ProjectValidator rules, routing, contracts & updated copy
    // -------------------------------------------------------------------------

    [Fact]
    public void ProjectValidatorSeparatesSupportFilesAndRecognisesFilesInsideAddedFolders()
    {
        var work = TestPaths.NewTempDirectory();
        var supportExe = Path.Combine(work, "helper.exe");
        File.WriteAllText(supportExe, "stub");
        var appDir = Directory.CreateDirectory(Path.Combine(work, "AppDir")).FullName;
        File.WriteAllText(Path.Combine(appDir, "setup.exe"), "stub");

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        project.Files.Add(new PackageFile { SourcePath = supportExe, Folder = PackageFolder.SupportFiles });
        project.Files.Add(new PackageFile { SourcePath = appDir, Folder = PackageFolder.Files, IsDirectory = true });

        var supportRefStep = StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = "helper.exe" });
        var folderPresentStep = StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = @"AppDir\setup.exe" });
        var folderMissingStep = StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = @"AppDir\missing.exe" });
        project.Install.Post.Add(supportRefStep);
        project.Install.Post.Add(folderPresentStep);
        project.Install.Post.Add(folderMissingStep);

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: false);

        var supportWarn = Assert.Single(issues, i => i.Step == supportRefStep);
        Assert.Equal(IssueSeverity.Warning, supportWarn.Severity);
        Assert.Contains("Package files (Files folder)", supportWarn.Message);

        Assert.DoesNotContain(issues, i => i.Step == folderPresentStep);

        var missingWarn = Assert.Single(issues, i => i.Step == folderMissingStep);
        Assert.Equal(IssueSeverity.Warning, missingWarn.Severity);
    }

    [Fact]
    public void ProjectValidatorValidatesUninstallProductCodesConditionsAccentColorsLogNameAndDeferrals()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        project.Toolkit.FluentAccentColor = "#0x0078D4";
        project.Toolkit.FluentAccentColorDark = "not-hex";
        project.Toolkit.CustomLogName = @"..\evil.log";

        project.Experience.InstallWelcome.Mode = WelcomeMode.Always;
        project.Experience.InstallWelcome.Silent = false;
        project.Experience.InstallWelcome.AllowDefer = true;
        project.Experience.InstallWelcome.DeferTimes = 0;
        project.Experience.InstallWelcome.DeferDays = null;
        project.Experience.InstallWelcome.DeferDeadline = null;

        project.Experience.UninstallWelcome.Mode = WelcomeMode.Always;
        project.Experience.UninstallWelcome.Silent = false;
        project.Experience.UninstallWelcome.AllowDefer = false;
        project.Experience.UninstallWelcome.AllowDeferOnlyWhenAppsOpen = true;

        var badUninstall = StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["ProductCode"] = "not-a-guid" });
        project.Uninstall.Main.Add(badUninstall);

        var badRegCond = StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "test" });
        badRegCond.Condition = new StepCondition { Kind = ConditionKind.RegistryValueExists, Value = @"HKLM:\SOFTWARE\Contoso", Value2 = string.Empty };
        project.Install.Post.Add(badRegCond);

        var badAppCond = StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "test" });
        badAppCond.Condition = new StepCondition { Kind = ConditionKind.ApplicationInstalled, Value = "Contoso", Value2 = "Fuzzy" };
        project.Install.Post.Add(badAppCond);

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: false);

        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Area == IssueArea.Experience && i.Message.Contains("Accent colour", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Area == IssueArea.Experience && i.Message.Contains("Dark mode accent colour", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Area == IssueArea.Application && ReferenceEquals(i.Target, project.Toolkit) && i.Message.Contains("Custom log name", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Warning && i.Area == IssueArea.Experience && i.Message.Contains("without a limit", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Warning && i.Area == IssueArea.Experience && i.Message.Contains("deferral is turned off", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Step == badUninstall && i.Message.Contains("valid MSI product code", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Step == badRegCond && i.Message.Contains("no value name", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Step == badAppCond && i.Message.Contains("unsupported match mode", StringComparison.Ordinal));

        // Valid values clear those errors.
        project.Toolkit.FluentAccentColor = "#0078D4";
        project.Toolkit.FluentAccentColorDark = "0xFF4CC2FF";
        project.Toolkit.CustomLogName = "Contoso.log";
        badRegCond.Condition.Value2 = "Version";
        badAppCond.Condition.Value2 = "Wildcard";
        badUninstall.Set("ProductCode", "{11111111-2222-3333-4444-555555555555}");

        var cleared = ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: false);
        Assert.DoesNotContain(cleared, i => i.Severity == IssueSeverity.Error);
    }

    [Fact]
    public void ProjectValidatorCatchesRemediationRegexDangerousProcessesSizeLimitsAndUnsupportedSteps()
    {
        var project = ProjectFactory.CreateForRemoval("Packaging team", "Contoso");
        project.App.Name = "Agent";
        project.App.Vendor = "Contoso";
        project.Intune.RemovalScope = RemovalScope.Everywhere;
        project.Intune.RestartIntuneAfterRemoval = true;

        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "powershell" });
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "IntuneManagementExtension.exe" });
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "Docker Desktop" });
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "app*" });

        var badRegex = StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = "Contoso [unclosed",
            ["NameMatch"] = "Regex",
            ["FilterScript"] = "$true",
            ["ProductCode"] = "{11111111-2222-3333-4444-555555555555}, {22222222-3333-4444-5555-666666666666}",
        });
        project.Uninstall.Main.Add(badRegex);

        var unsupported = StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "hello" });
        project.Uninstall.Post.Add(unsupported);
        project.Uninstall.Post.Add(StepCatalog.Create("remove-leftovers", new Dictionary<string, string>
        {
            ["Folders"] = "$envUnknownFolder\\Contoso",
        }));

        var issues = ProjectValidator.Validate(project, checkGeneratedScript: true);
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("powershell", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("IntuneManagementExtension", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(issues, i => i.Message.Contains("Docker Desktop", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("wildcards", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Step == badRegex && i.Message.Contains("regular expression", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(issues, i => i.Step == badRegex && i.Message.Contains("valid MSI product code", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Warning && i.Step == badRegex && i.Message.Contains("FilterScript", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Warning && i.Step == unsupported && i.Message.Contains("skipped", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Warning && i.Message.Contains("left out", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Warning && i.Message.Contains("Intune check-in", StringComparison.OrdinalIgnoreCase));

        // Exceeding Intune's 200 KB script size limit surfaces an error.
        var huge = ProjectFactory.CreateForRemoval("Packaging team", "Contoso");
        huge.App.Name = "Agent";
        huge.App.Vendor = "Contoso";
        huge.Uninstall.Main.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "Contoso Agent" }));
        huge.Uninstall.Post.Add(StepCatalog.Create("remove-leftovers", new Dictionary<string, string>
        {
            ["Folders"] = string.Join('\n', Enumerable.Range(0, 3500).Select(i => $@"C:\ProgramData\Contoso\VeryLongCleanupFolderNameNumber_{i:D5}\Subfolder")),
        }));
        var sizeIssues = ProjectValidator.Validate(huge, checkGeneratedScript: true);
        Assert.Contains(sizeIssues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("200 KB", StringComparison.Ordinal));
    }

    [Fact]
    public void ProjectValidatorRoutesExtensionsAndUsesUpdatedAreasCopyAndContracts()
    {
        var work = TestPaths.NewTempDirectory();
        var centralRoot = Path.Combine(work, "Central");
        var localExt = CreateExtensionFolder(work, "PSAppDeployToolkit.Dup", "function Invoke-ADTDup {}");
        CreateExtensionFolder(centralRoot, "PSAppDeployToolkit.Dup", "function Invoke-ADTDup {}");

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.App.Vendor = string.Empty;
        project.App.Version = string.Empty;
        project.App.SuccessExitCodes = "0, abc";
        project.App.RequireAdmin = true;
        project.Intune.InstallExperience = "user";
        project.Toolkit.Extensions.Add("PSAppDeployToolkit.Missing");
        project.Toolkit.Extensions.Add("PSAppDeployToolkit.Dup");
        project.Toolkit.Extensions.Add(localExt);

        var onDiskIssues = ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: false, extensionLibraryRoot: centralRoot);

        var missingExt = Assert.Single(onDiskIssues, i => i.Message.Contains("PSAppDeployToolkit.Missing", StringComparison.Ordinal));
        Assert.Equal(IssueSeverity.Error, missingExt.Severity);
        Assert.Equal(IssueArea.Application, missingExt.Area);
        Assert.Equal("Extensions", missingExt.Target);
        Assert.Contains("Overview → Extensions", missingExt.Message);

        var dupExt = Assert.Single(onDiskIssues, i => i.Message.Contains("PSAppDeployToolkit.Dup", StringComparison.Ordinal));
        Assert.Equal(IssueSeverity.Error, dupExt.Severity);
        Assert.Equal(IssueArea.Application, dupExt.Area);
        Assert.Equal("Extensions", dupExt.Target);

        // Duplicate extension detection also works when checkFilesOnDisk is false.
        var offDiskIssues = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false, extensionLibraryRoot: centralRoot);
        Assert.Contains(offDiskIssues, i => i.Area == IssueArea.Application && Equals(i.Target, "Extensions") && i.Message.Contains("PSAppDeployToolkit.Dup", StringComparison.Ordinal));

        // RequireAdmin mismatch emits under IssueArea.Application with "App details" copy; SuccessExitCodes uses "App details".
        var adminWarn = Assert.Single(onDiskIssues, i => i.Message.Contains("administrator rights", StringComparison.Ordinal));
        Assert.Equal(IssueSeverity.Warning, adminWarn.Severity);
        Assert.Equal(IssueArea.Application, adminWarn.Area);
        Assert.Contains("App details", adminWarn.Message);

        var exitCodeErr = Assert.Single(onDiskIssues, i => i.Message.Contains("success exit codes", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("App details", exitCodeErr.Message);

        // Missing publisher & version warnings keep Target == null so OverviewPageViewModel can filter them.
        var vendorWarn = Assert.Single(onDiskIssues, i => i.Message.Contains("publisher", StringComparison.OrdinalIgnoreCase));
        var versionWarn = Assert.Single(onDiskIssues, i => i.Message.Contains("version", StringComparison.OrdinalIgnoreCase));
        Assert.Null(vendorWarn.Target);
        Assert.Null(versionWarn.Target);
    }

    // -------------------------------------------------------------------------
    // P2-19, P2-20 & #7: ToolkitLibrary extraction/junctions & PackageBuilder guards/icons/compat
    // -------------------------------------------------------------------------

    [Fact]
    public void ToolkitLibraryExtractArchiveSkipsRootEntriesAndHandlesSevenZipTraversalCorruptionAndLinks()
    {
        var work = TestPaths.NewTempDirectory();

        // 1. Zip archive with explicit "." and "./" root entries imports cleanly.
        var zipPath = Path.Combine(work, "with-root.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            zip.CreateEntry(".");
            zip.CreateEntry("./");
            var exe = zip.CreateEntry("Invoke-AppDeployToolkit.exe");
            using (var s = exe.Open())
            {
                s.Write([0x4D, 0x5A], 0, 2);
            }

            var psd1 = zip.CreateEntry("PSAppDeployToolkit/PSAppDeployToolkit.psd1");
            using (var w = new StreamWriter(psd1.Open(), Encoding.UTF8))
            {
                w.Write("@{ ModuleVersion = '4.1.8' }");
            }
        }

        var library = new ToolkitLibrary(Path.Combine(work, "Lib"));
        var imported = library.Import(zipPath);
        Assert.Equal("4.1.8", imported.Version);

        // 2. Corrupt .7z throws InvalidDataException.
        var corrupt7z = Path.Combine(work, "corrupt.7z");
        File.WriteAllBytes(corrupt7z, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04, 0xFF, 0xFF]);
        Assert.Throws<InvalidDataException>(() => library.Import(corrupt7z));

        // 3. .7z with path traversal entry (../evil.txt) throws InvalidDataException and does not write outside destination.
        var traversal7z = Path.Combine(work, "traversal.7z");
        File.WriteAllBytes(traversal7z, CreateUncompressedSevenZip(("../evil.txt", "boom"u8.ToArray(), null)));
        var traversalDest = Path.Combine(work, "TraversalDest");
        Directory.CreateDirectory(traversalDest);
        Assert.Throws<InvalidDataException>(() => ToolkitLibrary.ExtractArchive(traversal7z, traversalDest));
        Assert.False(File.Exists(Path.Combine(work, "evil.txt")));

        // 4. .7z with "." root entry and POSIX / Windows symlink entries skips links and root entry, extracting normal files.
        var mixed7z = Path.Combine(work, "mixed.7z");
        const uint posixSymlinkWinAttr = 0xA1FF8000u;
        const uint windowsReparsePointAttr = 0x0420u;
        File.WriteAllBytes(mixed7z, CreateUncompressedSevenZip(
            (".", [], 0x10u),
            ("good.txt", "ok"u8.ToArray(), 0x20u),
            ("posix-link", "../target.txt"u8.ToArray(), posixSymlinkWinAttr),
            ("win-reparse", "../target.txt"u8.ToArray(), windowsReparsePointAttr)));

        using (var probe = SevenZipArchive.Open(mixed7z))
        {
            Assert.Equal(unchecked((int)posixSymlinkWinAttr), Assert.Single(probe.Entries, e => e.Key == "posix-link").ExtendedAttrib);
            Assert.Equal(unchecked((int)windowsReparsePointAttr), Assert.Single(probe.Entries, e => e.Key == "win-reparse").Attrib);
        }

        var mixedDest = Path.Combine(work, "MixedDest");
        Directory.CreateDirectory(mixedDest);
        ToolkitLibrary.ExtractArchive(mixed7z, mixedDest);
        Assert.Equal("ok", File.ReadAllText(Path.Combine(mixedDest, "good.txt")));
        Assert.False(File.Exists(Path.Combine(mixedDest, "posix-link")));
        Assert.False(File.Exists(Path.Combine(mixedDest, "win-reparse")));
    }

    [Fact]
    public void ToolkitLibraryCopyDirectorySkipsDirectoryJunctions()
    {
        var work = TestPaths.NewTempDirectory();
        var src = Directory.CreateDirectory(Path.Combine(work, "Src")).FullName;
        var secret = Directory.CreateDirectory(Path.Combine(work, "OutsideSecret")).FullName;
        var dst = Path.Combine(work, "Dst");

        File.WriteAllText(Path.Combine(src, "normal.txt"), "safe");
        File.WriteAllText(Path.Combine(secret, "secret.txt"), "do-not-copy");

        var junction = Path.Combine(src, "LinkedDir");
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{secret}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(10_000);
        Assert.Equal(0, proc.ExitCode);
        Assert.True((File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0);

        try
        {
            ToolkitLibrary.CopyDirectory(src, dst);

            Assert.Equal("safe", File.ReadAllText(Path.Combine(dst, "normal.txt")));
            Assert.False(Directory.Exists(Path.Combine(dst, "LinkedDir")));
            Assert.False(File.Exists(Path.Combine(dst, "LinkedDir", "secret.txt")));
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction, recursive: false);
            }
        }
    }

    [Fact]
    public async Task PackageBuilderRejectsDuplicateExtensionsAndDuplicateFileTargets()
    {
        var work = TestPaths.NewTempDirectory();
        var toolkit = TestPaths.CreateToolkit();
        var centralRoot = Path.Combine(work, "Central");
        var localExt = CreateExtensionFolder(work, "PSAppDeployToolkit.Dup", "function Invoke-ADTDup {}");
        CreateExtensionFolder(centralRoot, "PSAppDeployToolkit.Dup", "function Invoke-ADTDup {}");

        var dupExtProject = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        dupExtProject.Toolkit.Extensions.Add("PSAppDeployToolkit.Dup");
        dupExtProject.Toolkit.Extensions.Add(localExt);

        var extErr = await Assert.ThrowsAsync<InvalidOperationException>(() => PackageBuilder.BuildAsync(dupExtProject, new BuildOptions
        {
            ToolkitPath = toolkit,
            OutputPath = Path.Combine(work, "OutExt"),
            ExtensionLibraryRoot = centralRoot,
        }));
        Assert.Contains("PSAppDeployToolkit.Dup", extErr.Message);

        var dupFileProject = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        var fileA = Path.Combine(Directory.CreateDirectory(Path.Combine(work, "DirA")).FullName, "same.txt");
        var fileB = Path.Combine(Directory.CreateDirectory(Path.Combine(work, "DirB")).FullName, "same.txt");
        File.WriteAllText(fileA, "a");
        File.WriteAllText(fileB, "b");
        dupFileProject.Files.Add(new PackageFile { SourcePath = fileA, Folder = PackageFolder.SupportFiles });
        dupFileProject.Files.Add(new PackageFile { SourcePath = fileB, Folder = PackageFolder.SupportFiles });

        var fileErr = await Assert.ThrowsAsync<InvalidOperationException>(() => PackageBuilder.BuildAsync(dupFileProject, new BuildOptions
        {
            ToolkitPath = toolkit,
            OutputPath = Path.Combine(work, "OutFile"),
        }));
        Assert.Contains("same.txt", fileErr.Message);
    }

    [Fact]
    public async Task PackageBuilderBundlesDarkIconAndTaskbarIconFromProjectAndDefaults()
    {
        var work = TestPaths.NewTempDirectory();
        var toolkit = TestPaths.CreateToolkit();

        // Add the 4.2 TaskbarIcon key to config.psd1 so OptionalConfigPatches can patch it cleanly.
        var configPath = Path.Combine(toolkit, "Config", "config.psd1");
        var configText = File.ReadAllText(configPath);
        File.WriteAllText(configPath, configText.Replace(@"LogoDark = '..\Assets\AppIcon.png'", "LogoDark = '..\\Assets\\AppIcon.png'\r\n        TaskbarIcon = '..\\Assets\\AppIcon.png'"));

        var lightIcon = Path.Combine(work, "light.png");
        var darkIcon = Path.Combine(work, "dark.png");
        var taskbarIcon = Path.Combine(work, "tray.ico");
        File.WriteAllBytes(lightIcon, [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllBytes(darkIcon, [0x89, 0x50, 0x4E, 0x47, 0x01]);
        File.WriteAllBytes(taskbarIcon, [0x00, 0x00, 0x01, 0x00]);

        // Project-specific icons.
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        project.App.IconPath = lightIcon;
        project.App.DarkIconPath = darkIcon;
        project.App.TaskbarIconPath = taskbarIcon;

        var res1 = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = toolkit,
            OutputPath = Path.Combine(work, "Out1"),
        });

        Assert.True(File.Exists(Path.Combine(res1.PackagePath, "Assets", "Logo.png")));
        Assert.True(File.Exists(Path.Combine(res1.PackagePath, "Assets", "LogoDark.png")));
        Assert.True(File.Exists(Path.Combine(res1.PackagePath, "Assets", "TaskbarIcon.ico")));
        var cfg1 = Psd1Reader.Read(File.ReadAllText(Path.Combine(res1.PackagePath, "Config", "config.psd1")));
        Assert.Equal(@"..\Assets\Logo.png", Psd1Reader.GetString(cfg1, "Assets.Logo"));
        Assert.Equal(@"..\Assets\LogoDark.png", Psd1Reader.GetString(cfg1, "Assets.LogoDark"));
        Assert.Equal(@"..\Assets\TaskbarIcon.ico", Psd1Reader.GetString(cfg1, "Assets.TaskbarIcon"));

        // Default Settings icons when project leaves icon paths blank.
        var defaultProject = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        var res2 = await PackageBuilder.BuildAsync(defaultProject, new BuildOptions
        {
            ToolkitPath = toolkit,
            OutputPath = Path.Combine(work, "Out2"),
            DefaultLogoPath = lightIcon,
            DefaultDarkLogoPath = darkIcon,
            DefaultTaskbarIconPath = taskbarIcon,
        });

        Assert.True(File.Exists(Path.Combine(res2.PackagePath, "Assets", "LogoDark.png")));
        Assert.True(File.Exists(Path.Combine(res2.PackagePath, "Assets", "TaskbarIcon.ico")));
        var cfg2 = Psd1Reader.Read(File.ReadAllText(Path.Combine(res2.PackagePath, "Config", "config.psd1")));
        Assert.Equal(@"..\Assets\LogoDark.png", Psd1Reader.GetString(cfg2, "Assets.LogoDark"));
        Assert.Equal(@"..\Assets\TaskbarIcon.ico", Psd1Reader.GetString(cfg2, "Assets.TaskbarIcon"));
    }

    [Fact]
    public async Task PackageBuilderCheckToolkitCompatibilityWarnsFor42FeaturesOn41Toolkit()
    {
        var toolkit = CreateToolkitWithModule("4.1.8");
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        project.Experience.RestartPrompt.Enabled = true;
        project.Experience.RestartPrompt.AllowCancel = true;

        var step42 = StepCatalog.Create("add-font", new Dictionary<string, string> { ["Path"] = @"Files\Contoso.ttf" });
        project.Install.Post.Add(step42);

        var result = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = toolkit,
            OutputPath = Path.Combine(TestPaths.NewTempDirectory(), "Output"),
        });

        Assert.Contains(result.Warnings, w => w.Contains("4.1.8", StringComparison.Ordinal) && w.Contains("restart prompt", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Warnings, w => w.Contains("4.1.8", StringComparison.Ordinal) && w.Contains("4.2", StringComparison.Ordinal));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string CreateToolkitWithModule(string version)
    {
        var dir = TestPaths.CreateToolkit();
        var mod = Path.Combine(dir, "PSAppDeployToolkit");
        File.WriteAllText(Path.Combine(mod, "PSAppDeployToolkit.psd1"), $$"""
            @{
                RootModule = 'PSAppDeployToolkit.psm1'
                ModuleVersion = '{{version}}'
                FunctionsToExport = @(
                    'Show-ADTInstallationWelcome'
                    'Show-ADTInstallationRestartPrompt'
                    'Start-ADTMsiProcess'
                )
            }
            """);
        File.WriteAllText(Path.Combine(mod, "PSAppDeployToolkit.psm1"), """
            function Show-ADTInstallationWelcome
            {
                [CmdletBinding()]
                param
                (
                    [object[]]$CloseProcesses,
                    [switch]$Silent,
                    [switch]$AllowDefer,
                    [switch]$AllowDeferCloseProcesses,
                    [int]$DeferTimes,
                    [double]$DeferDays,
                    [string]$DeferDeadline,
                    [switch]$CheckDiskSpace,
                    [switch]$PersistPrompt
                )
            }

            function Show-ADTInstallationRestartPrompt
            {
                [CmdletBinding()]
                param
                (
                    [uint32]$CountdownSeconds,
                    [uint32]$CountdownNoHideSeconds,
                    [switch]$NoCountdown,
                    [switch]$SilentRestart
                )
            }

            function Start-ADTMsiProcess
            {
                [CmdletBinding()]
                param
                (
                    [string]$Action,
                    [string]$FilePath,
                    [string]$ProductCode,
                    [string]$ArgumentList,
                    [string]$AdditionalArgumentList
                )
            }
            """);
        return dir;
    }

    private static string CreateExtensionFolder(string parent, string name, string psm1Content, string? description = null)
    {
        var dir = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
        File.WriteAllText(Path.Combine(dir, name + ".psm1"), psm1Content);
        if (description is not null)
        {
            File.WriteAllText(Path.Combine(dir, name + ".psd1"), $$"""
                @{
                    RootModule = '{{name}}.psm1'
                    ModuleVersion = '1.0.0'
                    Description = '{{description}}'
                }
                """);
        }

        return dir;
    }

    /// <summary>Builds a valid minimal uncompressed (Copy coder) .7z archive in memory.</summary>
    private static byte[] CreateUncompressedSevenZip(params (string Name, byte[] Content, uint? WinAttributes)[] entries)
    {
        using var packed = new MemoryStream();
        var nonEmptySizes = new List<ulong>();
        foreach (var (_, content, _) in entries)
        {
            if (content.Length > 0)
            {
                packed.Write(content, 0, content.Length);
                nonEmptySizes.Add((ulong)content.Length);
            }
        }

        var packedBytes = packed.ToArray();
        using var header = new MemoryStream();
        header.WriteByte(0x01); // kHeader

        if (nonEmptySizes.Count > 0)
        {
            header.WriteByte(0x04); // kMainStreamsInfo

            header.WriteByte(0x06); // kPackInfo
            WriteSevenZipVarInt(header, 0); // PackPos
            WriteSevenZipVarInt(header, 1); // NumPackStreams
            header.WriteByte(0x09); // kSize
            WriteSevenZipVarInt(header, (ulong)packedBytes.Length);
            header.WriteByte(0x00); // kEnd PackInfo

            header.WriteByte(0x07); // kUnPackInfo
            header.WriteByte(0x0B); // kFolder
            WriteSevenZipVarInt(header, 1); // NumFolders
            header.WriteByte(0x00); // External = 0
            WriteSevenZipVarInt(header, 1); // NumCoders
            header.WriteByte(0x01); // CodecIdSize=1, simple coder
            header.WriteByte(0x00); // Copy codec (0x00)
            header.WriteByte(0x0C); // kCodersUnPackSize
            WriteSevenZipVarInt(header, (ulong)packedBytes.Length);
            header.WriteByte(0x00); // kEnd UnPackInfo

            header.WriteByte(0x08); // kSubStreamsInfo
            header.WriteByte(0x0D); // kNumUnPackStream
            WriteSevenZipVarInt(header, (ulong)nonEmptySizes.Count);
            if (nonEmptySizes.Count > 1)
            {
                header.WriteByte(0x09); // kSize
                for (var i = 0; i < nonEmptySizes.Count - 1; i++)
                {
                    WriteSevenZipVarInt(header, nonEmptySizes[i]);
                }
            }

            header.WriteByte(0x00); // kEnd SubStreamsInfo

            header.WriteByte(0x00); // kEnd MainStreamsInfo
        }

        header.WriteByte(0x05); // kFilesInfo
        WriteSevenZipVarInt(header, (ulong)entries.Length);

        var hasEmpty = entries.Any(e => e.Content.Length == 0);
        if (hasEmpty)
        {
            var bitset = new byte[(entries.Length + 7) / 8];
            for (var i = 0; i < entries.Length; i++)
            {
                if (entries[i].Content.Length == 0)
                {
                    bitset[i / 8] |= (byte)(0x80 >> (i % 8));
                }
            }

            header.WriteByte(0x0E); // kEmptyStream
            WriteSevenZipVarInt(header, (ulong)bitset.Length);
            header.Write(bitset, 0, bitset.Length);
        }

        // kName (0x11)
        using (var names = new MemoryStream())
        {
            names.WriteByte(0x00); // External = 0
            foreach (var (name, _, _) in entries)
            {
                var utf16 = Encoding.Unicode.GetBytes(name + "\0");
                names.Write(utf16, 0, utf16.Length);
            }

            var nameBytes = names.ToArray();
            header.WriteByte(0x11);
            WriteSevenZipVarInt(header, (ulong)nameBytes.Length);
            header.Write(nameBytes, 0, nameBytes.Length);
        }

        if (entries.Any(e => e.WinAttributes.HasValue))
        {
            using var attrs = new MemoryStream();
            attrs.WriteByte(0x01); // AllAreDefined = 1
            attrs.WriteByte(0x00); // External = 0
            foreach (var (_, _, attr) in entries)
            {
                var le = BitConverter.GetBytes(attr ?? 0u);
                attrs.Write(le, 0, 4);
            }

            var attrBytes = attrs.ToArray();
            header.WriteByte(0x15); // kWinAttributes
            WriteSevenZipVarInt(header, (ulong)attrBytes.Length);
            header.Write(attrBytes, 0, attrBytes.Length);
        }

        header.WriteByte(0x00); // kEnd FilesInfo
        header.WriteByte(0x00); // kEnd Header

        var headerBytes = header.ToArray();
        var headerCrc = Crc32(headerBytes);

        using var startHeader = new MemoryStream(20);
        startHeader.Write(BitConverter.GetBytes((ulong)packedBytes.Length));
        startHeader.Write(BitConverter.GetBytes((ulong)headerBytes.Length));
        startHeader.Write(BitConverter.GetBytes(headerCrc));
        var startHeaderBytes = startHeader.ToArray();
        var startHeaderCrc = Crc32(startHeaderBytes);

        using var archive = new MemoryStream();
        archive.Write([0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04]);
        archive.Write(BitConverter.GetBytes(startHeaderCrc));
        archive.Write(startHeaderBytes);
        archive.Write(packedBytes);
        archive.Write(headerBytes);
        return archive.ToArray();
    }

    private static void WriteSevenZipVarInt(Stream stream, ulong value)
    {
        if (value < 0x80)
        {
            stream.WriteByte((byte)value);
            return;
        }

        var extra = 1;
        while (extra < 8 && value >= (1UL << (7 * (extra + 1))))
        {
            extra++;
        }

        var mask = (byte)(0xFF << (8 - extra));
        var first = extra == 8 ? (byte)0xFF : (byte)(mask | (value >> (8 * extra)));
        stream.WriteByte(first);
        for (var i = 0; i < extra; i++)
        {
            stream.WriteByte((byte)((value >> (8 * i)) & 0xFF));
        }
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
