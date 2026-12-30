using System.Management.Automation;
using System.Management.Automation.Language;
using System.Text;
using System.Text.Json;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>What Intune and each toolkit version need from the generated scripts and the commands Intune runs.</summary>
public class PlatformScriptTests
{
    private const string Toolkit42 = "4.2.0-rc2";

    // ================================================================== Restart prompt

    private static RestartPromptOptions FullRestartPrompt() => new()
    {
        Enabled = true,
        CountdownSeconds = 600,
        CountdownNoHideSeconds = 60,
        SilentRestart = true,
        SilentCountdownSeconds = 30,
        AllowCancel = true,
        NoForceCloseApps = true,
        PersistPrompt = true,
        ShutdownReasonText = "Contoso Agent needs a restart",
    };

    [Fact]
    public void On42OneRestartPromptCallAlsoCoversDeploymentsWithoutPrompts()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Experience.RestartPrompt = new RestartPromptOptions { Enabled = true, CountdownSeconds = 600, SilentRestart = true, SilentCountdownSeconds = 30 };

        var script = ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = Toolkit42 });

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains("    Show-ADTInstallationRestartPrompt -CountdownSeconds 600 -CountdownNoHideSeconds 60 -SilentRestart -SilentCountdownSeconds 30\r\n", script.ReplaceLineEndings("\r\n"));
        Assert.DoesNotContain("$adtSession.IsSilent()", script);
    }

    [Fact]
    public void On42EachRestartPromptParameterIsGivenOnce()
    {
        var (parameters, silent) = ScriptGenerator.RestartPromptParameters(FullRestartPrompt(), Toolkit42);

        Assert.Null(silent);
        Assert.Equal(
            ["CountdownSeconds", "CountdownNoHideSeconds", "AllowCancel", "NoForceCloseApps", "PersistPrompt", "ShutdownReasonText", "SilentRestart", "SilentCountdownSeconds"],
            parameters.Select(p => p.Name));
    }

    [Fact]
    public void On41TheRestartPromptKeepsACallForEachCase()
    {
        var restart = new RestartPromptOptions { Enabled = true, CountdownSeconds = 600, SilentRestart = true, SilentCountdownSeconds = 30 };

        Assert.Equal(
            [
                "if ($adtSession.IsSilent())",
                "{",
                "    Show-ADTInstallationRestartPrompt -SilentRestart -SilentCountdownSeconds 30",
                "}",
                "else",
                "{",
                "    Show-ADTInstallationRestartPrompt -CountdownSeconds 600 -CountdownNoHideSeconds 60",
                "}",
            ],
            ScriptGenerator.RestartPromptLines(restart, "4.1.8"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TheRestartPromptOf42FitsTheToolkitAndImportsBackTheSame(bool noCountdown, bool plain)
    {
        var restart = plain ? new RestartPromptOptions { Enabled = true, SilentRestart = true } : FullRestartPrompt();
        restart.NoCountdown = noCountdown;
        if (noCountdown)
        {
            restart.CountdownSeconds = restart.CountdownNoHideSeconds = null;
        }

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Experience.RestartPrompt = restart;
        var catalog = RestartPromptCatalog42();

        var check = catalog.Check("Show-ADTInstallationRestartPrompt", ScriptGenerator.RestartPromptParameters(restart, catalog.ToolkitVersion).Dialog.Select(p => p.Name));
        Assert.True(check.IsValid, check.Message);
        Assert.DoesNotContain(
            ProjectValidator.Validate(project, checkFilesOnDisk: false, catalog: catalog, toolkitVersion: Toolkit42),
            i => i.Message.StartsWith("Restart prompt", StringComparison.Ordinal));

        var imported = ScriptImporter.ImportText(ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = Toolkit42 }));
        Assert.Equal(JsonSerializer.Serialize(restart), JsonSerializer.Serialize(imported.Project.Experience.RestartPrompt));
    }

    /// <summary>The restart prompt with the parameter sets it has in 4.2.0-rc2.</summary>
    private static PsadtCommandCatalog RestartPromptCatalog42()
    {
        var folder = TestPaths.NewTempDirectory();
        var module = Directory.CreateDirectory(Path.Combine(folder, "PSAppDeployToolkit")).FullName;
        File.WriteAllText(Path.Combine(module, "PSAppDeployToolkit.psd1"), """
            @{
                ModuleVersion = '4.2.0'
                PrivateData = @{ PSData = @{ Prerelease = 'rc2' } }
                FunctionsToExport = @('Show-ADTInstallationRestartPrompt')
            }
            """);
        File.WriteAllText(Path.Combine(module, "PSAppDeployToolkit.psm1"), """
            function Show-ADTInstallationRestartPrompt {
                [CmdletBinding(DefaultParameterSetName = 'InteractiveCountdown')]
                param(
                    [Parameter(ParameterSetName = 'InteractiveCountdown')]
                    [Parameter(ParameterSetName = 'InteractiveCountdownAllowSilentRestart')]
                    [Alias('Countdown', 'CountdownSeconds')][timespan]$InteractiveCountdown,
                    [Parameter(ParameterSetName = 'InteractiveCountdown')]
                    [Parameter(ParameterSetName = 'InteractiveCountdownAllowSilentRestart')]
                    [Alias('CountdownNoHide', 'CountdownNoHideSeconds')][timespan]$InteractiveCountdownNoHide,
                    [Parameter(Mandatory = $true, ParameterSetName = 'NoInteractiveCountdown')]
                    [Parameter(Mandatory = $true, ParameterSetName = 'NoInteractiveCountdownAllowSilentRestart')]
                    [Alias('NoCountdown')][switch]$NoInteractiveCountdown,
                    [Parameter(Mandatory = $true, ParameterSetName = 'InteractiveCountdownAllowSilentRestart')]
                    [Parameter(Mandatory = $true, ParameterSetName = 'NoInteractiveCountdownAllowSilentRestart')]
                    [Alias('SilentRestart')][switch]$AllowSilentRestart,
                    [Parameter(ParameterSetName = 'InteractiveCountdownAllowSilentRestart')]
                    [Parameter(ParameterSetName = 'NoInteractiveCountdownAllowSilentRestart')]
                    [Alias('SilentCountdownSeconds')][timespan]$SilentCountdown,
                    [string]$ShutdownReasonText,
                    [switch]$NoForceCloseApps,
                    [switch]$AllowCancel,
                    [switch]$PersistPrompt
                )
            }
            """);
        var catalog = PsadtCommandCatalog.ForToolkit(folder);
        Assert.Equal(Toolkit42, catalog.ToolkitVersion);
        return catalog;
    }

    // ================================================================== 32-bit PowerShell

    [Theory]
    [InlineData("powershell -File Invoke-AppDeployToolkit.ps1", true)]
    [InlineData("  PowerShell.exe -ExecutionPolicy Bypass -File \".\\Invoke-AppDeployToolkit.ps1\" -DeploymentType Install", true)]
    [InlineData("\"powershell.exe\" -File invoke-appdeploytoolkit.ps1", true)]
    [InlineData(@"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe -File Invoke-AppDeployToolkit.ps1", true)]
    [InlineData(@"""C:\Windows\SysWOW64\WindowsPowerShell\v1.0\powershell.exe"" -File Invoke-AppDeployToolkit.ps1", true)]
    [InlineData(@"%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe -File Invoke-AppDeployToolkit.ps1", false)]
    [InlineData("powershell.exe -Command \"& $env:SystemRoot\\Sysnative\\WindowsPowerShell\\v1.0\\powershell.exe -File .\\Invoke-AppDeployToolkit.ps1\"", false)]
    [InlineData("pwsh.exe -File Invoke-AppDeployToolkit.ps1", false)]
    [InlineData("powershell.exe -File Register-Printer32.ps1", false)]
    [InlineData("Invoke-AppDeployToolkit.exe -DeploymentType Install", false)]
    [InlineData("", false)]
    public void ACommandThatRunsTheDeploymentIn32BitPowerShellIsPointedOut(string command, bool flagged)
    {
        foreach (var uninstall in new[] { false, true })
        {
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            if (uninstall)
            {
                project.Intune.UninstallCommandOverride = command;
            }
            else
            {
                project.Intune.InstallCommandOverride = command;
            }

            foreach (var (version, severity, text) in new[]
            {
                ("4.1.8", IssueSeverity.Warning, "so the deployment runs in 32-bit PowerShell."),
                (Toolkit42, IssueSeverity.Error, "which PSAppDeployToolkit 4.2 refuses."),
            })
            {
                var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false, toolkitVersion: version)
                    .Where(i => i.Message.Contains("32-bit process", StringComparison.Ordinal)).ToList();
                if (!flagged)
                {
                    Assert.Empty(issues);
                    continue;
                }

                var issue = Assert.Single(issues);
                Assert.Equal(severity, issue.Severity);
                Assert.Equal(IssueArea.Intune, issue.Area);
                Assert.Equal($"{(uninstall ? "Uninstall" : "Install")} command: Intune starts powershell.exe as a 32-bit process, {text} Use Invoke-AppDeployToolkit.exe instead.", issue.Message);
            }
        }
    }

    // ================================================================== Architecture

    [Theory]
    [InlineData("x64,arm64", "x64,arm64")]
    [InlineData("X64, ARM64", "x64,arm64")]
    [InlineData(" arm64 ", "arm64")]
    [InlineData("x86", "x64")]
    [InlineData("x86,x64", "x64")]
    public void ARequirementKeepsBothArchitecturesTheWayIntuneWritesThem(string value, string kept)
    {
        Assert.Equal(kept, new RequirementSettings { Architecture = value }.Architecture);
    }

    [Fact]
    public async Task APackageForBothArchitecturesIsPublishedForBothAndOpensAgainWithBoth()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Requirements.Architecture = "x64,arm64";

        Assert.Equal("x64,arm64", ProjectSerializer.Deserialize(ProjectSerializer.Serialize(project)).Detection.Requirements.Architecture);

        var result = await PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = TestPaths.NewTempDirectory() });
        Assert.Contains("allowedArchitectures = 'x64,arm64'", File.ReadAllText(Path.Combine(result.IntunePath, IntunePublisher.ScriptName)));
        Assert.Contains("Requirements: x64 and ARM64, Windows 11 24H2 or later", File.ReadAllText(Path.Combine(result.IntunePath, "README.txt")));
        using var definition = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.IntunePath, "IntuneApp.json")));
        Assert.Equal("x64,arm64", definition.RootElement.GetProperty("requirements").GetProperty("architecture").GetString());
    }

    [Fact]
    public void ChoosingBothArchitecturesStaysWhenTheAppsArchitectureChanges()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Requirements.Architecture = "x64,arm64";

        ProjectLinks.Follow(project, nameof(AppInfo.Architecture), "x64", "arm64");

        Assert.Equal("x64,arm64", project.Detection.Requirements.Architecture);
    }

    [Theory]
    [InlineData("arm64", "x64,arm64", true)]
    [InlineData("arm64", "x64", true)]
    [InlineData("arm64", "arm64", false)]
    [InlineData("x64", "x64,arm64", false)]
    [InlineData("x86", "x64,arm64", false)]
    public void AnArm64InstallerOfferedToX64DevicesIsPointedOut(string installer, string required, bool flagged)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Files[0].Analysis!.Architecture = installer;
        project.Detection.Requirements.Architecture = required;
        Assert.Equal(flagged, WarnsAboutArm64(project));
    }

    [Fact]
    public void AnArm64InstallerNextToOneForX64SuitsBothArchitectures()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Files[0].Analysis!.Architecture = "arm64";
        project.Detection.Requirements.Architecture = "x64,arm64";
        project.Files.Add(ProjectFactory.CreateFromInstaller(TestPaths.NsisExe).Files[0]);
        project.Files[^1].Analysis!.Architecture = "x64";
        Assert.False(WarnsAboutArm64(project));
    }

    private static bool WarnsAboutArm64(PackageProject project) =>
        ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false)
            .Any(i => i.Severity == IssueSeverity.Warning && i.Area == IssueArea.Detection && i.Message.StartsWith("The installer is for ARM64 devices only.", StringComparison.Ordinal));

    // ================================================================== Multi Admin Approval

    [Theory]
    [InlineData("Response status code does not indicate success: PreconditionFailed (Precondition Failed).",
        """{"error":{"code":"BadRequest","message":"{\r\n  \"Message\": \"Approval Required. Request Approval using the request ID returned as part of the x-msft-approval-code response header. x-msft-approval-code: aabb1234-5678-9012-abcd-ef0123456789\"}"}}""")]
    [InlineData("Response status code does not indicate success: BadRequest (Bad Request).",
        """{"error":{"code":"BadRequest","message":"The x-msft-approval-justification header is required."}}""")]
    [InlineData("This operation requires Multi Admin Approval.", "")]
    public void PublishingToATenantWithMultiAdminApprovalSaysWhatToDoInstead(string message, string body)
    {
        var text = FormatPublishError(message, body);

        Assert.StartsWith("This tenant requires a second administrator to approve this change (Multi Admin Approval), which Packwright can't request. Add it in the Intune admin center with the files in this folder", text);
        Assert.EndsWith($"Intune's answer: {$"{message} {body}".Trim()}", text);
    }

    [Theory]
    [InlineData("Forbidden", """{"error":{"code":"Forbidden","message":"No access."}}""")]
    [InlineData("The upload timed out.", "")]
    public void OtherPublishingErrorsStayAsTheyAre(string message, string body)
    {
        Assert.Equal($"{message} {body}".Trim(), FormatPublishError(message, body));
    }

    private static string FormatPublishError(string message, string body)
    {
        using var ps = PowerShell.Create();
        ps.AddScript("$ResultPath = ''\r\n$result = [ordered]@{}\r\n$warnings = [System.Collections.Generic.List[string]]::new()\r\n" + PublishResultScript.Functions);
        ps.Invoke();
        ps.Commands.Clear();
        var error = new ErrorRecord(new InvalidOperationException(message), "GraphErr", ErrorCategory.InvalidOperation, null);
        if (body.Length > 0)
        {
            error.ErrorDetails = new ErrorDetails(body);
        }

        ps.AddCommand("Format-PublishError").AddArgument(error);
        var text = Assert.Single(ps.Invoke()).ToString();
        Assert.False(ps.HadErrors, string.Join('\n', ps.Streams.Error));
        return text;
    }

    // ================================================================== Size limit

    [Fact]
    public void APackageOver30GbIsPointedOut()
    {
        Assert.Null(IntuneArtifacts.SizeProblem(IntuneArtifacts.MaxAppBytes));
        Assert.Equal("This package is 30.1 GB. Intune takes 30 GB at most, so it can't be published.", IntuneArtifacts.SizeProblem(IntuneArtifacts.MaxAppBytes + 1));
        Assert.Equal("This package is 34.2 GB. Intune takes 30 GB at most, so it can't be published.", IntuneArtifacts.SizeProblem((long)(34.15 * 1024 * 1024 * 1024)));
    }

    [Fact]
    public void ThePublishScriptStopsOver30GbBeforeItCreatesTheApp()
    {
        var script = IntuneArtifacts.PublishScript(ProjectFactory.CreateFromInstaller(TestPaths.Msi), "Agent.intunewin", null, null);
        var tree = Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
        var check = Assert.Single(tree.FindAll(a => a is IfStatementAst i && i.Clauses[0].Item1.Extent.Text.Contains("30GB", StringComparison.Ordinal), true));
        var firstPost = tree.FindAll(a => a is CommandAst c && c.Extent.Text.StartsWith("Invoke-Graph -Method POST", StringComparison.Ordinal), true).Min(a => a.Extent.StartOffset);
        Assert.True(check.Extent.EndOffset < firstPost);

        string? Thrown(long length)
        {
            using var ps = PowerShell.Create();
            ps.Runspace.SessionStateProxy.SetVariable("content", new PSObject(new { Length = length }));
            ps.AddScript(check.Extent.Text);
            return Record.Exception(() => ps.Invoke())?.Message;
        }

        Assert.Null(Thrown(IntuneArtifacts.MaxAppBytes));
        Assert.Equal(IntuneArtifacts.SizeProblem(IntuneArtifacts.MaxAppBytes + 1), Thrown(IntuneArtifacts.MaxAppBytes + 1));
    }

    // ================================================================== Password input

    [Fact]
    public void TheInputPromptStepSaysHowToReadTheAnswer()
    {
        var step = StepCatalog.Get("prompt-input");
        Assert.Contains("$promptResult.Text", step.Description);
        Assert.Contains("$promptResult.Result", step.Description);

        var help = step.Fields.Single(f => f.Name == "SecureInput").Help;
        Assert.Contains("SecureString", help);

        // The expression the help gives turns the answer into text.
        var expression = help[help.IndexOf("[System.Net", StringComparison.Ordinal)..(help.IndexOf(".Password", StringComparison.Ordinal) + ".Password".Length)];
        using var ps = PowerShell.Create();
        ps.Runspace.SessionStateProxy.SetVariable("promptResult", new PSObject(new { Text = new System.Net.NetworkCredential("", "typed answer").SecurePassword }));
        ps.AddScript(expression);
        Assert.Equal("typed answer", Assert.Single(ps.Invoke()).ToString());
    }

    [Theory]
    [InlineData("x86", false)]
    [InlineData("arm64", true)]
    public void ABundleIsOnlyForArm64WhenItHasNoOtherPackage(string second, bool warned)
    {
        using var work = TestPaths.Temp();
        var file = Path.Combine(work, "Notes.msixbundle");
        File.WriteAllBytes(file, Zip(
            ("N_1.msix", Package("arm64")),
            ("N_2.msix", Package(second)),
            ("AppxMetadata/AppxBundleManifest.xml", Encoding.UTF8.GetBytes($"""<Bundle xmlns="http://schemas.microsoft.com/appx/2013/bundle"><Identity Name="Contoso.Notes" Publisher="CN=Contoso" Version="1.0.0.0" /><Packages><Package Type="application" Version="1.0.0.0" Architecture="arm64" FileName="N_1.msix" /><Package Type="application" Version="1.0.0.0" Architecture="{second}" FileName="N_2.msix" /></Packages></Bundle>"""))));
        var project = ProjectFactory.CreateFromInstaller(file);
        project.Detection.Requirements.Architecture = "x64,arm64";

        Assert.Equal(warned, ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false).Any(i => i.Message.Contains("ARM64 devices only", StringComparison.Ordinal)));

        static byte[] Package(string architecture) => Zip(("AppxManifest.xml", Encoding.UTF8.GetBytes($"""<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"><Identity Name="Contoso.Notes" Publisher="CN=Contoso" Version="1.0.0.0" ProcessorArchitecture="{architecture}" /><Properties><DisplayName>Notes</DisplayName><PublisherDisplayName>Contoso</PublisherDisplayName></Properties></Package>""")));

        static byte[] Zip(params (string Name, byte[] Content)[] entries)
        {
            using var stream = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (name, content) in entries)
                {
                    using var entry = zip.CreateEntry(name).Open();
                    entry.Write(content);
                }
            }

            return stream.ToArray();
        }
    }
}
