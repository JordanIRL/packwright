using System.Collections;
using System.IO.Compression;
using System.IO.Pipes;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>
/// Runs the generated publish scripts against a stand-in for Microsoft Graph: a Microsoft.Graph.Authentication module
/// whose commands record each request, and an Invoke-WebRequest that keeps the blocks sent to storage.
/// </summary>
public class PublishScriptTests
{
    private const string PackageFile = "Contoso_Contoso_Agent_2.4.1.intunewin";

    [Fact]
    public async Task ThePublishScriptSignsInWithoutATenantOrAppIdAndUploadsThePackage()
    {
        var project = GeneratorTests.RichProject();
        project.Intune.Categories = "Productivity";
        project.Intune.ScopeTags = "Contoso";
        project.Intune.ReturnCodes.First(c => c.Code == 3010).Type = "success";
        project.Intune.ReturnCodes.Add(new ReturnCodeEntry { Code = 1603, Type = "failed" });
        var folder = await IntuneFolder(project, contentBytes: 13 * 1024 * 1024, icon: true);
        var graph = new FakeGraph();

        Run(graph, Path.Combine(folder, "Publish-IntuneApp.ps1"));

        Assert.Equal([IntuneArtifacts.AppPermission, IntuneArtifacts.ScopeTagPermission], graph.Scopes);
        Assert.Equal(["Scopes", "ContextScope", "NoWelcome"], graph.SignInParameters);

        var app = graph.App!.Value;
        Assert.Equal("#microsoft.graph.win32LobApp", app.GetProperty("@odata.type").GetString());
        Assert.Equal(IntuneArtifacts.DisplayName(project), app.GetProperty("displayName").GetString());
        Assert.Equal(PackageFile, app.GetProperty("fileName").GetString());
        Assert.Equal("Invoke-AppDeployToolkit.exe", app.GetProperty("setupFilePath").GetString());
        Assert.Equal(IntuneArtifacts.InstallCommand(project), app.GetProperty("installCommandLine").GetString());
        Assert.Equal("Windows11_23H2", app.GetProperty("minimumSupportedWindowsRelease").GetString());
        var requirement = Assert.Single(app.GetProperty("requirementRules").EnumerateArray());
        Assert.Equal("#microsoft.graph.win32LobAppPowerShellScriptRequirement", requirement.GetProperty("@odata.type").GetString());
        Assert.Equal(IntuneArtifacts.WindowsBuildScriptName, requirement.GetProperty("displayName").GetString());
        Assert.Equal(IntuneArtifacts.WindowsBuildScript, Encoding.UTF8.GetString(Convert.FromBase64String(requirement.GetProperty("scriptContent").GetString()!)));
        Assert.Equal("system", requirement.GetProperty("runAsAccount").GetString());
        Assert.False(requirement.GetProperty("runAs32Bit").GetBoolean());
        Assert.Equal("integer", requirement.GetProperty("detectionType").GetString());
        Assert.Equal("greaterThanOrEqual", requirement.GetProperty("operator").GetString());
        Assert.Equal("26100", requirement.GetProperty("detectionValue").GetString());
        Assert.Equal("x64", app.GetProperty("allowedArchitectures").GetString());
        Assert.Equal(["7"], app.GetProperty("roleScopeTagIds").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(Convert.ToBase64String(FakeIcon), app.GetProperty("largeIcon").GetProperty("value").GetString());
        var detection = Assert.Single(app.GetProperty("detectionRules").EnumerateArray());
        Assert.Equal("#microsoft.graph.win32LobAppProductCodeDetection", detection.GetProperty("@odata.type").GetString());
        Assert.Equal("{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", detection.GetProperty("productCode").GetString());
        var codes = app.GetProperty("returnCodes").EnumerateArray().ToDictionary(c => c.GetProperty("returnCode").GetInt32(), c => c.GetProperty("type").GetString());
        Assert.Equal(project.Intune.ReturnCodes.ToDictionary(c => c.Code, c => (string?)c.Type), codes);
        Assert.Equal("success", codes[3010]);

        Assert.Equal(["https://graph.microsoft.com/beta/deviceAppManagement/mobileAppCategories/c2"], graph.CategoryLinks);

        using var archive = ZipFile.OpenRead(Path.Combine(folder, PackageFile));
        var encrypted = ReadEntry(archive, IntuneWinPacker.ContentEntry);
        var metadata = XDocument.Load(new MemoryStream(ReadEntry(archive, IntuneWinPacker.MetadataEntry))).Root!;
        Assert.Equal(PackageFile, graph.ContentFile!.Value.GetProperty("name").GetString());
        Assert.Equal(long.Parse(metadata.Element("UnencryptedContentSize")!.Value), graph.ContentFile.Value.GetProperty("size").GetInt64());
        Assert.Equal(encrypted.LongLength, graph.ContentFile.Value.GetProperty("sizeEncrypted").GetInt64());
        Assert.Equal(3, graph.BlocksSent);
        Assert.Equal(encrypted, graph.Uploaded);

        var info = graph.Commit!.Value.GetProperty("fileEncryptionInfo");
        var expected = metadata.Element("EncryptionInfo")!;
        foreach (var key in new[] { "EncryptionKey", "MacKey", "InitializationVector", "Mac", "FileDigest" })
        {
            Assert.Equal(expected.Element(key)!.Value, info.GetProperty(char.ToLowerInvariant(key[0]) + key[1..]).GetString());
        }

        Assert.Equal("1", graph.CommittedVersion);
        Assert.False(graph.Deleted);
    }

    [Fact]
    public async Task AFailedUploadRemovesTheUnfinishedAppFromIntune()
    {
        var folder = await IntuneFolder(GeneratorTests.RichProject());
        var graph = new FakeGraph { CommitResult = "commitFileFailed" };

        var error = Assert.ThrowsAny<RuntimeException>(() => Run(graph, Path.Combine(folder, "Publish-IntuneApp.ps1")));

        Assert.Contains("commitFileFailed", error.Message);
        Assert.True(graph.Deleted);
        Assert.Null(graph.CommittedVersion);

        var result = PublishResult.Read(Path.Combine(folder, IntunePublisher.ResultName))!;
        Assert.False(result.Succeeded);
        Assert.Contains("commitFileFailed", result.Error);
        Assert.Equal(string.Empty, result.AppId);
        Assert.Equal("tenant-1", result.TenantId);
    }

    [Fact]
    public async Task AnUnknownScopeTagStopsPublishingBeforeAnythingIsCreated()
    {
        var project = GeneratorTests.RichProject();
        project.Intune.ScopeTags = "Fabrikam";
        var folder = await IntuneFolder(project);
        var graph = new FakeGraph();

        var error = Assert.ThrowsAny<RuntimeException>(() => Run(graph, Path.Combine(folder, "Publish-IntuneApp.ps1")));

        Assert.Contains("Intune has no scope tag named 'Fabrikam'.", error.Message);
        Assert.Null(graph.App);
    }

    [Fact]
    public async Task ABlockThatFailsToSendIsSentAgain()
    {
        var folder = await IntuneFolder(GeneratorTests.RichProject());
        var graph = new FakeGraph { BlockFailures = 2 };

        Run(graph, Path.Combine(folder, "Publish-IntuneApp.ps1"));

        Assert.Equal(1, graph.BlocksSent);
        Assert.Equal("1", graph.CommittedVersion);
    }

    [Fact]
    public void TheRemediationPublishScriptSignsInWithoutATenantOrAppId()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "FabrikamNotes.exe" });
        var folder = TestPaths.NewTempDirectory();
        var plan = RemovalPlan.For(project);
        RemovalRemediation.WriteTo(folder, project, plan);
        var graph = new FakeGraph();

        Run(graph, Path.Combine(folder, RemovalRemediation.PublishFile));

        Assert.Equal([RemovalRemediation.Permission], graph.Scopes);
        Assert.Equal(["Scopes", "ContextScope", "NoWelcome"], graph.SignInParameters);
        var package = graph.HealthScript!.Value;
        Assert.Equal(plan.DisplayName, package.GetProperty("displayName").GetString());
        Assert.Equal(Convert.ToBase64String(File.ReadAllBytes(Path.Combine(folder, RemovalRemediation.DetectionFile))), package.GetProperty("detectionScriptContent").GetString());
    }

    [Fact]
    public void ANewRemediationGetsThePackagesScopeTagsAndAnUpdatedOneKeepsItsOwn()
    {
        const string earlier = "6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10";
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Intune.ScopeTags = "Contoso";
        var folder = TestPaths.NewTempDirectory();
        RemovalRemediation.WriteTo(folder, project, RemovalPlan.For(project));
        var script = Path.Combine(folder, RemovalRemediation.PublishFile);

        var added = new FakeGraph();
        Run(added, script);
        Assert.Equal([RemovalRemediation.Permission, IntuneArtifacts.ScopeTagPermission], added.Scopes);
        Assert.Equal("7", Assert.Single(added.HealthScript!.Value.GetProperty("roleScopeTagIds").EnumerateArray()).GetString());

        var updated = new FakeGraph();
        updated.ExistingScripts.Add(earlier);
        Run(updated, script, $"-UpdateScriptId '{earlier}'");
        Assert.Equal(earlier, updated.PatchedScript);
        Assert.False(updated.HealthScript!.Value.TryGetProperty("roleScopeTagIds", out _));

        project.Intune.ScopeTags = "Fabrikam";
        RemovalRemediation.WriteTo(folder, project, RemovalPlan.For(project));
        var unknown = new FakeGraph();
        Assert.ThrowsAny<Exception>(() => Run(unknown, script));
        Assert.Null(unknown.HealthScript);
        Assert.Contains("no scope tag named 'Fabrikam'", PublishResult.Read(Path.Combine(folder, IntunePublisher.ResultName))!.Error);
    }

    [Fact]
    public void ARemediationPublishedBeforeGetsTheNewScriptsAndANewOneIsAddedWhenItsGone()
    {
        const string earlier = "6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10";
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var folder = TestPaths.NewTempDirectory();
        var plan = RemovalPlan.For(project);
        RemovalRemediation.WriteTo(folder, project, plan);
        var script = Path.Combine(folder, RemovalRemediation.PublishFile);

        var graph = new FakeGraph();
        graph.ExistingScripts.Add(earlier);
        Run(graph, script, $"-UpdateScriptId '{earlier}'");

        Assert.Equal(earlier, graph.PatchedScript);
        Assert.Equal(Convert.ToBase64String(File.ReadAllBytes(Path.Combine(folder, RemovalRemediation.RemediationFile))), graph.HealthScript!.Value.GetProperty("remediationScriptContent").GetString());
        var updated = PublishResult.Read(Path.Combine(folder, IntunePublisher.ResultName))!;
        Assert.True(updated.Succeeded);
        Assert.True(updated.Updated);
        Assert.Equal(earlier, updated.ScriptId);
        Assert.Equal("tenant-1", updated.TenantId);
        Assert.Equal(plan.DisplayName, updated.DisplayName);
        Assert.Empty(updated.Warnings);

        var gone = new FakeGraph();
        Run(gone, script, $"-UpdateScriptId '{earlier}'");

        Assert.Null(gone.PatchedScript);
        Assert.Equal(plan.DisplayName, gone.HealthScript!.Value.GetProperty("displayName").GetString());
        var added = PublishResult.Read(Path.Combine(folder, IntunePublisher.ResultName))!;
        Assert.True(added.Succeeded);
        Assert.False(added.Updated);
        Assert.Equal("script-1", added.ScriptId);
        Assert.Contains("isn't in this tenant any more", Assert.Single(added.Warnings));

        // Exporting new scripts over these drops the result that belonged to them.
        RemovalRemediation.Export(folder, project);
        Assert.Null(IntunePublisher.ReadManualResult(folder));
    }

    [Fact]
    public void TheRemediationsFolderKeepsTheLatestCopyOfEachAppsRemediationInOneFolder()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var plan = RemovalPlan.For(project);
        var built = TestPaths.NewTempDirectory();
        RemovalRemediation.WriteTo(built, project, plan);
        var root = TestPaths.NewTempDirectory();

        var copy = RemediationLibrary.Save(root, built, plan)!;
        Assert.Equal(Path.Combine(root, plan.AppName), copy);
        Assert.All(RemovalRemediation.OutputFiles, name => Assert.Equal(File.ReadAllBytes(Path.Combine(built, name)), File.ReadAllBytes(Path.Combine(copy, name))));
        var hash = RemediationLibrary.ScriptsHash(built);
        Assert.Equal(64, hash.Length);
        Assert.Equal(hash, RemediationLibrary.ScriptsHash(copy));

        // A rebuild with new scripts replaces the copy and the result of publishing the old one.
        File.WriteAllText(Path.Combine(copy, IntunePublisher.ResultName), "{}");
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "FabrikamNotes" });
        RemovalRemediation.WriteTo(built, project, RemovalPlan.For(project));
        Assert.NotEqual(hash, RemediationLibrary.ScriptsHash(built));
        Assert.Equal(copy, RemediationLibrary.Save(root, built, RemovalPlan.For(project)));
        Assert.Equal(RemediationLibrary.ScriptsHash(built), RemediationLibrary.ScriptsHash(copy));
        Assert.False(File.Exists(Path.Combine(copy, IntunePublisher.ResultName)));

        // Removing fewer copies uses a scope-separated folder so user-profile and PC-wide remediations never overwrite each other.
        project.Intune.RemovalScope = RemovalScope.InstalledByUsers;
        var userOnly = RemovalPlan.For(project);
        Assert.NotEqual(plan.DisplayName, userOnly.DisplayName);
        RemovalRemediation.WriteTo(built, project, userOnly);
        var userCopy = Path.Combine(root, $"{plan.AppName} (User profiles)");
        Assert.Equal(userCopy, RemediationLibrary.Save(root, built, userOnly));
        Assert.Equal([copy, userCopy], Directory.GetDirectories(root).Order(StringComparer.Ordinal));

        // The library's own folder is already up to date.
        Assert.Null(RemediationLibrary.Save(root, userCopy, userOnly));
        Assert.Equal(string.Empty, RemediationLibrary.ScriptsHash(TestPaths.NewTempDirectory()));
    }

    [Fact]
    public void TheRemediationsFolderListsEachAppWithItsRecordAndOnlyDeletesItsOwnFolders()
    {
        var root = TestPaths.NewTempDirectory();
        Assert.Empty(RemediationLibrary.List(Path.Combine(root, "missing")));

        var notes = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var agent = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        foreach (var project in new[] { notes, agent })
        {
            var built = TestPaths.NewTempDirectory();
            RemovalRemediation.WriteTo(built, project, RemovalPlan.For(project));
            var earlier = new PublishedRemediation { TenantId = "tenant-1", ScriptId = Guid.NewGuid().ToString(), PublishedAt = DateTimeOffset.UtcNow.AddDays(-1) };
            RemediationLibrary.Save(root, built, RemovalPlan.For(project), @"C:\Projects\App.pwproj", [earlier]);
        }

        Directory.CreateDirectory(Path.Combine(root, "Not a remediation"));
        var entries = RemediationLibrary.List(root);
        Assert.Equal(2, entries.Count);
        Assert.Equal(RemovalPlan.For(agent).AppName, entries[0].Record.AppName);
        Assert.Equal("Removes every copy", entries[0].Record.Scope);
        Assert.Equal(@"C:\Projects\App.pwproj", entries[0].Record.ProjectPath);

        var publication = new PublishedRemediation { TenantId = "tenant-1", ScriptId = Guid.NewGuid().ToString(), PublishedAt = DateTimeOffset.UtcNow, Updated = true };
        RemediationLibrary.AddPublication(entries[0].Folder, publication);
        RemediationLibrary.AddPublication(entries[0].Folder, publication);
        Assert.Equal(2, RemediationLibrary.ReadRecord(entries[0].Folder).Published.Count);

        // A folder made by hand still lists, named after itself.
        var manual = Path.Combine(root, "Hand Made");
        Directory.CreateDirectory(manual);
        File.WriteAllText(Path.Combine(manual, RemovalRemediation.DetectionFile), "exit 0");
        File.WriteAllText(Path.Combine(manual, RemovalRemediation.RemediationFile), "exit 0");
        Assert.Contains(RemediationLibrary.List(root), e => e.Record.AppName == "Hand Made" && e.Record.Published.Count == 0);

        Assert.Throws<InvalidOperationException>(() => RemediationLibrary.Delete(root, root));
        Assert.Throws<InvalidOperationException>(() => RemediationLibrary.Delete(Path.Combine(root, "Hand Made"), Path.Combine(root, "Hand Made")));
        RemediationLibrary.Delete(root, manual);
        Assert.False(Directory.Exists(manual));
        Assert.Equal(2, RemediationLibrary.List(root).Count);
    }

    [Fact]
    public void NeitherPublishScriptAsksForATenantOrAppId()
    {
        var project = GeneratorTests.RichProject();
        var scripts = new[]
        {
            IntuneArtifacts.PublishScript(project, PackageFile, null, null),
            RemovalRemediation.PublishScript(project, RemovalPlan.For(project)),
        };

        foreach (var script in scripts)
        {
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
            Assert.StartsWith("#Requires -Modules @{ ModuleName = 'Microsoft.Graph.Authentication'; ModuleVersion = '2.34.0' }", script);
            Assert.DoesNotContain("-TenantId", script, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("$TenantId", script, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ClientId", script, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DeviceCode", script, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(script.Split("\r\n"), line => line.StartsWith("Connect-MgGraph -Scopes ", StringComparison.Ordinal) && line.EndsWith(" -NoWelcome", StringComparison.Ordinal));
        }

    }

    [Fact]
    public void ThePublishScriptNoLongerNeedsTheIntuneWin32AppModule()
    {
        var script = IntuneArtifacts.PublishScript(GeneratorTests.RichProject(), PackageFile, null, null);

        Assert.DoesNotContain("IntuneWin32App", script);
        Assert.DoesNotContain("Connect-MSIntuneGraph", script);
        Assert.Contains("Connect-MgGraph -Scopes 'DeviceManagementApps.ReadWrite.All' -ContextScope Process -NoWelcome", script);
    }

    [Fact]
    public void ThePublishScriptGivesIntune23H2AndARequirementOnTheBuildOfWindows11Version24H2()
    {
        var script = IntuneArtifacts.PublishScript(GeneratorTests.RichProject(), PackageFile, null, null);

        Assert.Contains("    minimumSupportedWindowsRelease = 'Windows11_23H2'", script);
        Assert.Contains("'#microsoft.graph.win32LobAppPowerShellScriptRequirement'", script);
        Assert.Contains("            detectionValue = '26100'", script);
        Assert.Contains("# Windows 11 24H2 (build 26100) or later.", script);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
    }

    [Fact]
    public void TheWindowsBuildScriptWritesTheBuildWindowsReports()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")!;
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.AddScript(IntuneArtifacts.WindowsBuildScript);

        var output = ps.Invoke().Select(o => o.ToString()).ToList();

        Assert.Empty(ps.Streams.Error);
        var build = Assert.Single(output);
        Assert.Equal(key.GetValue("CurrentBuild"), build);
        Assert.True(int.TryParse(build, out _));
    }

    [Fact]
    public void FileRegistryAndScriptRulesUseTheValuesIntuneExpects()
    {
        var date = new DetectionRule { Kind = DetectionKind.File, Path = @"%ProgramFiles%\Contoso", Item = "agent.exe", FileType = FileDetectionType.DateModified, Operator = ComparisonOperator.GreaterThanOrEqual, Value = "2026-01-31 08:30" };
        var registry = new DetectionRule { Kind = DetectionKind.Registry, Path = @"HKLM:\SOFTWARE\WOW6432Node\Contoso\Agent", Item = "Version", RegistryType = RegistryDetectionType.Version, Operator = ComparisonOperator.Equal, Value = " 2.4.1 " };
        var key = new DetectionRule { Kind = DetectionKind.Registry, Path = @"HKLM:\SOFTWARE\Contoso\Agent", RegistryType = RegistryDetectionType.Exists };
        var script = new DetectionRule { Kind = DetectionKind.Script, RunAs32Bit = true };

        var fields = IntuneArtifacts.DetectionRuleFields(date, null).ToDictionary(f => f.Key, f => f.Value);
        Assert.Equal("'modifiedDate'", fields["detectionType"]);
        Assert.Equal("'greaterThanOrEqual'", fields["operator"]);
        Assert.Equal("'2026-01-31T08:30:00.000Z'", fields["detectionValue"]);

        fields = IntuneArtifacts.DetectionRuleFields(registry, null).ToDictionary(f => f.Key, f => f.Value);
        Assert.Equal(@"'HKEY_LOCAL_MACHINE\SOFTWARE\Contoso\Agent'", fields["keyPath"]);
        Assert.Equal("$true", fields["check32BitOn64System"]);
        Assert.Equal("'2.4.1'", fields["detectionValue"]);

        fields = IntuneArtifacts.DetectionRuleFields(key, null).ToDictionary(f => f.Key, f => f.Value);
        Assert.Equal("'exists'", fields["detectionType"]);
        Assert.Equal("'notConfigured'", fields["operator"]);
        Assert.Equal("$null", fields["detectionValue"]);
        Assert.Equal("''", fields["valueName"]);

        fields = IntuneArtifacts.DetectionRuleFields(script, "Detection.ps1").ToDictionary(f => f.Key, f => f.Value);
        Assert.Equal("'#microsoft.graph.win32LobAppPowerShellScriptDetection'", fields["'@odata.type'"]);
        Assert.Equal("$true", fields["runAs32Bit"]);
        Assert.Equal("Get-FileContent 'Detection.ps1'", fields["scriptContent"]);
    }

    [Fact]
    public async Task ANewVersionSupersedesTheEarlierOneInThisTenantAndTakesItsAssignments()
    {
        const string earlier = "5aebf22d-5389-427e-b2a2-a47f3947287a";
        const string otherTenant = "9e36db01-0b4a-4b19-8865-fffd69c17009";
        var folder = await IntuneFolder(GeneratorTests.RichProject(), buildId: Guid.Parse("11111111-2222-3333-4444-555555555555"));
        var graph = new FakeGraph();
        graph.Existing[earlier] = ("Contoso Agent", "2.4.0",
        [
            new Hashtable
            {
                ["id"] = "a1",
                ["intent"] = "required",
                ["source"] = "direct",
                ["target"] = new Hashtable { ["@odata.type"] = "#microsoft.graph.groupAssignmentTarget", ["groupId"] = "g-required" },
                ["settings"] = new Hashtable { ["@odata.type"] = "#microsoft.graph.win32LobAppAssignmentSettings", ["notifications"] = "hideAll" },
            },
            new Hashtable
            {
                ["id"] = "a2",
                ["intent"] = "available",
                ["target"] = new Hashtable
                {
                    ["@odata.type"] = "#microsoft.graph.groupAssignmentTarget",
                    ["groupId"] = "g-available",
                    ["deviceAndAppManagementAssignmentFilterId"] = "f-1",
                    ["deviceAndAppManagementAssignmentFilterType"] = "include",
                },
            },
            new Hashtable
            {
                ["id"] = "a3",
                ["intent"] = "available",
                ["target"] = new Hashtable { ["@odata.type"] = "#microsoft.graph.exclusionGroupAssignmentTarget", ["groupId"] = "g-excluded" },
            },
        ]);

        Run(graph, Path.Combine(folder, "Publish-IntuneApp.ps1"), $"-SupersedeAppId '{otherTenant},{earlier}' -CopyAssignments");

        Assert.Equal("1", graph.CommittedVersion);
        var relationship = Assert.Single(graph.Relationships!.Value.GetProperty("relationships").EnumerateArray());
        Assert.Equal("#microsoft.graph.mobileAppSupersedence", relationship.GetProperty("@odata.type").GetString());
        Assert.Equal(earlier, relationship.GetProperty("targetId").GetString());
        Assert.Equal("update", relationship.GetProperty("supersedenceType").GetString());

        var copies = Assert.Single(graph.AssignCalls).GetProperty("mobileAppAssignments").EnumerateArray().ToList();
        Assert.Equal(3, copies.Count);
        Assert.All(copies, c => Assert.False(c.TryGetProperty("id", out _) || c.TryGetProperty("source", out _)));
        Assert.Equal("required", copies[0].GetProperty("intent").GetString());
        Assert.Equal("g-required", copies[0].GetProperty("target").GetProperty("groupId").GetString());
        Assert.Equal("hideAll", copies[0].GetProperty("settings").GetProperty("notifications").GetString());
        Assert.False(copies[0].GetProperty("settings").TryGetProperty("autoUpdateSettings", out _));
        Assert.Equal("f-1", copies[1].GetProperty("target").GetProperty("deviceAndAppManagementAssignmentFilterId").GetString());
        Assert.Equal("enabled", copies[1].GetProperty("settings").GetProperty("autoUpdateSettings").GetProperty("autoUpdateSupersededAppsState").GetString());
        Assert.False(copies[2].TryGetProperty("settings", out _));

        var result = PublishResult.Read(Path.Combine(folder, IntunePublisher.ResultName))!;
        Assert.True(result.Succeeded);
        Assert.Equal(Guid.Parse("11111111-2222-3333-4444-555555555555"), result.BuildId);
        Assert.Equal("tenant-1", result.TenantId);
        Assert.Equal("app-1", result.AppId);
        Assert.Equal(IntuneArtifacts.DisplayName(GeneratorTests.RichProject()), result.DisplayName);
        Assert.Equal(earlier, result.SupersededAppId);
        Assert.Equal("Contoso Agent", result.SupersededDisplayName);
        Assert.Equal("2.4.0", result.SupersededVersion);
        Assert.Equal("update", result.SupersedenceType);
        Assert.Equal(3, result.AssignmentsCopied);
        Assert.Empty(result.Warnings);
        Assert.NotNull(result.Published);
    }

    [Fact]
    public async Task ReplacingAskedForAnUninstallFirstAndAMissingEarlierVersionOnlyWarns()
    {
        const string earlier = "5aebf22d-5389-427e-b2a2-a47f3947287a";
        var folder = await IntuneFolder(GeneratorTests.RichProject());
        var graph = new FakeGraph();
        graph.Existing[earlier] = ("Contoso Agent", "2.4.0", []);

        Run(graph, Path.Combine(folder, "Publish-IntuneApp.ps1"), $"-SupersedeAppId '{earlier}' -UninstallPreviousVersion -CopyAssignments");

        Assert.Equal("replace", Assert.Single(graph.Relationships!.Value.GetProperty("relationships").EnumerateArray()).GetProperty("supersedenceType").GetString());
        Assert.Empty(graph.AssignCalls);
        var replaced = PublishResult.Read(Path.Combine(folder, IntunePublisher.ResultName))!;
        Assert.Equal("replace", replaced.SupersedenceType);
        Assert.Equal(["'Contoso Agent' has no assignments to copy."], replaced.Warnings);

        var gone = new FakeGraph();
        Run(gone, Path.Combine(folder, "Publish-IntuneApp.ps1"), $"-SupersedeAppId '{earlier}' -CopyAssignments");

        Assert.Equal("1", gone.CommittedVersion);
        Assert.False(gone.Deleted);
        Assert.Null(gone.Relationships);
        Assert.Empty(gone.AssignCalls);
        var result = PublishResult.Read(Path.Combine(folder, IntunePublisher.ResultName))!;
        Assert.True(result.Succeeded);
        Assert.Equal(string.Empty, result.SupersededAppId);
        Assert.Contains("isn't in this tenant", Assert.Single(result.Warnings));
    }

    [Theory]
    [InlineData(9, true)]
    [InlineData(10, false)]
    public async Task AFullChainOfVersionsSaysWhatToDoInIntune(int superseded, bool isLinked)
    {
        const string earlier = "5aebf22d-5389-427e-b2a2-a47f3947287a";
        var folder = await IntuneFolder(GeneratorTests.RichProject());
        var graph = new FakeGraph { SupersedingAppCount = superseded };
        graph.Existing[earlier] = ("Contoso Agent", "2.4.0", []);

        Run(graph, Path.Combine(folder, "Publish-IntuneApp.ps1"), $"-SupersedeAppId '{earlier}'");

        var result = PublishResult.Read(Path.Combine(folder, IntunePublisher.ResultName))!;
        Assert.True(result.Succeeded);
        Assert.Equal(isLinked ? earlier : string.Empty, result.SupersededAppId);
        if (isLinked)
        {
            Assert.Empty(result.Warnings);
        }
        else
        {
            var warning = Assert.Single(result.Warnings);
            Assert.Contains("already linked to 10 other versions. Intune links 11 apps at most.", warning);
            Assert.Contains("add 'Contoso Agent' 2.4.0 under Supersedence", warning);
        }
    }

    [Fact]
    public async Task AssignmentsAreCopiedUnchangedWhenIntuneRefusesAutoUpdate()
    {
        const string earlier = "5aebf22d-5389-427e-b2a2-a47f3947287a";
        var folder = await IntuneFolder(GeneratorTests.RichProject());
        var graph = new FakeGraph { RejectAutoUpdate = true };
        graph.Existing[earlier] = ("Contoso Agent", "2.4.0",
        [
            new Hashtable { ["intent"] = "available", ["target"] = new Hashtable { ["@odata.type"] = "#microsoft.graph.allLicensedUsersAssignmentTarget" } },
        ]);

        Run(graph, Path.Combine(folder, "Publish-IntuneApp.ps1"), $"-SupersedeAppId '{earlier}' -CopyAssignments");

        var copy = Assert.Single(Assert.Single(graph.AssignCalls).GetProperty("mobileAppAssignments").EnumerateArray());
        Assert.False(copy.TryGetProperty("settings", out _));
        var result = PublishResult.Read(Path.Combine(folder, IntunePublisher.ResultName))!;
        Assert.Equal(1, result.AssignmentsCopied);
        Assert.Contains("without updating copies people installed from Company Portal", Assert.Single(result.Warnings));
    }

    [Fact]
    public async Task ThePublishWindowRecordsWhyTheScriptCouldNotRun()
    {
        var folder = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(folder, IntunePublisher.ScriptName), """
            param([string]$SupersedeAppId, [switch]$UninstallPreviousVersion, [switch]$CopyAssignments, [string]$ResultPath)
            throw "The script stopped. Packwright passed: $SupersedeAppId $CopyAssignments"
            """);
        var project = GeneratorTests.RichProject();
        project.Publishing.History.Add(new PublishedApp { TenantId = "tenant-1", AppId = "5aebf22d-5389-427e-b2a2-a47f3947287a", BuildId = Guid.NewGuid(), PublishedAt = DateTimeOffset.Now });
        project.Publishing.CopyAssignments = true;
        var resultPath = Path.Combine(folder, "Result's.json");

        var launch = IntunePublisher.CreateLaunch(folder, project, resultPath);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(launch.Command));
        var work = TestPaths.NewTempDirectory();
        StandInGraphModule.AddTo(work, GraphSignIn.ModuleVersion);

        Assert.Equal(1, await StandInGraphModule.RunAsync(launch, work, StandInGraphModule.FoldersIn(work)));
        var result = PublishResult.Read(resultPath)!;
        Assert.False(result.Succeeded);
        Assert.Equal("The script stopped. Packwright passed: 5aebf22d-5389-427e-b2a2-a47f3947287a True", result.Error);
    }

    [Theory]
    [InlineData("2.40.0", null, "2.40.0")]
    [InlineData(null, "2.41.0", "2.41.0")]
    [InlineData("2.25.0", null, "99.0.0")]
    [InlineData(null, null, "99.0.0")]
    public async Task PublishingFindsTheGraphModuleInWindowsPowerShellThenInPowerShell7(string? onModulePath, string? inDocuments, string used)
    {
        var modules = TestPaths.NewTempDirectory();
        if (onModulePath is not null)
        {
            StandInGraphModule.AddTo(modules, onModulePath);
        }

        // Install-Module puts modules here even on a PC whose PSModulePath leaves the folder out.
        var documents = TestPaths.NewTempDirectory();
        if (inDocuments is not null)
        {
            StandInGraphModule.AddTo(Path.Combine(documents, "WindowsPowerShell", "Modules"), inDocuments);
        }

        var programFiles = TestPaths.NewTempDirectory();
        StandInGraphModule.AddTo(Path.Combine(programFiles, "PowerShell", "Modules"), "99.0.0");
        var folder = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(folder, RemovalRemediation.PublishFile), GraphSignIn.Requires + """

            param([string]$ResultPath)
            $version = [string](Get-Module -Name Microsoft.Graph.Authentication).Version
            [System.IO.File]::WriteAllText($ResultPath, (ConvertTo-Json -InputObject @{ scriptId = $version }))
            """);

        var result = await IntunePublisher.RunRemediationAsync(folder, new PackageProject(), (launch, _) => StandInGraphModule.RunAsync(launch, modules, (documents, programFiles)));

        Assert.Null(result.Error);
        Assert.Equal(used, result.ScriptId);
    }

    /// <summary>Publishes on a PC without a working copy of the module, where installing and loading one do what the arguments say.</summary>
    private static async Task<(PublishResult? Result, string[] Calls, string[] Searched)> PublishWithoutTheGraphModuleAsync(string installModule = "", string importModule = "", bool hasCopy = false)
    {
        var folder = TestPaths.NewTempDirectory();
        var (calls, searched) = (Path.Combine(folder, "calls.txt"), Path.Combine(folder, "searched.txt"));
        File.WriteAllText(Path.Combine(folder, RemovalRemediation.PublishFile), """
            param([string]$ResultPath)
            Add-Call 'publish'
            [System.IO.File]::WriteAllText($ResultPath, '{"scriptId":"rem-1"}')
            """);
        var resultPath = Path.Combine(folder, "result.json");
        var launch = IntunePublisher.CreateRemediationLaunch(folder, new PackageProject(), resultPath);
        launch = launch with
        {
            Command = $$"""
                $global:hasCopy = ${{hasCopy}}
                function global:Add-Call([string]$Call) { [System.IO.File]::AppendAllText('{{calls}}', "$Call`n") }
                function global:Get-Module
                {
                    if ($args -notcontains '-ListAvailable') { return }
                    [System.IO.File]::AppendAllText('{{searched}}', $env:PSModulePath.Replace(';', "`n") + "`n")
                    if ($global:hasCopy) { [pscustomobject]@{ Version = [version]'2.40.0'; Path = 'C:\Modules\Graph.psd1'; ModuleBase = 'C:\Modules' } }
                }

                function global:Get-PackageProvider { }
                function global:Install-PackageProvider { Add-Call "provider $args" }
                function global:Install-Module { Add-Call "module $args"; {{installModule}}; $global:hasCopy = $true }
                function global:Import-Module { Add-Call 'import'; {{importModule}} }

                """ + launch.Command,
        };
        await StandInGraphModule.RunAsync(launch, Path.Combine(folder, "Modules"), StandInGraphModule.FoldersIn(folder));
        return (PublishResult.Read(resultPath), File.ReadAllLines(calls), File.ReadAllLines(searched));
    }

    [Fact]
    public async Task PublishingInstallsTheGraphModuleForTheUserWhenThePcHasNoCopy()
    {
        var (result, calls, searched) = await PublishWithoutTheGraphModuleAsync();

        Assert.True(result!.Succeeded);
        Assert.Equal(4, calls.Length);
        Assert.StartsWith("provider -Name NuGet", calls[0]);
        Assert.StartsWith("module -Name Microsoft.Graph.Authentication", calls[1]);
        Assert.All(calls.Take(2), call => Assert.Contains("-Scope CurrentUser -Force", call));
        Assert.Equal(["import", "publish"], calls.Skip(2));
        Assert.All(searched.Where(folder => folder.Length > 0), folder => Assert.True(Path.IsPathFullyQualified(folder), folder));
    }

    [Fact]
    public async Task PublishingSaysWhatToDoWhenTheGraphModuleCannotBeInstalled()
    {
        var (result, calls, _) = await PublishWithoutTheGraphModuleAsync(installModule: "throw 'The PowerShell Gallery is not available.'");

        Assert.DoesNotContain("publish", calls);
        Assert.False(result!.Succeeded);
        Assert.Contains("The PowerShell Gallery is not available.", result.Error);
        Assert.Contains("Install-Module -Name Microsoft.Graph.Authentication -Scope CurrentUser", result.Error);
    }

    [Theory]
    [InlineData("throw 'The PowerShell Gallery is not available.'", "Couldn't install the Microsoft.Graph.Authentication module")]
    [InlineData("", "is installed, but Windows PowerShell can't load it")]
    public async Task PublishingSaysWhyACopyOfTheGraphModuleDoesNotLoad(string installModule, string problem)
    {
        var (result, calls, _) = await PublishWithoutTheGraphModuleAsync(installModule, importModule: "throw 'Blocked by your organisation.'", hasCopy: true);

        Assert.DoesNotContain("publish", calls);
        Assert.Contains(problem, result!.Error);
        Assert.Contains("Version 2.40.0 in C:\\Modules didn't load: Blocked by your organisation.", result.Error);
    }

    [Fact]
    public void ThePublishWindowDoesNotUsePowerShell7sModuleFoldersAndItsCommandFitsOnACommandLine()
    {
        var launch = IntunePublisher.CreateLaunch(@"C:\Packages\Contoso Agent\Intune", GeneratorTests.RichProject(), @"C:\Packages\Contoso Agent\Intune\Publish-Result.json");

        Assert.False(launch.Start.Environment.ContainsKey("PSModulePath"));
        Assert.True(launch.Start.ArgumentList.Sum(a => a.Length + 3) < 20_000);
    }

    [Fact]
    public void ATransientGraphErrorOnUpdateLookupStopsInsteadOfCreatingADuplicateRemediation()
    {
        const string earlier = "6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10";
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var folder = TestPaths.NewTempDirectory();
        var plan = RemovalPlan.For(project);
        RemovalRemediation.WriteTo(folder, project, plan);
        var script = Path.Combine(folder, RemovalRemediation.PublishFile);

        foreach (var message in new[] { "TooManyRequests: 429 throttled", "ServiceUnavailable: 503", "Forbidden: 403 missing scope" })
        {
            var graph = new FakeGraph { GetScriptError = message };
            var error = Assert.ThrowsAny<RuntimeException>(() => Run(graph, script, $"-UpdateScriptId '{earlier}'"));

            Assert.Contains(message, error.Message);
            Assert.Null(graph.HealthScript);
            Assert.Null(graph.PatchedScript);

            var result = PublishResult.Read(Path.Combine(folder, IntunePublisher.ResultName))!;
            Assert.False(result.Succeeded);
            Assert.Contains(message, result.Error);
        }
    }

    [Fact]
    public void OversizedRemediationScriptsAreRejectedBeforeUploadAndPublisherFallsBackToCompanyName()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Intune.Developer = string.Empty;
        project.Toolkit.CompanyName = "Contoso Packaging";
        var plan = RemovalPlan.For(project);
        var scriptText = RemovalRemediation.PublishScript(project, plan);
        Assert.Contains("publisher = 'Contoso Packaging'", scriptText);

        var folder = TestPaths.NewTempDirectory();
        RemovalRemediation.WriteTo(folder, project, plan);
        File.WriteAllBytes(Path.Combine(folder, RemovalRemediation.RemediationFile), new byte[RemovalRemediation.MaxScriptBytes + 1]);

        var graph = new FakeGraph();
        var error = Assert.ThrowsAny<RuntimeException>(() => Run(graph, Path.Combine(folder, RemovalRemediation.PublishFile)));

        Assert.Contains("200 KB", error.Message);
        Assert.Null(graph.HealthScript);
    }

    [Fact]
    public void RelativeResultPathResolvesAgainstThePowerShellWorkingDirectory()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var folder = TestPaths.NewTempDirectory();
        var workDir = TestPaths.NewTempDirectory();
        var plan = RemovalPlan.For(project);
        RemovalRemediation.WriteTo(folder, project, plan);

        var graph = new FakeGraph();
        Run(graph, Path.Combine(folder, RemovalRemediation.PublishFile), "-ResultPath 'nested\\custom-result.json'", workingDirectory: workDir);

        var written = PublishResult.Read(Path.Combine(workDir, "nested", "custom-result.json"));
        Assert.NotNull(written);
        Assert.True(written.Succeeded);
        Assert.Equal("script-1", written.ScriptId);
    }

    // ------------------------------------------------------------------ helpers

    private static readonly byte[] FakeIcon = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    /// <summary>An Intune folder as a build writes it, with a package of about <paramref name="contentBytes"/> of random data.</summary>
    private static async Task<string> IntuneFolder(PackageProject project, int contentBytes = 1024, bool icon = false, Guid? buildId = null)
    {
        var source = TestPaths.NewTempDirectory();
        File.WriteAllBytes(Path.Combine(source, IntuneArtifacts.SetupFile), [0x4D, 0x5A]);
        File.WriteAllBytes(Path.Combine(source, "payload.bin"), RandomBytes(contentBytes));
        var folder = TestPaths.NewTempDirectory();
        var created = await IntuneWinPacker.CreateAsync(source, IntuneArtifacts.SetupFile, folder, "Contoso Agent");
        File.Move(created, Path.Combine(folder, PackageFile));
        if (icon)
        {
            File.WriteAllBytes(Path.Combine(folder, "Icon.png"), FakeIcon);
        }

        File.WriteAllText(Path.Combine(folder, "Publish-IntuneApp.ps1"), IntuneArtifacts.PublishScript(project, PackageFile, null, icon ? "Icon.png" : null, buildId), new UTF8Encoding(true));
        return folder;
    }

    private static byte[] RandomBytes(int count) => System.Security.Cryptography.RandomNumberGenerator.GetBytes(count);

    private static byte[] ReadEntry(ZipArchive archive, string name)
    {
        using var stream = archive.GetEntry(name)!.Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static void Run(FakeGraph graph, string script, string arguments = "", string? workingDirectory = null)
    {
        // Windows PowerShell sends each call through a pipe as a line of JSON, and gets the answer the same way.
        var name = $"packwright-tests-{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var finished = new CancellationTokenSource();
        var answering = Task.Run(() => AnswerAsync(graph, pipe, finished.Token));
        try
        {
            StandInGraphModule.RunScript(script, arguments, $$"""
                $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', '{{name}}', [System.IO.Pipes.PipeDirection]::InOut)
                $pipe.Connect(30000)
                $reader = [System.IO.StreamReader]::new($pipe)
                $writer = [System.IO.StreamWriter]::new($pipe)
                $writer.AutoFlush = $true
                Add-Type -AssemblyName System.Web.Extensions
                $json = [System.Web.Script.Serialization.JavaScriptSerializer]::new()

                # The real module answers with hashtables.
                function ConvertTo-Answer($Value)
                {
                    if ($Value -is [System.Collections.IDictionary])
                    {
                        $table = @{}
                        foreach ($key in $Value.Keys) { $table[$key] = ConvertTo-Answer $Value[$key] }
                        return $table
                    }

                    if ($Value -is [array]) { return , @($Value | ForEach-Object { ConvertTo-Answer $_ }) }
                    $Value
                }

                function Send-Call($Call)
                {
                    $writer.WriteLine((ConvertTo-Json -InputObject $Call -Compress))
                    $answer = $json.DeserializeObject($reader.ReadLine())
                    if ($answer['error']) { throw $answer['error'] }
                    ConvertTo-Answer $answer['value']
                }

                function Connect-MgGraph([string[]]$Scopes, [string]$TenantId, [string]$ClientId, [string]$ContextScope, [switch]$UseDeviceCode, [switch]$NoWelcome)
                {
                    Send-Call @{ call = 'signIn'; scopes = $Scopes; parameters = [string[]]$PSBoundParameters.Keys }
                }

                function Get-MgContext { [pscustomobject]@{ Account = 'admin@contoso.onmicrosoft.com'; TenantId = 'tenant-1' } }

                function Invoke-MgGraphRequest([string]$Method, [string]$Uri, $Body, [string]$ContentType)
                {
                    Send-Call @{ call = 'request'; method = $Method; uri = $Uri; body = [string]$Body }
                }

                function Invoke-WebRequest([string]$Uri, [string]$Method, [hashtable]$Headers, [byte[]]$Body, [string]$ContentType, [switch]$UseBasicParsing)
                {
                    $file = "$PSScriptRoot\block.bin"
                    [System.IO.File]::WriteAllBytes($file, $Body)
                    Send-Call @{ call = 'blob'; uri = $Uri; file = $file }
                }

                function Start-Sleep([int]$Seconds) { }
                """, workingDirectory: workingDirectory);
        }
        finally
        {
            finished.Cancel();
            Task.WaitAny(answering);
        }
    }

    private static async Task AnswerAsync(FakeGraph graph, NamedPipeServerStream pipe, CancellationToken finished)
    {
        await pipe.WaitForConnectionAsync(finished);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        while (await reader.ReadLineAsync(finished) is { } line)
        {
            object answer;
            try
            {
                using var sent = JsonDocument.Parse(line);
                string Text(string name) => sent.RootElement.GetProperty(name).GetString()!;
                string[] List(string name) => sent.RootElement.GetProperty(name).EnumerateArray().Select(v => v.GetString()!).ToArray();
                object? value = null;
                switch (Text("call"))
                {
                    case "signIn":
                        graph.SignIn(List("scopes"), List("parameters"));
                        break;
                    case "blob":
                        graph.Blob(Text("uri"), File.ReadAllBytes(Text("file")));
                        break;
                    default:
                        value = graph.Request(Text("method"), Text("uri"), Text("body"));
                        break;
                }

                answer = new { value };
            }
            catch (Exception ex)
            {
                answer = new { error = ex.Message };
            }

            await writer.WriteLineAsync(JsonSerializer.Serialize(answer));
        }
    }

    /// <summary>Answers the requests the publish scripts make, as Intune does, and keeps what they send.</summary>
    public sealed class FakeGraph
    {
        private const string Graph = "https://graph.microsoft.com/beta/";
        private const string AppPath = "deviceAppManagement/mobileApps/app-1";
        private const string FilePath = AppPath + "/microsoft.graph.win32LobApp/contentVersions/1/files/file-1";
        private readonly Dictionary<string, byte[]> _blocks = [];
        private string _uploadState = string.Empty;

        public string CommitResult { get; init; } = "commitFileSuccess";
        public int BlockFailures { get; set; }

        public string[] Scopes { get; private set; } = [];
        public string[] SignInParameters { get; private set; } = [];
        public JsonElement? App { get; private set; }
        public JsonElement? ContentFile { get; private set; }
        public JsonElement? Commit { get; private set; }
        public JsonElement? HealthScript { get; private set; }

        /// <summary>Remediations already in the tenant, by ID.</summary>
        public HashSet<string> ExistingScripts { get; } = [];

        /// <summary>When set, GET on a remediation script fails with this message instead of NotFound.</summary>
        public string? GetScriptError { get; init; }

        public string? PatchedScript { get; private set; }
        public List<string> CategoryLinks { get; } = [];
        public int BlocksSent { get; private set; }
        public byte[] Uploaded { get; private set; } = [];
        public string? CommittedVersion { get; private set; }
        public bool Deleted { get; private set; }

        /// <summary>Apps already in the tenant, by ID, with their assignments.</summary>
        public Dictionary<string, (string Name, string Version, Hashtable[] Assignments)> Existing { get; } = [];

        /// <summary>Refuses assignments that turn on auto-update, as an older service might.</summary>
        public bool RejectAutoUpdate { get; init; }

        /// <summary>How many versions each existing app supersedes. Intune links 11 apps at most.</summary>
        public int SupersedingAppCount { get; init; }

        public JsonElement? Relationships { get; private set; }
        public List<JsonElement> AssignCalls { get; } = [];

        public void SignIn(string[] scopes, string[] parameters)
        {
            Scopes = scopes;
            SignInParameters = parameters;
        }

        public object? Request(string method, string uri, string? body)
        {
            Assert.StartsWith(Graph, uri);
            var path = uri[Graph.Length..];
            JsonElement Json() => JsonDocument.Parse(body!).RootElement.Clone();
            switch (method, path)
            {
                case ("GET", "deviceManagement/roleScopeTags"):
                    return List(("0", "Default"), ("7", "Contoso"));
                case ("GET", "deviceAppManagement/mobileAppCategories"):
                    return List(("c1", "Business")).Also("@odata.nextLink", Graph + "deviceAppManagement/mobileAppCategories?$skiptoken=2");
                case ("GET", "deviceAppManagement/mobileAppCategories?$skiptoken=2"):
                    return List(("c2", "Productivity"));
                case ("POST", "deviceAppManagement/mobileApps"):
                    App = Json();
                    return new Hashtable { ["id"] = "app-1", ["displayName"] = App.Value.GetProperty("displayName").GetString() };
                case ("POST", AppPath + "/categories/$ref"):
                    CategoryLinks.Add(Json().GetProperty("@odata.id").GetString()!);
                    return null;
                case ("POST", AppPath + "/microsoft.graph.win32LobApp/contentVersions"):
                    return new Hashtable { ["id"] = "1" };
                case ("POST", AppPath + "/microsoft.graph.win32LobApp/contentVersions/1/files"):
                    ContentFile = Json();
                    _uploadState = "azureStorageUriRequestPending";
                    return new Hashtable { ["id"] = "file-1", ["uploadState"] = _uploadState };
                case ("GET", FilePath):
                    _uploadState = _uploadState switch
                    {
                        "azureStorageUriRequestPending" => "azureStorageUriRequestSuccess",
                        "commitFilePending" => CommitResult,
                        _ => _uploadState,
                    };
                    return new Hashtable { ["uploadState"] = _uploadState, ["azureStorageUri"] = "https://contoso.blob.core.windows.net/upload/file-1?sv=2024&sig=abc" };
                case ("POST", FilePath + "/commit"):
                    Commit = Json();
                    _uploadState = "commitFilePending";
                    return null;
                case ("PATCH", AppPath):
                    CommittedVersion = Json().GetProperty("committedContentVersion").GetString();
                    return null;
                case ("DELETE", AppPath):
                    Deleted = true;
                    return null;
                case ("POST", AppPath + "/updateRelationships"):
                    if (SupersedingAppCount + 2 > 11)
                    {
                        throw new InvalidOperationException("BadRequest: The app relationship graph exceeds the maximum size.");
                    }

                    Relationships = Json();
                    return null;
                case ("POST", AppPath + "/assign"):
                    if (RejectAutoUpdate && body!.Contains("autoUpdateSettings", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("BadRequest: autoUpdateSettings isn't supported.");
                    }

                    // The only property this type has in the published schema of Microsoft Graph.
                    foreach (var update in Json().GetProperty("mobileAppAssignments").EnumerateArray()
                        .Where(a => a.TryGetProperty("settings", out var s) && s.TryGetProperty("autoUpdateSettings", out _)).Select(a => a.GetProperty("settings").GetProperty("autoUpdateSettings")))
                    {
                        Assert.Equal(["@odata.type", "autoUpdateSupersededAppsState"], update.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
                    }

                    AssignCalls.Add(Json());
                    return null;
                case ("GET", var other) when other.StartsWith("deviceAppManagement/mobileApps/", StringComparison.Ordinal):
                    var parts = other["deviceAppManagement/mobileApps/".Length..].Split('/');
                    if (!Existing.TryGetValue(parts[0], out var existing))
                    {
                        throw new InvalidOperationException("NotFound: Resource not found.");
                    }

                    return parts.Length == 2 && parts[1] == "assignments"
                        ? new Hashtable { ["value"] = existing.Assignments }
                        : new Hashtable { ["@odata.type"] = "#microsoft.graph.win32LobApp", ["id"] = parts[0], ["displayName"] = existing.Name, ["displayVersion"] = existing.Version, ["supersedingAppCount"] = SupersedingAppCount, ["supersededAppCount"] = 0 };
                case ("GET", var scriptPath) when scriptPath.StartsWith("deviceManagement/deviceHealthScripts/", StringComparison.Ordinal):
                    if (GetScriptError is not null)
                    {
                        throw new InvalidOperationException(GetScriptError);
                    }

                    var scriptId = scriptPath["deviceManagement/deviceHealthScripts/".Length..];
                    return ExistingScripts.Contains(scriptId)
                        ? new Hashtable { ["id"] = scriptId, ["displayName"] = "Remove Notes" }
                        : throw new InvalidOperationException("NotFound: Resource not found.");
                case ("PATCH", var scriptPath) when scriptPath.StartsWith("deviceManagement/deviceHealthScripts/", StringComparison.Ordinal):
                    HealthScript = Json();
                    PatchedScript = scriptPath["deviceManagement/deviceHealthScripts/".Length..];
                    return null;
                case ("POST", "deviceManagement/deviceHealthScripts"):
                    HealthScript = Json();
                    return new Hashtable { ["id"] = "script-1", ["displayName"] = HealthScript.Value.GetProperty("displayName").GetString() };
                default:
                    throw new InvalidOperationException($"Unexpected request: {method} {path}");
            }
        }

        public void Blob(string uri, byte[] body)
        {
            Assert.StartsWith("https://contoso.blob.core.windows.net/upload/file-1?sv=2024&sig=abc&comp=", uri);
            var query = uri[(uri.IndexOf('?') + 1)..].Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            if (query["comp"] == "block")
            {
                if (BlockFailures > 0)
                {
                    BlockFailures--;
                    throw new InvalidOperationException("The connection was reset.");
                }

                // The script fills the same buffer for every block, as it may once the block is sent.
                _blocks[query["blockid"]] = body.ToArray();
                BlocksSent++;
                return;
            }

            Assert.Equal("blocklist", query["comp"]);
            var ids = XDocument.Parse(Encoding.UTF8.GetString(body)).Root!.Elements("Latest").Select(e => e.Value);
            Uploaded = ids.SelectMany(id => _blocks[id]).ToArray();
        }

        private static Hashtable List(params (string Id, string Name)[] items) => new()
        {
            ["value"] = items.Select(i => new Hashtable { ["id"] = i.Id, ["displayName"] = i.Name }).ToArray(),
        };
    }
}

internal static class HashtableExtensions
{
    public static Hashtable Also(this Hashtable table, string key, object value)
    {
        table[key] = value;
        return table;
    }
}
