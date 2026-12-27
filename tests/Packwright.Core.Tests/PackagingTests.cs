using System.IO.Compression;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class PackagingTests
{
    [Fact]
    public void ToolkitTemplateIsRecognised()
    {
        var toolkit = ToolkitLibrary.Inspect(TestPaths.CreateToolkit());

        Assert.NotNull(toolkit);
        Assert.Equal("4.1.8", toolkit!.Version);
        Assert.False(toolkit.IsPrerelease);
    }

    [Fact]
    public void ToolkitLibraryImportsAZip()
    {
        var source = TestPaths.CreateToolkit();
        var zipFolder = TestPaths.NewTempDirectory();
        var zip = Path.Combine(zipFolder, "PSAppDeployToolkit_Template_v4.zip");
        ZipFile.CreateFromDirectory(source, zip);

        var library = new ToolkitLibrary(TestPaths.NewTempDirectory());
        var imported = library.Import(zip);

        Assert.Equal("4.1.8", imported.Version);
        Assert.Equal(imported.Path, Assert.Single(library.List()).Path);
    }

    [Fact]
    public async Task ProjectLoadedFromDiskBuilds()
    {
        var folder = TestPaths.NewTempDirectory();
        var msi = Path.Combine(folder, Path.GetFileName(TestPaths.Msi));
        File.Copy(TestPaths.Msi, msi);
        var project = ProjectFactory.CreateFromInstaller(msi, "Packaging team", "Contoso IT");
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "contosoagent", Description = "Contoso Agent" });
        project.Experience.InstallWelcome.DeferDeadline = new DateTime(2027, 1, 31, 18, 0, 0);
        var path = Path.Combine(folder, "Contoso Agent.pwproj");
        ProjectSerializer.Save(project, path);
        var loaded = ProjectSerializer.Load(path);

        var result = await PackageBuilder.BuildAsync(loaded, new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = Path.Combine(folder, "Output") });

        Assert.True(File.Exists(result.IntuneWinFile));
        Assert.True(File.Exists(Path.Combine(result.IntunePath, "IntuneApp.json")));
    }

    [Fact]
    public async Task BuildGuidesReflectTheSelectedRequirementsAndPublishingPermissions()
    {
        using var output = TestPaths.Temp();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Intune.ScopeTags = "Sales";
        project.Detection.Requirements.MinimumMemoryMB = 4096;
        var build = await PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = output });

        var app = File.ReadAllText(Path.Combine(build.IntunePath, "README.txt"));
        Assert.Contains("Memory: 4096 MB", app);
        Assert.DoesNotContain("Free disk space:", app);
        Assert.Contains(IntuneArtifacts.WindowsBuildScriptName, app);
        Assert.Contains($"{IntuneArtifacts.AppPermission}, {IntuneArtifacts.ScopeTagPermission}", app);

        var removal = File.ReadAllText(Path.Combine(build.RemediationPath, RemovalRemediation.ReadmeFile));
        Assert.Contains($"{RemovalRemediation.Permission}, {IntuneArtifacts.ScopeTagPermission}", removal);
        Assert.DoesNotContain("MSIX packages pending removal", removal);
    }

    [Fact]
    public async Task MissingSourceStopsTheBuildBeforeReplacingAnExistingPackage()
    {
        var output = TestPaths.NewTempDirectory();
        var previous = Directory.CreateDirectory(Path.Combine(output, "Package")).FullName;
        var existing = Path.Combine(previous, "previous.txt");
        File.WriteAllText(existing, "original");
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var missing = Path.Combine(output, "missing.json");
        project.Files.Add(new PackageFile { SourcePath = missing, Folder = PackageFolder.SupportFiles });

        var error = await Assert.ThrowsAsync<FileNotFoundException>(() => PackageBuilder.BuildAsync(project,
            new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = output }));

        Assert.Equal(missing, error.FileName);
        Assert.Equal("original", File.ReadAllText(existing));
    }

    [Fact]
    public async Task AnOpenSandboxStopsTheBuildBeforeItPreparesAnything()
    {
        using var output = TestPaths.Temp();
        var package = Directory.CreateDirectory(Path.Combine(output, "Package")).FullName;
        File.WriteAllText(Path.Combine(package, "previous.txt"), "original");
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var options = new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = output };
        var log = new List<string>();

        using (TestPaths.HoldOpen(package))
        {
            Assert.True(PackageInUseException.IsInUse(output));
            var error = await Assert.ThrowsAsync<PackageInUseException>(() => PackageBuilder.BuildAsync(project, options, new SyncProgress<string>(log.Add)));
            Assert.Equal("Windows Sandbox or another program is using the Package folder. Close it and build again.", error.Message);
        }

        Assert.Empty(log);
        Assert.Equal("original", File.ReadAllText(Path.Combine(package, "previous.txt")));
        Assert.Equal([package], Directory.GetFileSystemEntries(output));

        Assert.False(PackageInUseException.IsInUse(output));
        await PackageBuilder.BuildAsync(project, options);
        Assert.False(File.Exists(Path.Combine(package, "previous.txt")));
    }

    [Fact]
    public async Task ASandboxOpenedDuringTheBuildKeepsThePreviousPackage()
    {
        using var output = TestPaths.Temp();
        var package = Directory.CreateDirectory(Path.Combine(output, "Package")).FullName;
        File.WriteAllText(Path.Combine(package, "previous.txt"), "original");
        SafeFileHandle? open = null;
        var progress = new SyncProgress<string>(line => open ??= line.StartsWith("Wrote Windows Sandbox", StringComparison.Ordinal) ? TestPaths.HoldOpen(package) : null);

        try
        {
            await Assert.ThrowsAsync<PackageInUseException>(() => PackageBuilder.BuildAsync(ProjectFactory.CreateFromInstaller(TestPaths.Msi),
                new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = output }, progress));
            Assert.NotNull(open);
        }
        finally
        {
            open?.Dispose();
        }

        Assert.Equal("original", File.ReadAllText(Path.Combine(package, "previous.txt")));
        Assert.Equal([package], Directory.GetFileSystemEntries(output));
    }

    [Fact]
    public void AnOutputWithoutAPackageIsNotInUse()
    {
        using var output = TestPaths.Temp();

        Assert.False(PackageInUseException.IsInUse(output));
        Assert.False(PackageInUseException.IsInUse(Path.Combine(output, "Missing")));
    }

    [Fact]
    public async Task RebuildingNeverDeletesAnInstallerLocatedInsideThePreviousPackage()
    {
        var output = TestPaths.NewTempDirectory();
        var files = Directory.CreateDirectory(Path.Combine(output, "Package", "Files"));
        var installer = Path.Combine(files.FullName, Path.GetFileName(TestPaths.Msi));
        File.Copy(TestPaths.Msi, installer);
        var project = ProjectFactory.CreateFromInstaller(installer);

        await Assert.ThrowsAsync<InvalidOperationException>(() => PackageBuilder.BuildAsync(project,
            new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = output }));

        Assert.True(File.Exists(installer));
    }

    [Fact]
    public void LocatingAnInstallerRejectsADifferentNameOrVersion()
    {
        var file = ProjectFactory.CreateFromInstaller(TestPaths.Msi).Files[0];
        var dir = TestPaths.NewTempDirectory();
        var copy = Path.Combine(dir, file.FileName);
        File.Copy(TestPaths.Msi, copy);
        var renamed = Path.Combine(dir, "different.msi");
        File.Copy(TestPaths.Msi, renamed);

        Assert.Null(ProjectValidator.CheckRelocation(file, copy));
        Assert.NotNull(ProjectValidator.CheckRelocation(file, renamed));
        file.Analysis!.ProductVersion = "1.0.0";
        Assert.NotNull(ProjectValidator.CheckRelocation(file, copy));
    }

    [Fact]
    public void LocatingAFolderRequiresAFolderWithTheOriginalName()
    {
        var dir = TestPaths.NewTempDirectory();
        var file = new PackageFile { SourcePath = "Data", IsDirectory = true };
        var matching = Directory.CreateDirectory(Path.Combine(dir, "Data")).FullName;
        var wrongKind = Path.Combine(TestPaths.NewTempDirectory(), "Data");
        File.WriteAllText(wrongKind, "file");

        Assert.Null(ProjectValidator.CheckRelocation(file, matching + Path.DirectorySeparatorChar));
        Assert.NotNull(ProjectValidator.CheckRelocation(file, dir));
        Assert.NotNull(ProjectValidator.CheckRelocation(file, wrongKind));
    }

    [Fact]
    public void ProjectsSavedWithRemovedSettingsStillOpen()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        var node = System.Text.Json.Nodes.JsonNode.Parse(ProjectSerializer.Serialize(project))!.AsObject();
        node["signing"] = new System.Text.Json.Nodes.JsonObject { ["enabled"] = false, ["certificateThumbprint"] = "", ["timestampServer"] = "http://timestamp.digicert.com" };
        node["toolkit"]!["templatePath"] = "";
        node["status"]!["published"] = "2026-12-01T10:00:00Z";
        node["status"]!["publishedFingerprint"] = "old";
        node["intune"]!["displayName"] = "Legacy name";
        node["intune"]!["publisher"] = "Legacy publisher";
        node["intune"]!["description"] = "Legacy description";
        node["intune"]!["iconPath"] = "";
        node["toolkit"]!["logoPath"] = "";
        node["toolkit"]!["logoDarkPath"] = "";

        var loaded = ProjectSerializer.Deserialize(node.ToJsonString());

        Assert.Equal(project.App.Name, loaded.App.Name);
        Assert.Equal(project.Toolkit.Version, loaded.Toolkit.Version);
        Assert.DoesNotContain("published", ProjectSerializer.Serialize(loaded));
        Assert.DoesNotContain("logoPath", ProjectSerializer.Serialize(loaded));
        Assert.DoesNotContain("logoDarkPath", ProjectSerializer.Serialize(loaded));
        Assert.Equal(string.Empty, loaded.App.IconPath);
        Assert.Equal(Generation.IntuneArtifacts.DisplayName(project), Generation.IntuneArtifacts.DisplayName(loaded));
        Assert.Equal(Generation.IntuneArtifacts.Publisher(project), Generation.IntuneArtifacts.Publisher(loaded));
        Assert.Equal(Generation.IntuneArtifacts.Description(project), Generation.IntuneArtifacts.Description(loaded));
        Assert.Equal(Generation.ScriptGenerator.Generate(project), Generation.ScriptGenerator.Generate(loaded));
    }

    [Fact]
    public void PublishingChoicesAndHistoryKeepTheBuildCurrentAndOlderProjectsOpenWithTheDefaults()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        var fingerprint = ProjectFingerprint.Compute(project);
        var current = Guid.NewGuid();
        var earlier = Guid.NewGuid();
        project.Status.LastBuildId = current;
        project.Publishing.UninstallPrevious = true;
        project.Publishing.CopyAssignments = true;
        project.Publishing.History.Add(new PublishedApp { TenantId = "tenant-1", AppId = "a-1", BuildId = earlier, PublishedAt = new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero) });
        project.Publishing.History.Add(new PublishedApp { TenantId = "tenant-1", AppId = "a-2", BuildId = earlier, PublishedAt = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), DisplayName = "Contoso Agent", Version = "2.4.0" });
        project.Publishing.History.Add(new PublishedApp { TenantId = "tenant-2", AppId = "b-1", BuildId = earlier, PublishedAt = new DateTimeOffset(2026, 11, 15, 9, 0, 0, TimeSpan.Zero) });
        project.Publishing.History.Add(new PublishedApp { TenantId = "tenant-1", AppId = "a-3", BuildId = current, PublishedAt = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero) });

        Assert.Equal(fingerprint, ProjectFingerprint.Compute(project));
        Assert.Equal(["a-2", "b-1"], project.Publishing.PreviousVersions(current).Select(p => p.AppId));
        Assert.Equal("Contoso Agent 2.4.0", project.Publishing.PreviousVersions(current)[0].Title);
        Assert.Equal(
            [("SupersedeAppId", (string?)"a-2,b-1"), ("UninstallPreviousVersion", null), ("CopyAssignments", null)],
            IntunePublisher.Parameters(project));

        var loaded = ProjectSerializer.Deserialize(ProjectSerializer.Serialize(project));
        Assert.True(loaded.Publishing.UninstallPrevious);
        Assert.True(loaded.Publishing.CopyAssignments);
        Assert.Equal(["a-1", "a-2", "b-1", "a-3"], loaded.Publishing.History.Select(p => p.AppId));
        Assert.Equal(current, loaded.Publishing.History[3].BuildId);
        Assert.DoesNotContain("\"title\"", ProjectSerializer.Serialize(loaded));

        var node = System.Text.Json.Nodes.JsonNode.Parse(ProjectSerializer.Serialize(ProjectFactory.CreateFromInstaller(TestPaths.Msi)))!.AsObject();
        node.Remove("publishing");
        var older = ProjectSerializer.Deserialize(node.ToJsonString());
        Assert.True(older.Publishing.SupersedePrevious);
        Assert.False(older.Publishing.UninstallPrevious);
        Assert.False(older.Publishing.CopyAssignments);
        Assert.Empty(older.Publishing.History);
        Assert.Empty(IntunePublisher.Parameters(older));

        project.Publishing.SupersedePrevious = false;
        Assert.Empty(IntunePublisher.Parameters(project));
        Assert.Equal(".\\Publish-IntuneApp.ps1", IntunePublisher.CommandText(project));
    }

    [Fact]
    public void ProjectsSavedWith32BitSettingsOpenFor64BitWindows()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.File, Path = @"%ProgramFiles%\Contoso", Item = "agent.exe", Check32BitOn64System = true });
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.Registry, Path = @"HKEY_LOCAL_MACHINE\SOFTWARE\Contoso\Agent", Check32BitOn64System = true });
        var node = System.Text.Json.Nodes.JsonNode.Parse(ProjectSerializer.Serialize(project))!.AsObject();
        node["app"]!["architecture"] = "x86";
        node["detection"]!["requirements"]!["architecture"] = "x64x86";
        node["detection"]!["requirements"]!["minimumWindowsRelease"] = "W11_25H2";

        var loaded = ProjectSerializer.Deserialize(node.ToJsonString());

        Assert.Equal("x64", loaded.App.Architecture);
        Assert.Equal("x64", loaded.Detection.Requirements.Architecture);
        var file = loaded.Detection.Rules[0];
        Assert.Equal(@"%ProgramFiles(x86)%\Contoso", file.Path);
        Assert.False(file.Check32BitOn64System);
        var registry = loaded.Detection.Rules[1];
        Assert.Equal(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Contoso\Agent", registry.Path);
        Assert.False(registry.Check32BitOn64System);
        Assert.True(RegistryTarget.For(registry).Is32Bit);
        Assert.DoesNotContain("minimumWindowsRelease", ProjectSerializer.Serialize(loaded));
    }

    [Fact]
    public void ScriptDetailsHaveDefaultsAndValidImportedValuesSurvive()
    {
        var before = DateTime.Today;
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team");
        var after = DateTime.Today;
        Assert.Equal("Packaging team", project.App.ScriptAuthor);
        Assert.Equal("1.0.0", project.App.ScriptVersion);
        Assert.InRange(project.App.ScriptDate, before, after);
        project.App.ScriptVersion = "Version one";
        Assert.Contains("AppScriptVersion = '1.0.0'", Generation.ScriptGenerator.Generate(project));
        project.App.ScriptVersion = "2.3.4";
        Assert.Contains("AppScriptVersion = '2.3.4'", Generation.ScriptGenerator.Generate(project));
    }

    [Fact]
    public async Task BuildProducesPackageIntuneAndSandboxOutput()
    {
        var project = GeneratorTests.RichProject();
        project.Toolkit.CompanyName = "Contoso IT";
        project.Toolkit.FluentAccentColor = "#0F6CBD";
        project.Experience.WelcomeCustomMessage = "Save your work before continuing.";
        var output = TestPaths.NewTempDirectory();

        var result = await PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = output });

        var script = File.ReadAllText(Path.Combine(result.PackagePath, "Invoke-AppDeployToolkit.ps1"));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.True(File.Exists(Path.Combine(result.PackagePath, "Files", "ContosoAgent-2.4.1-x64.msi")));

        var config = Psd1Reader.Read(File.ReadAllText(Path.Combine(result.PackagePath, "Config", "config.psd1")));
        Assert.Equal("Contoso IT", Psd1Reader.GetString(config, "Toolkit.CompanyName"));
        var strings = Psd1Reader.Read(File.ReadAllText(Path.Combine(result.PackagePath, "Strings", "strings.psd1")));
        Assert.Equal("Save your work before continuing.", Psd1Reader.GetString(strings, "CloseAppsPrompt.CustomMessage"));

        Assert.NotNull(result.IntuneWinFile);
        Assert.True(File.Exists(result.IntuneWinFile));
        Assert.EndsWith(".intunewin", result.IntuneWinFile);
        using (var archive = ZipFile.OpenRead(result.IntuneWinFile!))
        {
            Assert.Contains(archive.Entries, e => e.FullName.EndsWith("Detection.xml", StringComparison.OrdinalIgnoreCase));
        }

        var publish = File.ReadAllText(Path.Combine(result.IntunePath, "Publish-IntuneApp.ps1"));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(publish));

        foreach (var wsb in Directory.GetFiles(result.SandboxPath, "*.wsb"))
        {
            var xml = XDocument.Load(wsb);
            Assert.Equal("Configuration", xml.Root!.Name.LocalName);
        }

        var runner = File.ReadAllText(Path.Combine(result.SandboxPath, "Run-Test.ps1"));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(runner));
    }

    [Fact]
    public void Psd1PatcherChangesOnlyTheNamedSettings()
    {
        var original = File.ReadAllText(Path.Combine(TestPaths.ToolkitTemplate, "Config", "config.psd1"));
        var patched = Psd1Patcher.Apply(original, new Dictionary<string, string>
        {
            ["Toolkit.CompanyName"] = "'Contoso IT'",
            ["UI.DialogStyle"] = "'Classic'",
            ["Toolkit.CompressLogs"] = "$true",
        }, out var notFound);

        Assert.Empty(notFound);
        var data = Psd1Reader.Read(patched);
        Assert.Equal("Contoso IT", Psd1Reader.GetString(data, "Toolkit.CompanyName"));
        Assert.Equal("Classic", Psd1Reader.GetString(data, "UI.DialogStyle"));
        Assert.Equal(true, Psd1Reader.GetBool(data, "Toolkit.CompressLogs"));
        Assert.Equal(original.Split('\n').Length, patched.Split('\n').Length);
    }

    [Fact]
    public void ProjectsSurviveSaveAndLoad()
    {
        var project = GeneratorTests.RichProject();
        var dir = TestPaths.NewTempDirectory();
        var path = Path.Combine(dir, "Contoso Agent" + ProjectSerializer.Extension);

        ProjectSerializer.Save(project, path);
        var loaded = ProjectSerializer.Load(path);

        Assert.Equal(project.App.DisplayTitle, loaded.App.DisplayTitle);
        Assert.Equal(project.AllSteps().Count(), loaded.AllSteps().Count());
        Assert.Equal(project.Files[0].SourcePath, loaded.Files[0].SourcePath);
        Assert.Equal(Generation.ScriptGenerator.Generate(project), Generation.ScriptGenerator.Generate(loaded));
        var conditional = loaded.Install.Post.Single(s => s.Type == "remove-file");
        Assert.Equal(ConditionKind.FileExists, conditional.Condition.Kind);
        Assert.True(conditional.ContinueOnError);
    }

    [Fact]
    public async Task BuildWritesCleanDialogSubtitlesAndConciseUniversalPromptsToStringsFiles()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.App.Vendor = "Citrix Systems";
        project.App.Name = "Citrix Workspace";
        project.App.Version = "26.10.0";
        project.Toolkit.CompanyName = string.Empty;

        var toolkit = TestPaths.CreateToolkit();
        var deDir = Directory.CreateDirectory(Path.Combine(toolkit, "Strings", "de")).FullName;
        File.WriteAllText(Path.Combine(deDir, "strings.psd1"), """
            @{
                ProgressPrompt = @{
                    Subtitle = @{
                        Install = '{Toolkit\CompanyName} - Installation der Anwendung'
                        Repair = '{Toolkit\CompanyName} - Reparatur der Anwendung'
                        Uninstall = '{Toolkit\CompanyName} - Deinstallation der Anwendung'
                    }
                }
            }
            """);

        var output = TestPaths.NewTempDirectory();
        var result = await PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = toolkit, OutputPath = output });
        Assert.Empty(result.Warnings);

        var script = File.ReadAllText(Path.Combine(result.PackagePath, "Invoke-AppDeployToolkit.ps1"));
        Assert.Contains("InstallTitle = 'Citrix Workspace'", script);
        Assert.Contains("InstallName = ''", script);

        var stringsText = File.ReadAllText(Path.Combine(result.PackagePath, "Strings", "strings.psd1"));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(stringsText));
        var strings = Psd1Reader.Read(stringsText);
        Assert.Equal("Version 26.10.0 · Installation", Psd1Reader.GetString(strings, "ProgressPrompt.Subtitle.Install"));
        Assert.Equal("Version 26.10.0 · Uninstall", Psd1Reader.GetString(strings, "ProgressPrompt.Subtitle.Uninstall"));
        Assert.Equal("Version 26.10.0 · Repair", Psd1Reader.GetString(strings, "ProgressPrompt.Subtitle.Repair"));
        Assert.Equal("Version 26.10.0 · Installation", Psd1Reader.GetString(strings, "CloseAppsPrompt.Fluent.Subtitle.Install"));
        Assert.Equal("Version 26.10.0 · Installation", Psd1Reader.GetString(strings, "InstallationPrompt.Subtitle.Install"));
        Assert.Equal("Version 26.10.0 · Installation", Psd1Reader.GetString(strings, "RestartPrompt.Subtitle.Install"));
        Assert.Equal("Version 26.10.0 · Installation", Psd1Reader.GetString(strings, "BlockExecutionText.Subtitle.Install"));
        Assert.Equal("Installing…", Psd1Reader.GetString(strings, "ProgressPrompt.Message.Install"));
        Assert.Equal("This window closes automatically when finished.", Psd1Reader.GetString(strings, "ProgressPrompt.MessageDetail.Install"));
        Assert.DoesNotContain("PSAppDeployToolkit", Psd1Reader.GetString(strings, "ProgressPrompt.Subtitle.Install"));

        var deText = File.ReadAllText(Path.Combine(result.PackagePath, "Strings", "de", "strings.psd1"));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(deText));
        var de = Psd1Reader.Read(deText);
        Assert.Equal("26.10.0 · Installation der Anwendung", Psd1Reader.GetString(de, "ProgressPrompt.Subtitle.Install"));

        // When an organisation is set, it stays in the subtitle via config.psd1 alongside the version.
        project.Toolkit.CompanyName = "Contoso IT";
        var withCompany = Psd1Patcher.StringsPatches(project);
        var patched = Psd1Patcher.Apply(File.ReadAllText(Path.Combine(TestPaths.ToolkitTemplate, "Strings", "strings.psd1")), withCompany, out var notFound);
        Assert.Empty(notFound);
        var data = Psd1Reader.Read(patched);
        Assert.Equal(@"{Toolkit\CompanyName} · Version 26.10.0 · Installation", Psd1Reader.GetString(data, "ProgressPrompt.Subtitle.Install"));
    }

    [Fact]
    public void LegacyProjectsMigrateIconPathsIntoApplication()
    {
        string WithLegacy(string appIcon, string intuneIcon, string toolkitLogo, string toolkitDark)
        {
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            project.App.IconPath = appIcon;
            var node = System.Text.Json.Nodes.JsonNode.Parse(ProjectSerializer.Serialize(project))!.AsObject();
            node["intune"]!["iconPath"] = intuneIcon;
            node["toolkit"]!["logoPath"] = toolkitLogo;
            node["toolkit"]!["logoDarkPath"] = toolkitDark;
            return node.ToJsonString();
        }

        Assert.Equal("portal.png", ProjectSerializer.Deserialize(WithLegacy("", "portal.png", "logo.png", "dark.png")).App.IconPath);
        Assert.Equal("logo.png", ProjectSerializer.Deserialize(WithLegacy("", "", "logo.png", "dark.png")).App.IconPath);
        Assert.Equal("dark.png", ProjectSerializer.Deserialize(WithLegacy("", "", "", "dark.png")).App.IconPath);
        Assert.Equal("current.png", ProjectSerializer.Deserialize(WithLegacy("current.png", "portal.png", "logo.png", "dark.png")).App.IconPath);

        var migrated = ProjectSerializer.Deserialize(WithLegacy("", "portal.png", "logo.png", "dark.png"));
        var savedJson = ProjectSerializer.Serialize(migrated);
        Assert.DoesNotContain("logoPath", savedJson);
        Assert.DoesNotContain("logoDarkPath", savedJson);
        var parsed = System.Text.Json.Nodes.JsonNode.Parse(savedJson)!.AsObject();
        Assert.Equal("portal.png", parsed["app"]!["iconPath"]!.GetValue<string>());
        Assert.Null(parsed["intune"]!["iconPath"]);
    }

    [Fact]
    public async Task SingleAppIconPopulatesToolkitLightDarkDialogsAndIntune()
    {
        var work = TestPaths.NewTempDirectory();
        var png = Path.Combine(work, "contoso.png");
        var jpg = Path.Combine(work, "contoso.jpg");
        var sampleBytes = File.ReadAllBytes(Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png"));
        File.WriteAllBytes(png, sampleBytes);
        File.WriteAllBytes(jpg, sampleBytes);

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.App.IconPath = png;

        var result = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = TestPaths.CreateToolkit(),
            OutputPath = Path.Combine(work, "OutputPng"),
        });

        Assert.Empty(result.Warnings);
        var stagedLogo = Path.Combine(result.PackagePath, "Assets", "Logo.png");
        var intuneIcon = Path.Combine(result.IntunePath, "Icon.png");
        Assert.True(File.Exists(stagedLogo));
        Assert.True(File.Exists(intuneIcon));
        Assert.Equal(sampleBytes, File.ReadAllBytes(stagedLogo));
        Assert.Equal(sampleBytes, File.ReadAllBytes(intuneIcon));

        var config = Psd1Reader.Read(File.ReadAllText(Path.Combine(result.PackagePath, "Config", "config.psd1")));
        Assert.Equal(@"..\Assets\Logo.png", Psd1Reader.GetString(config, "Assets.Logo"));
        Assert.Equal(@"..\Assets\Logo.png", Psd1Reader.GetString(config, "Assets.LogoDark"));

        var appJson = File.ReadAllText(Path.Combine(result.IntunePath, "IntuneApp.json"));
        Assert.Contains("\"iconFile\": \"Icon.png\"", appJson);
        var publish = File.ReadAllText(Path.Combine(result.IntunePath, "Publish-IntuneApp.ps1"));
        Assert.Contains("type = 'image/png'; value = Get-FileContent 'Icon.png'", publish);

        // JPG icons use image/jpeg in Intune and Logo.jpg for both light and dark toolkit dialogs.
        project.App.IconPath = jpg;
        var jpgResult = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = TestPaths.CreateToolkit(),
            OutputPath = Path.Combine(work, "OutputJpg"),
        });

        var jpgConfig = Psd1Reader.Read(File.ReadAllText(Path.Combine(jpgResult.PackagePath, "Config", "config.psd1")));
        Assert.Equal(@"..\Assets\Logo.jpg", Psd1Reader.GetString(jpgConfig, "Assets.Logo"));
        Assert.Equal(@"..\Assets\Logo.jpg", Psd1Reader.GetString(jpgConfig, "Assets.LogoDark"));
        Assert.True(File.Exists(Path.Combine(jpgResult.IntunePath, "Icon.jpg")));
        var jpgPublish = File.ReadAllText(Path.Combine(jpgResult.IntunePath, "Publish-IntuneApp.ps1"));
        Assert.Contains("type = 'image/jpeg'; value = Get-FileContent 'Icon.jpg'", jpgPublish);
    }

    [Fact]
    public void ProjectValidatorFlagsUnsupportedOrMissingAppIcon()
    {
        var work = TestPaths.NewTempDirectory();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var png = Path.Combine(work, "app.png");
        File.Copy(Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png"), png);

        project.App.IconPath = png;
        Assert.DoesNotContain(ProjectValidator.Validate(project), i => i.Area == IssueArea.Application && i.Message.Contains("icon", StringComparison.OrdinalIgnoreCase));

        project.App.IconPath = Path.Combine(work, "missing.png");
        var missing = Assert.Single(ProjectValidator.Validate(project), i => i.Area == IssueArea.Application && i.Message.Contains("missing.png"));
        Assert.Equal(IssueSeverity.Warning, missing.Severity);
        Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Message.Contains("missing.png"));

        project.App.IconPath = Path.Combine(work, "app.ico");
        var invalid = Assert.Single(ProjectValidator.Validate(project), i => i.Area == IssueArea.Application && i.Message.Contains("PNG or JPG"));
        Assert.Equal(IssueSeverity.Error, invalid.Severity);
    }

    [Fact]
    public void LegacyProjectsPreferSupportedIconFormatOverUnsupportedLegacyLogo()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var node = System.Text.Json.Nodes.JsonNode.Parse(ProjectSerializer.Serialize(project))!.AsObject();
        node["intune"]!["iconPath"] = "";
        node["toolkit"]!["logoPath"] = "legacy.ico";
        node["toolkit"]!["logoDarkPath"] = "dark.png";

        var migrated = ProjectSerializer.Deserialize(node.ToJsonString());
        Assert.Equal("dark.png", migrated.App.IconPath);
    }

    [Fact]
    public async Task WhitespaceAroundAppIconPathIsTrimmedAcrossValidationBuildAndReadme()
    {
        var work = TestPaths.NewTempDirectory();
        var jpg = Path.Combine(work, "contoso.jpg");
        File.Copy(Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png"), jpg);

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.App.IconPath = $"  {jpg}  ";

        Assert.Equal("image/jpeg", AppIcon.MimeType("Icon.jpg "));
        Assert.DoesNotContain(ProjectValidator.Validate(project), i => i.Area == IssueArea.Application && i.Message.Contains("icon", StringComparison.OrdinalIgnoreCase));

        var result = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = TestPaths.CreateToolkit(),
            OutputPath = Path.Combine(work, "Output"),
        });

        Assert.Empty(result.Warnings);
        var config = Psd1Reader.Read(File.ReadAllText(Path.Combine(result.PackagePath, "Config", "config.psd1")));
        Assert.Equal(@"..\Assets\Logo.jpg", Psd1Reader.GetString(config, "Assets.Logo"));
        Assert.Equal(@"..\Assets\Logo.jpg", Psd1Reader.GetString(config, "Assets.LogoDark"));
        var publish = File.ReadAllText(Path.Combine(result.IntunePath, "Publish-IntuneApp.ps1"));
        Assert.Contains("type = 'image/jpeg'; value = Get-FileContent 'Icon.jpg'", publish);
        var readme = File.ReadAllText(Path.Combine(result.IntunePath, "README.txt"));
        Assert.Contains("Install behaviour:", readme);
        Assert.Contains("Restart behaviour:", readme);
    }
}
