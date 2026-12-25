using Packwright.App.ViewModels;
using Packwright.Core.Generation;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>Signing as people use it: the tab under Build &amp; test, builds, exports and templates.</summary>
[Collection("Presentation")]
public class SigningWorkflowTests
{
    private readonly FakeSigner _signer = new();

    private async Task<(AppHarness App, BuildPageViewModel Build)> OpenAsync()
    {
        var app = new AppHarness();
        app.Vm.Signer = _signer;
        await app.CreateAsync(TestPaths.Msi);
        app.Dialogs.SavePath = Path.Combine(app.Work, "Projects", "Agent.pwproj");
        app.Vm.GoToSection("signing");
        return (app, Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage));
    }

    private static SigningGroupViewModel Group(BuildPageViewModel build, SigningGroup group) => build.Signing.Groups.Single(g => g.Group == group);

    [Fact]
    public async Task TurningSigningOnShowsTheExactFilesAndPicksTheOnlyCertificate()
    {
        var (app, build) = await OpenAsync();
        using var _ = app;
        Assert.True(build.IsSigningTab);
        Assert.False(build.Signing.IsEnabled);
        Assert.Empty(build.Signing.Files);

        build.Signing.IsEnabled = true;

        Assert.Equal(FakeSigner.Contoso, build.Signing.SelectedCertificate?.Certificate);
        Assert.Equal(FakeSigner.Contoso.Thumbprint, app.Vm.Session!.Project.Signing.Thumbprint);
        Assert.Contains(FakeSigner.Contoso.Thumbprint, build.Signing.CertificateText);
        Assert.Equal([@"Package\Invoke-AppDeployToolkit.ps1"], build.Signing.Files);
        Assert.Equal("The next build signs 1 file", build.Signing.FilesHeading);
        Assert.False(build.Signing.HasIssues);

        Group(build, SigningGroup.PublishScripts).IsIncluded = true;
        Group(build, SigningGroup.Remediation).IsIncluded = true;
        Assert.Equal(
            [@"Package\Invoke-AppDeployToolkit.ps1", @"Intune\Publish-IntuneApp.ps1", @"Remediation\Detect.ps1", @"Remediation\Remediate.ps1", @"Remediation\Publish-Remediation.ps1"],
            build.Signing.Files);

        var script = Group(build, SigningGroup.DeploymentScript);
        Assert.False(script.CanChoose);
        script.IsIncluded = false;
        Assert.True(script.IsIncluded);
        Assert.Equal("None in this package", Group(build, SigningGroup.DetectionScript).CountText);
        Assert.True(app.Vm.Session.IsDirty);
    }

    [Fact]
    public async Task SeveralCertificatesAreLeftToThePersonAndUnusableOnesAreNotOffered()
    {
        var fabrikam = FakeSigner.Certificate("Fabrikam Code Signing", 'B');
        _signer.Certificates.AddRange([fabrikam, FakeSigner.Certificate("Old", 'C', -400, -1), FakeSigner.Certificate("No key", 'D', hasKey: false)]);
        var (app, build) = await OpenAsync();
        using var _ = app;

        build.Signing.IsEnabled = true;

        Assert.Null(build.Signing.SelectedCertificate);
        Assert.Equal(["Contoso Code Signing", "Fabrikam Code Signing"], build.Signing.Certificates.Select(c => c.Certificate.Name));
        Assert.True(build.HasErrors);
        Assert.False(build.BuildCommand.CanExecute(null));

        build.Signing.SelectedCertificate = build.Signing.Certificates[1];
        Assert.Equal(fabrikam.Thumbprint, app.Vm.Session!.Project.Signing.Thumbprint);
        Assert.False(build.HasErrors);

        // A list that refreshes clears its selection for a moment. That mustn't forget the choice.
        build.Signing.SelectedCertificate = null;
        Assert.Equal(fabrikam, build.Signing.SelectedCertificate?.Certificate);
    }

    [Fact]
    public async Task ACertificateThatIsMissingHereIsKeptAndFoundAfterLookingAgain()
    {
        var (app, build) = await OpenAsync();
        using var _ = app;
        build.Signing.IsEnabled = true;
        _signer.Certificates.Clear();

        build.Signing.LookAgainCommand.Execute(null);

        var issue = Assert.Single(build.Signing.Issues);
        Assert.True(issue.IsError);
        Assert.Contains(FakeSigner.Contoso.Thumbprint, issue.Message);
        Assert.Equal(FakeSigner.Contoso.Thumbprint, app.Vm.Session!.Project.Signing.Thumbprint);
        Assert.False(build.Signing.HasCertificates);

        // Fix takes people to the tab.
        app.Vm.GoToSection("build");
        Assert.True(build.IsBuildTab);
        build.GoToCommand.Execute(Assert.Single(build.Errors));
        Assert.True(build.IsSigningTab);

        _signer.Certificates.Add(FakeSigner.Contoso);
        build.Signing.LookAgainCommand.Execute(null);
        Assert.False(build.Signing.HasIssues);
        Assert.NotNull(build.Signing.SelectedCertificate);
    }

    [Fact]
    public async Task ABuildSignsWhatTheTabListedAndAChangedChoiceAsksForARebuild()
    {
        var (app, build) = await OpenAsync();
        using var _ = app;
        build.Signing.IsEnabled = true;
        build.Signing.TimestampServer = "http://timestamp.contoso.example";
        var listed = build.Signing.Files;

        await build.BuildCommand.ExecuteAsync(null);

        Assert.Null(build.BuildError);
        Assert.Equal(listed, build.Result!.SignedFiles);
        Assert.True(build.IsBuiltForCurrentVersion);
        var saved = File.ReadAllText(app.Dialogs.SavePath!);
        Assert.Contains(FakeSigner.Contoso.Thumbprint, saved);
        Assert.DoesNotContain(FakeSigner.Contoso.Name, saved);
        Assert.True(ProjectSerializer.Load(app.Dialogs.SavePath!).Signing.Enabled);

        build.Signing.TimestampServer = string.Empty;
        Assert.False(build.IsBuiltForCurrentVersion);
        Assert.Contains("expires on", build.Signing.TimestampText);
    }

    [Fact]
    public async Task AFailedSignatureShowsTheReasonAndKeepsTheEarlierBuild()
    {
        var (app, build) = await OpenAsync();
        using var _ = app;
        await build.BuildCommand.ExecuteAsync(null);
        var first = build.Result!;
        var script = File.ReadAllText(Path.Combine(first.PackagePath, "Invoke-AppDeployToolkit.ps1"));

        build.Signing.IsEnabled = true;
        build.Signing.TimestampServer = "http://timestamp.contoso.example";
        _signer.TimestampsWork = false;
        await build.BuildCommand.ExecuteAsync(null);

        Assert.Contains("Couldn't get a timestamp", build.BuildError);
        Assert.False(build.IsBuiltForCurrentVersion);
        Assert.Equal(first.BuildId, app.Vm.Session!.Project.Status.LastBuildId);
        Assert.Equal(script, File.ReadAllText(Path.Combine(first.PackagePath, "Invoke-AppDeployToolkit.ps1")));
    }

    [Fact]
    public async Task AFinishedBuildStaysUsableWhenItsCertificateExpires()
    {
        var (app, build) = await OpenAsync();
        using var _ = app;
        build.Signing.IsEnabled = true;
        await build.BuildCommand.ExecuteAsync(null);
        var first = build.Result!;
        _signer.Certificates.Clear();
        _signer.Certificates.Add(FakeSigner.Certificate("Contoso Code Signing", 'A', -400, -1));

        build.Signing.LookAgainCommand.Execute(null);

        var issue = Assert.Single(build.Signing.Issues);
        Assert.True(issue.IsWarning);
        Assert.Contains("expired on", issue.Message);
        Assert.True(build.CanUseBuild);
        Assert.True(build.CanPublish);

        // Building again needs the certificate, and says so without touching the build.
        await build.BuildCommand.ExecuteAsync(null);
        Assert.Contains("expired on", build.BuildError);
        Assert.Equal(first.BuildId, app.Vm.Session!.Project.Status.LastBuildId);
        Assert.True(build.CanUseBuild);

        // Changed settings need a new build, so the certificate is a problem to fix first.
        build.Signing.TimestampServer = "http://timestamp.contoso.example";
        Assert.True(Assert.Single(build.Signing.Issues).IsError);
        Assert.False(build.BuildCommand.CanExecute(null));
    }

    [Fact]
    public async Task ARemediationOnItsOwnHasTheSameChoicesBesideItsExport()
    {
        using var app = new AppHarness();
        app.Vm.Signer = _signer;
        await app.Vm.CreateRemediationFromInstallerAsync(TestPaths.Msi);
        var page = Assert.IsType<IntunePageViewModel>(app.Vm.CurrentPage);
        app.Dialogs.FolderPath = Path.Combine(app.Work, "Export");
        var signing = Assert.IsType<SigningViewModel>(page.Signing);

        signing.IsEnabled = true;
        Assert.Equal(["Detect.ps1", "Remediate.ps1"], signing.Files);
        Assert.Equal([SigningGroup.Remediation, SigningGroup.PublishScripts], signing.Groups.Select(g => g.Group));
        await page.ExportRemediationCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, page.ExportError);
        Assert.Equal(["Detect.ps1", "Remediate.ps1"], _signer.Signed);
        Assert.True(page.ExportedMatchesCurrent);

        _signer.Certificates.Clear();
        signing.LookAgainCommand.Execute(null);
        Assert.True(signing.HasIssues);
        Assert.False(page.ExportRemediationCommand.CanExecute(null));
    }

    [Fact]
    public async Task APackagesExportSaysWhetherItsScriptsAreSigned()
    {
        var (app, build) = await OpenAsync();
        using var _ = app;
        Assert.Null(build.Intune.Signing);
        Assert.False(build.Intune.HasExportSigningText);

        build.Signing.IsEnabled = true;
        Assert.Contains("aren't signed", build.Intune.ExportSigningText);
        Group(build, SigningGroup.Remediation).IsIncluded = true;
        Assert.StartsWith("Signs", build.Intune.ExportSigningText);
    }

    [Fact]
    public async Task ATemplateOffersSigningOnceThePackageUsesItAndSaysWhatItHolds()
    {
        var (app, build) = await OpenAsync();
        using var _ = app;
        TemplateSectionViewModel? section = null;
        app.Dialogs.On<TemplateReviewViewModel>(review =>
        {
            section = review.Sections.Single(s => s.Section == TemplateSection.Signing);
            return false;
        });

        await app.Vm.SaveAsTemplateCommand.ExecuteAsync(null);
        Assert.False(section!.IsIncluded);

        build.Signing.IsEnabled = true;
        await app.Vm.SaveAsTemplateCommand.ExecuteAsync(null);
        Assert.True(section!.IsIncluded);
        Assert.Contains("thumbprint", section.Note);
        Assert.Contains(section.Lines, l => l.Value == FakeSigner.Contoso.Thumbprint);
    }
}