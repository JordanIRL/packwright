using System.Text.Json.Nodes;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

public sealed class TemplateTests
{
    private const string Marker = "OnlyForThisApp";

    private static SavedLibrary<PackageTemplate> Library(string root) => new(Path.Combine(root, "Templates"), new TemplateFormat());

    private static PackageTemplate Named(PackageTemplate template, string name)
    {
        template.Name = name;
        return template;
    }

    /// <summary>A package with a different value than a new one has in every setting a template can hold.</summary>
    private static PackageProject Customised()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            var welcome = project.Experience.GetWelcome(type);
            welcome.Mode = WelcomeMode.Always;
            welcome.Silent = !welcome.Silent;
            welcome.AllowDefer = true;
            welcome.AllowDeferOnlyWhenAppsOpen = true;
            welcome.DeferTimes = 5;
            welcome.DeferDays = 2.5;
            welcome.DeferRunIntervalMinutes = 30;
            welcome.CloseProcessesCountdown = 120;
            welcome.ForceCloseProcessesCountdown = 90;
            welcome.ForceCountdown = 60;
            welcome.PromptToSave = true;
            welcome.BlockExecution = true;
            welcome.ContinueOnProcessClosure = true;
            welcome.PersistPrompt = !welcome.PersistPrompt;
            welcome.MinimizeWindows = true;
            welcome.AllowMinimize = true;
            welcome.HideCloseButton = true;
            welcome.AllowMove = true;
            welcome.NotTopMost = true;
            welcome.WindowLocation = "TopLeft";
            welcome.CheckDiskSpace = !welcome.CheckDiskSpace;
            var progress = project.Experience.GetProgress(type);
            progress.Enabled = false;
            progress.LiveProgress = false;
            progress.WindowLocation = "TopCenter";
            progress.AllowMove = false;
            progress.NotTopMost = true;
        }

        project.Experience.CompletionPrompt.Enabled = true;
        project.Experience.CompletionPrompt.NoWait = false;
        var restart = project.Experience.RestartPrompt;
        restart.Enabled = true;
        restart.CountdownSeconds = 1200;
        restart.CountdownNoHideSeconds = null;
        restart.NoCountdown = true;
        restart.SilentRestart = true;
        restart.SilentCountdownSeconds = 15;
        restart.AllowCancel = true;
        restart.NoForceCloseApps = true;
        restart.PersistPrompt = true;
        var toolkit = project.Toolkit;
        toolkit.BalloonNotifications = true;
        toolkit.DialogTimeoutSeconds = 1800;
        toolkit.PromptToSaveTimeoutSeconds = 45;
        toolkit.PromptPersistIntervalSeconds = 30;
        toolkit.RestartPromptPersistIntervalSeconds = 300;
        toolkit.CompanyName = "Contoso IT";
        toolkit.FluentAccentColor = "#1E6B5A";
        toolkit.FluentAccentColorDark = "0xFF46AE95";
        toolkit.LanguageOverride = "de";
        toolkit.LogPath = @"C:\Logs\Café";
        toolkit.LogPathNoAdminRights = @"$envTemp\Logs";
        toolkit.LogToHierarchy = true;
        toolkit.LogStyle = "Legacy";
        toolkit.LogAppend = false;
        toolkit.LogMaxHistory = 4;
        toolkit.LogMaxSizeMB = 25;
        toolkit.LogMaxHierarchy = 6;
        toolkit.CompressLogs = true;
        toolkit.LogDebugMessage = true;
        toolkit.PathsBasedOnSystemContext = true;
        toolkit.MsiLoggingOptions = "/L*VX";
        toolkit.MsiLogPath = @"C:\Logs\Msi";
        toolkit.MsiLogPathNoAdminRights = @"$envTemp\Msi";
        toolkit.FileCopyMode = "Robocopy";
        toolkit.Extensions.Add("PSAppDeployToolkit.Contoso");

        project.Signing.Enabled = true;
        project.Signing.Thumbprint = "A1B2C3D4E5F6A1B2C3D4E5F6A1B2C3D4E5F6A1B2";
        project.Signing.TimestampServer = "http://timestamp.contoso.example";
        project.Signing.Extensions = project.Signing.DetectionScript = false;
        project.Signing.SettingsFiles = project.Signing.Remediation = project.Signing.PublishScripts = true;
        project.Intune.RestartBehavior = "suppress";
        project.Intune.InstallExperience = "user";
        return project;
    }

    private static List<string> ChangedPaths(PackageProject before, PackageProject after)
    {
        static IEnumerable<(string Path, string Value)> Flatten(JsonNode? node, string path) => node switch
        {
            JsonObject o => o.SelectMany(p => Flatten(p.Value, $"{path}/{p.Key}")),
            JsonArray a => a.SelectMany((n, i) => Flatten(n, $"{path}/{i}")),
            _ => [(path, node?.ToJsonString() ?? "null")],
        };
        var old = Flatten(JsonNode.Parse(ProjectSerializer.Serialize(before)), "").ToHashSet();
        var now = Flatten(JsonNode.Parse(ProjectSerializer.Serialize(after)), "").ToHashSet();
        return old.Except(now).Concat(now.Except(old)).Select(p => p.Path).Distinct().Order(StringComparer.Ordinal).ToList();
    }

    [Fact]
    public void EverySettingATemplateHoldsSurvivesSavingAndReachesANewPackage()
    {
        var source = Customised();
        var format = new TemplateFormat();
        var template = format.Deserialize(format.Serialize(Named(PackageTemplate.Capture(source), "Everything")));
        Assert.Equal(Enum.GetValues<TemplateSection>(), template.Sections);
        Assert.Empty(template.Unknown);

        var plain = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var project = ProjectSerializer.Snapshot(plain);
        Assert.Empty(template.ApplyTo(project, "4.2.0"));

        // Each setting was given a value a new package doesn't have, so a setting missing from the list would show here.
        foreach (var setting in TemplateSetting.All)
        {
            Assert.True(setting.Fingerprint(plain) != setting.Fingerprint(project), $"{setting.Key} didn't change");
            Assert.True(setting.TryCapture(source, out var expected) && setting.TryCapture(project, out var actual)
                && setting.Describe(expected) == setting.Describe(actual), $"{setting.Key} differs from the source");
        }
    }

    [Fact]
    public void ATemplateLeavesEverythingAboutTheAppBehind()
    {
        var source = Customised();
        source.App.Vendor = source.App.Name = source.App.Version = source.App.Description = Marker;
        source.App.InstallName = source.App.InstallTitle = source.App.ScriptAuthor = source.App.Revision = Marker;
        source.App.IconPath = source.App.DarkIconPath = source.App.TaskbarIconPath = $@"C:\{Marker}.png";
        source.Files.Add(new PackageFile { SourcePath = $@"C:\{Marker}\setup.exe" });
        source.Install.Pre.Add(new Step("custom", new Dictionary<string, string> { ["Script"] = Marker }));
        source.Detection.Rules.Add(new DetectionRule { Path = Marker });
        source.Experience.ProcessesToClose.Add(new ProcessToClose { Name = Marker });
        source.Experience.RemovalExclusions = Marker;
        source.Experience.WelcomeCustomMessage = source.Experience.CompletionPrompt.Message = source.Experience.RestartPrompt.ShutdownReasonText = Marker;
        source.Experience.InstallProgress.StatusMessage = source.Experience.InstallProgress.StatusMessageDetail = Marker;
        source.Experience.Wording.WelcomeCloseMessage = source.Experience.Wording.RestartMessage = Marker;
        source.Experience.InstallWelcome.DeferDeadline = new DateTime(2031, 5, 17);
        source.Experience.InstallWelcome.RequiredDiskSpaceMB = 987654;
        source.Toolkit.CustomLogName = source.Toolkit.MsiInstallParams = source.Toolkit.MsiSilentParams = source.Toolkit.MsiUninstallParams = Marker;
        source.Toolkit.CachePath = source.Toolkit.BannerPath = source.Toolkit.Version = Marker;
        source.Toolkit.Extensions.Add($@"C:\{Marker}\PSAppDeployToolkit.Attached");
        source.Intune.OutputFolder = source.Intune.ScopeTags = source.Intune.InstallCommandOverride = source.Intune.UninstallCommandOverride = Marker;
        source.Intune.Notes = source.Intune.Owner = source.Intune.Developer = source.Intune.InformationUrl = Marker;
        source.Publishing.History.Add(new PublishedApp { TenantId = Marker, AppId = Marker });
        source.Publishing.Remediations.Add(new PublishedRemediation { TenantId = Marker, ScriptId = Marker });
        source.Status.LastBuildOutput = source.Notes = Marker;

        var json = new TemplateFormat().Serialize(Named(PackageTemplate.Capture(source), "Shared"));
        Assert.DoesNotContain(Marker, json);
        Assert.DoesNotContain("2031", json);
        Assert.DoesNotContain("987654", json);
        Assert.DoesNotContain("Attached", json);
        Assert.Contains("PSAppDeployToolkit.Contoso", json);
    }

    [Fact]
    public void OnlyTheChosenGroupsChangeInAnUnrelatedPackage()
    {
        var template = PackageTemplate.Capture(Customised()).Only([TemplateSection.Branding, TemplateSection.Restart]);
        var plain = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe, "Packaging team", "Fabrikam");
        var project = ProjectSerializer.Snapshot(plain);
        template.ApplyTo(project, "4.2.0");

        Assert.Equal(
            [
                "/experience/restartPrompt/allowCancel", "/experience/restartPrompt/countdownNoHideSeconds", "/experience/restartPrompt/countdownSeconds",
                "/experience/restartPrompt/enabled", "/experience/restartPrompt/noCountdown", "/experience/restartPrompt/noForceCloseApps",
                "/experience/restartPrompt/persistPrompt", "/experience/restartPrompt/silentCountdownSeconds", "/experience/restartPrompt/silentRestart",
                "/intune/restartBehavior", "/toolkit/companyName", "/toolkit/fluentAccentColor", "/toolkit/fluentAccentColorDark",
                "/toolkit/restartPromptPersistIntervalSeconds",
            ],
            ChangedPaths(plain, project));
    }

    [Fact]
    public void SettingsTheToolkitIsTooOldForAreLeftOutAndReported()
    {
        var template = PackageTemplate.Capture(Customised());
        var plain = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var project = ProjectSerializer.Snapshot(plain);
        var leftOut = template.ApplyTo(project, "4.1.8");

        Assert.Equal(TemplateSetting.All.Where(s => s.MinToolkitVersion == "4.2"), leftOut);
        Assert.False(project.Experience.InstallWelcome.ContinueOnProcessClosure);
        Assert.False(project.Experience.RestartPrompt.AllowCancel);
        Assert.Empty(project.Toolkit.FluentAccentColorDark);
        Assert.True(project.Experience.RestartPrompt.Enabled);

        // The preview names them, and doesn't count settings that make no difference.
        var lines = template.Lines(TemplateSection.Branding, plain, "4.1.8");
        Assert.Equal(["accentColourDark"], lines.Where(l => l.LeftOut).Select(l => l.Setting.Key));
        Assert.DoesNotContain(PackageTemplate.Capture(plain).Lines(TemplateSection.Prompts, plain, "4.1.8"), l => l.LeftOut || l.Changes);
    }

    [Fact]
    public void ThePreviewListsEveryValueAndMarksTheOnesThatDiffer()
    {
        var source = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        source.Experience.InstallWelcome.Mode = WelcomeMode.Always;
        source.Experience.InstallWelcome.DeferTimes = 1;
        var lines = PackageTemplate.Capture(source).Lines(TemplateSection.Prompts, ProjectFactory.CreateFromInstaller(TestPaths.NsisExe), "4.1.8");

        Assert.Equal(TemplateSetting.All.Count(s => s.Section == TemplateSection.Prompts), lines.Count);
        Assert.Equal(["Install prompt: Show the welcome dialog = Always", "Install prompt: Maximum deferrals = 1"],
            lines.Where(l => l.Changes).Select(l => $"{l.Setting.Group}: {l.Setting.Label} = {l.Value}"));
    }

    [Fact]
    public void AnInstallAccountOverrideMovesTheDetectionFilledInForTheOtherAccount()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(Packwright.Core.Analysis.DetectionSuggestions.Create(project, DetectionKind.File).Rule);
        var before = project.Detection.Rules[0].Path;
        var user = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        user.Intune.InstallExperience = "user";
        PackageTemplate.Capture(user).Only([TemplateSection.InstallAccount]).ApplyTo(project, "4.1.8");

        Assert.Equal("user", project.Intune.InstallExperience);
        Assert.False(project.App.RequireAdmin);
        Assert.NotEqual(before, project.Detection.Rules[0].Path);
        Assert.Equal(Packwright.Core.Analysis.DetectionSuggestions.Create(project, DetectionKind.File).Rule.Path, project.Detection.Rules[0].Path);
    }

    [Fact]
    public void ExtensionsAreAddedToThoseAPackageAlreadyHas()
    {
        var project = ProjectFactory.CreateEmpty();
        project.Toolkit.Extensions.Add("psappdeploytoolkit.contoso");
        project.Toolkit.Extensions.Add("PSAppDeployToolkit.Vpn");
        var template = PackageTemplate.Capture(Customised()).Only([TemplateSection.Extensions]);
        template.ApplyTo(project, "4.1.8");
        Assert.Equal(["psappdeploytoolkit.contoso", "PSAppDeployToolkit.Vpn"], project.Toolkit.Extensions);

        // A package made from the template has its own list.
        var first = ProjectFactory.CreateEmpty();
        var second = ProjectFactory.CreateEmpty();
        template.ApplyTo(first, "4.1.8");
        first.Toolkit.Extensions.Clear();
        template.ApplyTo(second, "4.1.8");
        Assert.Equal(["PSAppDeployToolkit.Contoso"], second.Toolkit.Extensions);
    }

    [Fact]
    public void APackageWithoutACompanyNameOrExtensionsDoesNotClearThem()
    {
        var source = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var template = PackageTemplate.Capture(source);
        Assert.DoesNotContain(TemplateSection.Extensions, template.Sections);
        var project = ProjectFactory.CreateEmpty(company: "Fabrikam");
        template.ApplyTo(project, "4.1.8");
        Assert.Equal("Fabrikam", project.Toolkit.CompanyName);
    }

    private static string File(string settings, string version = "1", string name = "Bad") =>
        $$"""{ "format": "packwright-template", "schemaVersion": {{version}}, "name": "{{name}}", "settings": {{settings}} }""";

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{ "app": { "name": "A project file" } }""")]
    [InlineData("""{ "format": "packwright-template", "name": "No version", "settings": { "fileCopy": { "engine": "Native" } } }""")]
    [InlineData("""{ "format": "packwright-template", "schemaVersion": 1, "settings": { "fileCopy": { "engine": "Native" } } }""")]
    [InlineData("""{ "format": "packwright-template", "schemaVersion": 1, "name": "No settings" }""")]
    [InlineData("""{ "format": "packwright-template", "schemaVersion": 1, "name": "Twice", "name": "Twice", "settings": { "fileCopy": { "engine": "Native" } } }""")]
    public void FilesThatAreNotTemplatesAreRefused(string json) =>
        Assert.Throws<FormatException>(() => new TemplateFormat().Deserialize(json));

    [Theory]
    [InlineData("""{ "fileCopy": "Native" }""", "fileCopy")]
    [InlineData("""{ "fileCopy": { "engine": "Copy-Item; Remove-Item C:\\" } }""", "engine")]
    [InlineData("""{ "prompts": { "installPrompt.mode": "sometimes" } }""", "installPrompt.mode")]
    [InlineData("""{ "prompts": { "installPrompt.mode": 99 } }""", "installPrompt.mode")]
    [InlineData("""{ "prompts": { "installPrompt.mode": "whenAppsToClose, never" } }""", "installPrompt.mode")]
    [InlineData("""{ "language": { "dialogLanguage": "en; exit" } }""", "dialogLanguage")]
    [InlineData("""{ "branding": { "accentColour": "# \n1E6B5A" } }""", "accentColour")]
    [InlineData("""{ "branding": { "accentColour": "#1E6B5A\u0000\u0000" } }""", "accentColour")]
    [InlineData("""{ "prompts": { "installPrompt.silent": null } }""", "installPrompt.silent")]
    [InlineData("""{ "prompts": { "installPrompt.deferTimes": "3" } }""", "installPrompt.deferTimes")]
    [InlineData("""{ "prompts": { "installPrompt.location": "Offscreen" } }""", "installPrompt.location")]
    [InlineData("""{ "branding": { "accentColour": "red" } }""", "accentColour")]
    [InlineData("""{ "logging": { "logFolder": "C:\\Logs\nInvoke-Something" } }""", "logFolder")]
    [InlineData("""{ "extensions": { "names": ["..\\PSAppDeployToolkit.Evil"] } }""", "names")]
    [InlineData("""{ "extensions": { "names": [null] } }""", "names")]
    [InlineData("""{ "installAccount": { "account": "administrator" } }""", "account")]
    public void AnInvalidValueRefusesTheWholeFileAndNamesTheSetting(string settings, string named)
    {
        var error = Assert.Throws<FormatException>(() => new TemplateFormat().Deserialize(File(settings)));
        Assert.Contains($"\"{named}\"", error.Message);
    }

    [Fact]
    public void ValuesOnlyImportedOrHandEditedProjectsHaveAreKeptOrLeftOutWithoutFailing()
    {
        var source = ProjectSerializer.Deserialize("""
            { "schemaVersion": 1, "toolkit": { "companyName": null, "logPath": null, "languageOverride": "en-GB" },
              "experience": { "installWelcome": { "mode": 99, "windowLocation": "Top" }, "repairProgress": { "windowLocation": "default" } } }
            """);
        var format = new TemplateFormat();
        var template = format.Deserialize(format.Serialize(Named(PackageTemplate.Capture(source), "Imported")));
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe, company: "Fabrikam");
        template.ApplyTo(project, "4.1.8");
        Assert.Equal("en-GB", project.Toolkit.LanguageOverride);
        Assert.Equal("TopCenter", project.Experience.InstallWelcome.WindowLocation);
        Assert.Empty(project.Experience.RepairProgress.WindowLocation);
        Assert.Equal(WelcomeMode.WhenAppsToClose, project.Experience.InstallWelcome.Mode);
        Assert.Equal("Fabrikam", project.Toolkit.CompanyName);

        project.Toolkit.Extensions.Add("PSAppDeployToolkit.Vpn");
        format.Deserialize(File("""{ "extensions": { "names": [" PSAppDeployToolkit.Vpn ", "psappdeploytoolkit.vpn"] } }""")).ApplyTo(project, "4.1.8");
        Assert.Equal(["PSAppDeployToolkit.Vpn"], project.Toolkit.Extensions);
    }

    [Fact]
    public void NewerTemplatesSayWhyTheyCannotBeOpenedAndUnknownSettingsAreNamed()
    {
        var format = new TemplateFormat();
        var error = Assert.Throws<NotSupportedException>(() => format.Deserialize(File("""{ "future": 7 }""", version: "2")));
        Assert.Contains("newer version of Packwright", error.Message);

        var template = format.Deserialize(File("""{ "fileCopy": { "engine": "robocopy", "threads": 8 }, "productCode": { "id": "{1}" } }"""));
        Assert.Equal(["fileCopy.threads", "productCode"], template.Unknown);
        var project = ProjectFactory.CreateEmpty();
        template.ApplyTo(project, "4.1.8");
        Assert.Equal("Robocopy", project.Toolkit.FileCopyMode);
        Assert.Throws<FormatException>(() => format.Deserialize(File("""{ "productCode": { "id": "{1}" } }""")));
    }

    [Fact]
    public void TheLibraryKeepsNamesUniqueAndCopiesIndependent()
    {
        using var work = TestPaths.Temp();
        var library = Library(work);
        Assert.Empty(library.List().Items);
        Assert.False(Directory.Exists(library.Root));

        var original = Named(PackageTemplate.Capture(Customised()), "  User-facing\tupgrade ");
        original.Description = "For apps people have open";
        library.Save(original);
        Assert.Equal("User-facing upgrade", library.Find(original.Id)!.Name);

        var clash = Named(PackageTemplate.Capture(ProjectFactory.CreateEmpty()), "USER-FACING UPGRADE");
        Assert.Contains("already a template", Assert.Throws<InvalidOperationException>(() => library.Save(clash)).Message);
        Assert.Single(library.List().Items);

        var copy = library.Duplicate(original.Id);
        Assert.Equal("User-facing upgrade copy", copy.Name);
        Assert.Equal("User-facing upgrade copy (2)", library.Duplicate(copy.Id) is { } second ? library.Rename(second.Id, "User-facing upgrade copy (2)").Name : null);
        Assert.Throws<InvalidOperationException>(() => library.Rename(copy.Id, "User-facing upgrade"));
        library.Rename(original.Id, "user-facing UPGRADE");
        library.Delete(original.Id);
        library.Delete(original.Id);
        Assert.Null(library.Find(original.Id));
        Assert.Equal("For apps people have open", library.Find(copy.Id)!.Description);
        Assert.Throws<FileNotFoundException>(() => library.Rename(original.Id, "Gone"));
    }

    [Fact]
    public void ExportedTemplatesComeBackAsNewOnes()
    {
        using var work = TestPaths.Temp();
        var library = Library(work);
        var saved = Named(PackageTemplate.Capture(Customised()), "Café ünïcode");
        library.Save(saved);
        var exported = Path.Combine(work, "Out", "shared.pwtemplate");
        library.Export(saved, exported);
        Assert.Contains("Café ünïcode", System.IO.File.ReadAllText(exported));

        var read = library.ReadExported(exported);
        Assert.Equal("Café ünïcode (2)", read.Name);
        Assert.NotEqual(saved.Id, read.Id);
        Assert.Single(library.List().Items);
        library.Save(read);
        Assert.Equal(2, library.List().Items.Count);
    }

    [Fact]
    public void ABrokenFileLeavesTheOtherTemplatesAloneAndStaysInPlace()
    {
        using var work = TestPaths.Temp();
        var library = Library(work);
        var good = Named(PackageTemplate.Capture(Customised()), "Good");
        library.Save(good);
        var broken = Path.Combine(library.Root, $"{Guid.NewGuid():N}.json");
        var newer = Path.Combine(library.Root, $"{Guid.NewGuid():N}.json");
        System.IO.File.WriteAllText(broken, "{ \"format\": \"packwright-template\", ");
        System.IO.File.WriteAllText(newer, File("{}", version: "9"));
        System.IO.File.WriteAllText(Path.Combine(library.Root, "notes.json"), "mine");

        var listing = library.List();
        Assert.Equal("Good", Assert.Single(listing.Items).Name);
        Assert.Equal(new[] { broken, newer }.Order(StringComparer.OrdinalIgnoreCase), listing.Unreadable.Select(u => u.Path));
        Assert.True(System.IO.File.Exists(broken) && System.IO.File.Exists(newer));

        var big = Path.Combine(work, "big.pwtemplate");
        using (var stream = System.IO.File.Create(big))
        {
            stream.SetLength(SavedFormat<PackageTemplate>.MaxFileSize + 1);
        }

        Assert.Contains("too big", Assert.Throws<FormatException>(() => library.ReadExported(big)).Message);
        Assert.Throws<FileNotFoundException>(() => library.ReadExported(Path.Combine(work, "missing.pwtemplate")));
        Assert.Single(library.List().Items);
    }

    [Fact]
    public void AFailedSaveKeepsTheTemplateThatWasThere()
    {
        using var work = TestPaths.Temp();
        var library = Library(work);
        var template = Named(PackageTemplate.Capture(Customised()), "Kept");
        library.Save(template);
        var path = library.PathOf(template.Id);
        var before = System.IO.File.ReadAllText(path);
        using (System.IO.File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            template.Description = "Changed";
            var error = Record.Exception(() => library.Save(template));
            Assert.True(error is IOException or UnauthorizedAccessException, $"{error}");
        }

        Assert.Equal(before, System.IO.File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(library.Root));
    }

    [Theory]
    [InlineData("", "upgrade contoso", true)]
    [InlineData("Contoso upgrade", "UPGRADE cont", true)]
    [InlineData("Contoso upgrade", "logging", true)]
    [InlineData("Contoso upgrade", "fabrikam", false)]
    [InlineData("Contoso upgrade", "  ", true)]
    public void SearchFindsEveryWordInTheNameDescriptionOrGroups(string name, string query, bool found)
    {
        var template = Named(PackageTemplate.Capture(Customised()).Only([TemplateSection.Logging]), name);
        template.Description = name.Length == 0 ? "The Contoso upgrade" : string.Empty;
        Assert.Equal(found, template.Matches(query));
    }

    [Fact]
    public void AClearedRestartCountdownStaysClearedInASavedProject()
    {
        var project = ProjectFactory.CreateEmpty();
        project.Experience.RestartPrompt.CountdownSeconds = null;
        project.Experience.RestartPrompt.CountdownNoHideSeconds = null;
        var reopened = ProjectSerializer.Deserialize(ProjectSerializer.Serialize(project));
        Assert.Null(reopened.Experience.RestartPrompt.CountdownSeconds);
        Assert.Null(reopened.Experience.RestartPrompt.CountdownNoHideSeconds);

        // Projects that never wrote the values keep the times they were made with.
        var older = ProjectSerializer.Deserialize("""{ "schemaVersion": 1, "experience": { "restartPrompt": { "enabled": true } } }""");
        Assert.Equal(600, older.Experience.RestartPrompt.CountdownSeconds);
        Assert.Equal(60, older.Experience.RestartPrompt.CountdownNoHideSeconds);
    }

    [Fact]
    public async Task APackageMadeWithATemplateBuildsWithItsSettings()
    {
        using var work = TestPaths.Temp();
        var source = Customised();
        source.Toolkit.Extensions.Clear();
        source.Experience.InstallWelcome.Silent = false;
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        PackageTemplate.Capture(source).Only([TemplateSection.Prompts, TemplateSection.Branding, TemplateSection.Logging]).ApplyTo(project, "4.1.8");
        ProjectSerializer.Save(project, Path.Combine(work, "Notes.pwproj"));
        var result = await PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = Path.Combine(work, "Output") });

        var script = System.IO.File.ReadAllText(Path.Combine(result.PackagePath, "Invoke-AppDeployToolkit.ps1"));
        Assert.Contains("FabrikamNotes-5.2.0-setup.exe", script);
        Assert.Matches(@"DeferTimes\s*=?\s*5\b", script);
        Assert.DoesNotContain("Contoso Agent", script);
        var config = System.IO.File.ReadAllText(Path.Combine(result.PackagePath, "Config", "config.psd1"));
        Assert.Contains(@"C:\Logs\Café", config);
        Assert.Contains("0xFF1E6B5A", config);
        Assert.Contains("Contoso IT", config);
    }
}
