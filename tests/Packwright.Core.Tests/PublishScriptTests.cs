using System.Collections;
using System.IO.Compression;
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
        Assert.Equal(["Scopes", "NoWelcome"], graph.SignInParameters);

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
        Assert.Equal("26200", requirement.GetProperty("detectionValue").GetString());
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
        Assert.Equal(["Scopes", "NoWelcome"], graph.SignInParameters);
        var package = graph.HealthScript!.Value;
        Assert.Equal(plan.DisplayName, package.GetProperty("displayName").GetString());
        Assert.Equal(Convert.ToBase64String(File.ReadAllBytes(Path.Combine(folder, RemovalRemediation.DetectionFile))), package.GetProperty("detectionScriptContent").GetString());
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
            Assert.Contains("param ()", script);
            Assert.DoesNotContain("TenantId", script, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ClientId", script, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DeviceCode", script, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ThePublishScriptNoLongerNeedsTheIntuneWin32AppModule()
    {
        var script = IntuneArtifacts.PublishScript(GeneratorTests.RichProject(), PackageFile, null, null);

        Assert.DoesNotContain("IntuneWin32App", script);
        Assert.DoesNotContain("Connect-MSIntuneGraph", script);
        Assert.Contains("Connect-MgGraph -Scopes 'DeviceManagementApps.ReadWrite.All' -NoWelcome", script);
    }

    [Theory]
    [InlineData("W11_23H2", "Windows11_23H2")]
    [InlineData("W11_22H2", "Windows11_22H2")]
    [InlineData("W10_22H2", "Windows10_22H2")]
    [InlineData("W10_21H2", "Windows10_21H2")]
    [InlineData("W10_21H1", "21H1")]
    [InlineData("W10_20H2", "2H20")]
    [InlineData("W10_1607", "1607")]
    public void ThePublishScriptGivesIntuneTheMinimumWindowsReleaseAsItStoresIt(string release, string intuneValue)
    {
        var project = GeneratorTests.RichProject();
        project.Detection.Requirements.MinimumWindowsRelease = release;

        var script = IntuneArtifacts.PublishScript(project, PackageFile, null, null);

        Assert.Contains($"    minimumSupportedWindowsRelease = '{intuneValue}'", script);
        Assert.DoesNotContain("requirementRules", script);
    }

    [Theory]
    [InlineData("W11_24H2", 26100)]
    [InlineData("W11_25H2", 26200)]
    [InlineData("W11_26H2", 26300)]
    public void ReleasesIntuneRefusesAsAMinimumAreSentAs23H2WithARequirementOnTheWindowsBuild(string release, int build)
    {
        var project = GeneratorTests.RichProject();
        project.Detection.Requirements.MinimumWindowsRelease = release;

        var script = IntuneArtifacts.PublishScript(project, PackageFile, null, null);

        Assert.Contains("    minimumSupportedWindowsRelease = 'Windows11_23H2'", script);
        Assert.Contains("'#microsoft.graph.win32LobAppPowerShellScriptRequirement'", script);
        Assert.Contains($"            detectionValue = '{build}'", script);
        Assert.Contains($"so a requirement script checks for {RequirementSettings.WindowsReleaseTitle(release)}", script);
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

    // ------------------------------------------------------------------ helpers

    private static readonly byte[] FakeIcon = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    /// <summary>An Intune folder as a build writes it, with a package of about <paramref name="contentBytes"/> of random data.</summary>
    private static async Task<string> IntuneFolder(PackageProject project, int contentBytes = 1024, bool icon = false)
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

        File.WriteAllText(Path.Combine(folder, "Publish-IntuneApp.ps1"), IntuneArtifacts.PublishScript(project, PackageFile, null, icon ? "Icon.png" : null), new UTF8Encoding(true));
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

    private static void Run(FakeGraph graph, string script)
    {
        var module = Path.Combine(TestPaths.NewTempDirectory(), "Microsoft.Graph.Authentication");
        Directory.CreateDirectory(module);
        File.WriteAllText(Path.Combine(module, "Microsoft.Graph.Authentication.psd1"), $$"""
            @{ RootModule = 'Microsoft.Graph.Authentication.psm1'; ModuleVersion = '{{GraphSignIn.ModuleVersion}}'; FunctionsToExport = '*' }
            """);
        File.WriteAllText(Path.Combine(module, "Microsoft.Graph.Authentication.psm1"), """
            function Connect-MgGraph([string[]]$Scopes, [string]$TenantId, [string]$ClientId, [switch]$UseDeviceCode, [switch]$NoWelcome)
            {
                $global:graph.SignIn($Scopes, [string[]]$PSBoundParameters.Keys)
            }

            function Get-MgContext { [pscustomobject]@{ Account = 'admin@contoso.onmicrosoft.com' } }

            function Invoke-MgGraphRequest([string]$Method, [string]$Uri, $Body, [string]$ContentType)
            {
                $global:graph.Request($Method, $Uri, [string]$Body)
            }
            """);

        var state = InitialSessionState.CreateDefault2();
        state.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;

        using var ps = PowerShell.Create(state);
        ps.Runspace.SessionStateProxy.SetVariable("graph", graph);
        ps.AddScript($$"""
            Import-Module -Name '{{Path.Combine(module, "Microsoft.Graph.Authentication.psd1")}}'
            function global:Invoke-WebRequest([string]$Uri, [string]$Method, [hashtable]$Headers, [byte[]]$Body, [string]$ContentType, [switch]$UseBasicParsing)
            {
                $global:graph.Blob($Uri, $Body)
            }

            function global:Start-Sleep([int]$Seconds) {}
            & '{{script}}'
            """);
        ps.Invoke();
        Assert.Empty(ps.Streams.Error.Select(e => e.ToString()));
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
        public List<string> CategoryLinks { get; } = [];
        public int BlocksSent { get; private set; }
        public byte[] Uploaded { get; private set; } = [];
        public string? CommittedVersion { get; private set; }
        public bool Deleted { get; private set; }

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
