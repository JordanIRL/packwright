using System.IO.Compression;
using System.Xml.Linq;
using Packwright.Core.Import;
using Packwright.Core.Logs;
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
        Assert.Single(library.List());
        Assert.Equal(imported.Path, library.Latest()!.Path);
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

        var loaded = ProjectSerializer.Deserialize(node.ToJsonString());

        Assert.Equal(project.App.Name, loaded.App.Name);
        Assert.Equal(project.Toolkit.Version, loaded.Toolkit.Version);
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
    public void LogParserReadsCmTraceLogs()
    {
        const string log = "<![LOG[Installing [Contoso Agent].]LOG]!><time=\"14:03:05.123+000\" date=\"12-13-2026\" component=\"Install-ADTDeployment\" context=\"NT AUTHORITY\\SYSTEM\" type=\"1\" thread=\"7\" file=\"Invoke-AppDeployToolkit.ps1\">\n"
            + "<![LOG[Exit code [1603].\nSecond line]LOG]!><time=\"14:03:09.000+000\" date=\"12-13-2026\" component=\"Start-ADTMsiProcess\" context=\"NT AUTHORITY\\SYSTEM\" type=\"3\" thread=\"7\" file=\"\">\n";

        var entries = LogParser.Parse(log);

        Assert.Equal(2, entries.Count);
        Assert.Equal("Install-ADTDeployment", entries[0].Component);
        Assert.Equal(LogSeverity.Info, entries[0].Severity);
        Assert.Equal(LogSeverity.Error, entries[1].Severity);
        Assert.Contains("Second line", entries[1].Message);
        Assert.Equal(new DateTime(2026, 12, 13, 14, 3, 5, 123), entries[0].Time);
    }

    [Fact]
    public void LogParserReadsLegacyLogs()
    {
        const string log = "[2026-12-13 14:03:10.000] [Post-Install] [Write-ADTLogEntry] [Warning] :: Something to look at\n"
            + "continued here\n"
            + "[2026-12-13 14:03:11.000] [Post-Install] [Close-ADTSession] [Info] :: Done\n";

        var entries = LogParser.Parse(log);

        Assert.Equal(2, entries.Count);
        Assert.Equal(LogSeverity.Warning, entries[0].Severity);
        Assert.Contains("continued here", entries[0].Message);
        Assert.Equal("Close-ADTSession", entries[1].Component);
    }
}
