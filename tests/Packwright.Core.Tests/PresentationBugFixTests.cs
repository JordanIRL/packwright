using System.Security.AccessControl;
using System.Security.Principal;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

[Collection("Presentation")]
public sealed class PresentationBugFixTests
{
    [Fact]
    public async Task DisposingMainWindowStopsPostDisposeRemediationCopiesAndAutomaticPublishing()
    {
        using var app = new AppHarness();
        var remediationsRoot = Directory.CreateDirectory(Path.Combine(app.Work, "Remediations")).FullName;
        var exportedFolder = Directory.CreateDirectory(Path.Combine(app.Work, "Exported")).FullName;
        app.Settings.RemediationsFolder = remediationsRoot;
        app.Settings.UpdateIntuneAutomatically = true;

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Publishing.UpdateRemediation = true;
        project.Publishing.UpdateRemediationAfterBuild = true;
        project.Publishing.Remediations.Add(new PublishedRemediation
        {
            TenantId = "tenant-1",
            ScriptId = "script-old",
            DisplayName = "Remove Contoso Agent",
            Scope = nameof(RemovalScope.Everywhere),
            ScriptsHash = "older-hash",
            PublishedAt = DateTimeOffset.UtcNow.AddDays(-1),
        });
        RemovalRemediation.WriteTo(exportedFolder, project, RemovalPlan.For(project));

        var publishCalls = 0;
        app.Vm.PublishRunner = (_, _) =>
        {
            publishCalls++;
            return Task.FromResult(0);
        };

        app.Vm.OpenSession(project, null);
        var session = app.Vm.Session!;
        app.Vm.GoToSection("intune");
        var intune = Assert.IsType<IntuneHubViewModel>(app.Vm.CurrentPage).Intune;

        // Simulate window close before an in-flight build or export continuation reaches the post-write steps.
        app.Vm.Dispose();

        await intune.AfterRemediationWrittenAsync(exportedFolder);
        await intune.PublishRemediationAsync(exportedFolder);
        app.Vm.RecordStatus(session, st => st.LastBuildOutput = exportedFolder);
        app.Vm.RecordPublication(session, new PublishedApp { AppId = "app-1", DisplayName = "Contoso Agent" });
        app.Vm.RecordRemediationPublication(session, new PublishedRemediation { ScriptId = "script-new", DisplayName = "Remove Contoso Agent" });
        app.Vm.KeepRemediationCopy(session, exportedFolder);

        Assert.Equal(0, publishCalls);
        Assert.Empty(Directory.GetDirectories(remediationsRoot));
        Assert.Equal("", project.Status.LastBuildOutput);
        Assert.Empty(project.Publishing.History);
        Assert.Single(project.Publishing.Remediations);
    }

    [Fact]
    public void OpeningAPackageSucceedsWhenTheExtensionsFolderCannotBeListed()
    {
        using var work = TestPaths.Temp();
        UiPlatform.Current = new QuietPlatform();
        var extensionsDir = Directory.CreateDirectory(Path.Combine(work, "LockedExtensions"));
        var extensions = new ExtensionLibrary(extensionsDir.FullName);
        var toolkits = new ToolkitLibrary(Path.Combine(work, "Toolkits"));
        var settings = new AppSettings { StorageFolder = work, PersistChanges = false };

        var currentUser = WindowsIdentity.GetCurrent().User!;
        var denyList = new FileSystemAccessRule(currentUser, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = extensionsDir.GetAccessControl();
        security.AddAccessRule(denyList);
        extensionsDir.SetAccessControl(security);
        try
        {
            using var vm = new MainWindowViewModel(new FakeDialogs(), settings, toolkits, extensions);
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            vm.OpenSession(project, null);
            vm.GoToSection("extensions");

            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.Empty(overview.Application.CentralExtensions);
        }
        finally
        {
            var restore = extensionsDir.GetAccessControl();
            restore.RemoveAccessRule(denyList);
            extensionsDir.SetAccessControl(restore);
        }
    }

    [Fact]
    public void RestartPromptToolkitActionShowsTheToolkitDefaultOfSixtySecondsWhenCountdownIsBlankOrZero()
    {
        using var app = new AppHarness();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Experience.RestartPrompt.Enabled = true;
        project.Experience.RestartPrompt.NoCountdown = false;
        project.Experience.RestartPrompt.CountdownSeconds = null;

        app.Vm.OpenSession(project, null);
        var flow = app.OpenFlow(DeploymentType.Install);
        var restartAction = Assert.Single(flow.Phases[2].ToolkitAfter, a => a.Title == "Restart prompt");
        Assert.Equal("Restarts after 60 seconds unless the user restarts sooner.", restartAction.Detail);

        project.Experience.RestartPrompt.CountdownSeconds = 0;
        flow.OnProjectChanged();
        restartAction = Assert.Single(flow.Phases[2].ToolkitAfter, a => a.Title == "Restart prompt");
        Assert.Equal("Restarts after 60 seconds unless the user restarts sooner.", restartAction.Detail);

        project.Experience.RestartPrompt.CountdownSeconds = 300;
        flow.OnProjectChanged();
        restartAction = Assert.Single(flow.Phases[2].ToolkitAfter, a => a.Title == "Restart prompt");
        Assert.Equal("Restarts after 300 seconds unless the user restarts sooner.", restartAction.Detail);
    }

    [Fact]
    public async Task PublishingARemediationFromTheLibraryUsesItsRecordedScopeWhenDisplayNameIsEmpty()
    {
        using var app = new AppHarness();
        var remediationsRoot = Directory.CreateDirectory(Path.Combine(app.Work, "Remediations")).FullName;
        var exportedFolder = Directory.CreateDirectory(Path.Combine(app.Work, "Exported")).FullName;
        app.Settings.RemediationsFolder = remediationsRoot;

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Intune.RemovalScope = RemovalScope.InstalledByUsers;
        var plan = RemovalPlan.For(project);
        RemovalRemediation.WriteTo(exportedFolder, project, plan);
        RemediationLibrary.Save(remediationsRoot, exportedFolder, plan);

        app.Vm.OpenSession(project, null);
        app.Vm.PublishRunner = (launch, _) =>
        {
            File.WriteAllText(launch.ResultPath, """{"tenantId":"tenant-1","scriptId":"rem-user-1","displayName":""}""");
            return Task.FromResult(0);
        };

        app.Vm.RemediationsPage.Refresh();
        var entry = Assert.Single(app.Vm.RemediationsPage.Entries);
        await app.Vm.RemediationsPage.PublishCommand.ExecuteAsync(entry);

        var libraryPublication = Assert.Single(entry.Record.Published);
        Assert.Equal(nameof(RemovalScope.InstalledByUsers), libraryPublication.Scope);
        Assert.True(libraryPublication.MatchesScope(RemovalScope.InstalledByUsers));
        Assert.False(libraryPublication.MatchesScope(RemovalScope.Everywhere));

        var sessionPublication = Assert.Single(project.Publishing.Remediations);
        Assert.Equal(nameof(RemovalScope.InstalledByUsers), sessionPublication.Scope);
    }
}
