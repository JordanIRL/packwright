using System.Text.Json;
using Packwright.App.ViewModels;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>Publishing several remediations in one PowerShell window with one sign-in, with stand-ins for Microsoft Graph.</summary>
public sealed class RemediationBatchPublishTests
{
    private const string Earlier = "8f1d4c3b-5a2e-4f90-a6c1-3d2e1f0a9b8c";

    /// <summary>
    /// The module's commands as cmdlets, as the real one has them. Each call goes to graph.log. A remediation with
    /// "Refused" in its name can't be added, and a new one gets an ID made from its name.
    /// </summary>
    private static string AddGraphModule(string modules)
    {
        var folder = Directory.CreateDirectory(Path.Combine(modules, "Microsoft.Graph.Authentication", GraphSignIn.ModuleVersion)).FullName;
        File.WriteAllText(Path.Combine(folder, "Microsoft.Graph.Authentication.psm1"), """
            Add-Type -PassThru -TypeDefinition @'
            using System; using System.Collections; using System.IO; using System.Management.Automation; using System.Text.RegularExpressions;
            public class Ctx { public string[] Scopes { get; set; } public string TenantId { get; set; } public string Account { get { return "admin@contoso.com"; } } }
            public static class State
            {
                public static Ctx Context;
                public static void Log(string text) { File.AppendAllText(Environment.GetEnvironmentVariable("GRAPH_LOG"), text + "\n"); }
            }
            [Cmdlet("Connect", "MgGraph")]
            public class ConnectCommand : PSCmdlet
            {
                [Parameter] public string[] Scopes { get; set; }
                [Parameter] public string TenantId { get; set; }
                [Parameter] public string ContextScope { get; set; }
                [Parameter] public SwitchParameter NoWelcome { get; set; }
                protected override void ProcessRecord()
                {
                    State.Log("connect " + string.Join(",", Scopes) + " " + ContextScope + " " + NoWelcome);
                    if (Environment.GetEnvironmentVariable("GRAPH_REFUSES") == "1") throw new InvalidOperationException("User canceled authentication.");
                    State.Context = new Ctx { Scopes = Scopes, TenantId = TenantId ?? "contoso-tenant" };
                }
            }
            [Cmdlet("Get", "MgContext")]
            public class ContextCommand : PSCmdlet { protected override void ProcessRecord() { if (State.Context != null) WriteObject(State.Context); } }
            [Cmdlet("Invoke", "MgGraphRequest")]
            public class RequestCommand : PSCmdlet
            {
                [Parameter] public string Method { get; set; }
                [Parameter] public string Uri { get; set; }
                [Parameter] public string Body { get; set; }
                [Parameter] public string ContentType { get; set; }
                protected override void ProcessRecord()
                {
                    var name = Regex.Unescape(Regex.Match(Body ?? "", "\"displayName\":\"([^\"]*)\"").Groups[1].Value);
                    var last = Uri.Substring(Uri.LastIndexOf('/') + 1);
                    State.Log(Method + " " + last + " " + name);
                    if (Method == "POST" && name.Contains("Refused")) throw new InvalidOperationException("Intune refused " + name);
                    var answer = new Hashtable();
                    if (last == "roleScopeTags") answer["value"] = new object[] { new Hashtable { { "id", "7" }, { "displayName", "Dublin" } } };
                    else { answer["id"] = Method == "POST" ? "id of " + name : last; answer["displayName"] = name; }
                    WriteObject(answer);
                }
            }
            '@ | Select-Object -First 1 | ForEach-Object { Import-Module -Assembly $_.Assembly }
            Export-ModuleMember -Cmdlet *
            """);
        File.WriteAllText(Path.Combine(folder, "Microsoft.Graph.Authentication.psd1"),
            $"@{{ RootModule = 'Microsoft.Graph.Authentication.psm1'; ModuleVersion = '{GraphSignIn.ModuleVersion}'; CmdletsToExport = 'Connect-MgGraph', 'Get-MgContext', 'Invoke-MgGraphRequest' }}");
        return modules;
    }

    private static string Remediation(string root, string app, string scopeTags = "")
    {
        var project = ProjectFactory.CreateForRemovalFromInstaller(TestPaths.NsisExe);
        project.App.Name = app;
        project.Intune.ScopeTags = scopeTags;
        var folder = Directory.CreateDirectory(Path.Combine(root, app)).FullName;
        RemovalRemediation.WriteTo(folder, project, RemovalPlan.For(project));
        return folder;
    }

    private static async Task<(IReadOnlyList<PublishResult> Results, string[] Calls)> PublishAsync(
        string work, IReadOnlyList<(string Folder, IEnumerable<PublishedRemediation> Published)> remediations, bool refuses = false, Action? replaceScripts = null, bool alone = false)
    {
        var modules = AddGraphModule(Path.Combine(work, "Modules"));
        var log = Path.Combine(work, "graph.log");
        File.WriteAllText(log, string.Empty);
        foreach (var (folder, published) in remediations)
        {
            foreach (var publication in published)
            {
                RemediationLibrary.AddPublication(folder, publication);
            }
        }

        var copies = RemediationSnapshot.Take(remediations.Select(r => r.Folder));
        replaceScripts?.Invoke();
        try
        {
            var results = alone ? [await IntunePublisher.RunRemediationAsync(Assert.Single(copies), RunAsync)]
                : await IntunePublisher.RunRemediationBatchAsync(copies, RunAsync);
            return (results, File.ReadAllLines(log));

            Task<int> RunAsync(PublishLaunch launch, CancellationToken ct)
            {
                launch.Start.Environment["GRAPH_LOG"] = log;
                launch.Start.Environment["GRAPH_REFUSES"] = refuses ? "1" : "0";
                return StandInGraphModule.RunAsync(launch, modules, StandInGraphModule.FoldersIn(work));
            }
        }
        finally
        {
            Dispose(copies);
        }
    }

    private static void Dispose(IReadOnlyList<RemediationSnapshot> copies)
    {
        foreach (var copy in copies)
        {
            copy.Dispose();
            Assert.False(Directory.Exists(copy.Copy));
        }
    }

    [Fact]
    public async Task OneSignInPublishesEveryRemediationAndAFailureDoesNotStopTheRest()
    {
        using var work = TestPaths.Temp();
        var history = new[] { new PublishedRemediation { ScriptId = Earlier, TenantId = "contoso-tenant", PublishedAt = DateTimeOffset.Now } };

        var (results, calls) = await PublishAsync(work,
        [
            (Remediation(work, "Contoso Agent's tool"), []),
            (Remediation(work, "Refused App"), []),
            (Remediation(work, "Fabrikam Notes", scopeTags: "Dublin"), history),
            (Remediation(work, "Woodgrove Café", scopeTags: "Dublin"), []),
        ]);

        Assert.Equal(
            "connect DeviceManagementScripts.ReadWrite.All,DeviceManagementRBAC.Read.All Process True",
            Assert.Single(calls, c => c.StartsWith("connect", StringComparison.Ordinal)));
        Assert.Contains("Intune refused", results[1].Error);
        Assert.Equal(["id of Remove Contoso Agent's tool", "", Earlier, "id of Remove Woodgrove Café"], results.Select(r => r.ScriptId));
        Assert.Equal([true, false, true, true], results.Select(r => r.Succeeded));
        Assert.Equal([false, false, true, false], results.Select(r => r.Updated));
        Assert.All(results.Where(r => r.Succeeded), r => Assert.Equal("contoso-tenant", r.TenantId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScriptsReplacedDuringAPublishAreNotSentAndTheResultInTheLibrarySaysWhichOnesWere(bool alone)
    {
        using var work = TestPaths.Temp();
        var folder = Remediation(work, "Contoso Agent");
        var sent = RemediationLibrary.ScriptsHash(folder);

        var (results, calls) = await PublishAsync(work, [(folder, [])], alone: alone, replaceScripts: () =>
        {
            var script = Path.Combine(folder, RemovalRemediation.PublishFile);
            File.WriteAllText(script, File.ReadAllText(script).Replace("Remove Contoso Agent", "Remove Something Else", StringComparison.Ordinal));
            File.AppendAllText(Path.Combine(folder, RemovalRemediation.DetectionFile), "# Built again");
        });

        var result = Assert.Single(results);
        Assert.Equal("id of Remove Contoso Agent", result.ScriptId);
        Assert.DoesNotContain(calls, c => c.Contains("Something Else", StringComparison.Ordinal));

        // Packwright finds this when it closed during the batch.
        var kept = Assert.Single(RemediationLibrary.ReadRecord(folder).Published);
        Assert.Equal((result.ScriptId, result.Published, sent), (kept.ScriptId, kept.PublishedAt, kept.ScriptsHash));
        Assert.NotEqual(sent, RemediationLibrary.ScriptsHash(folder));
    }

    [Fact]
    public async Task AFailedPublishOfOneRemediationKeepsItsReasonInTheLibraryAndNoPublication()
    {
        using var work = TestPaths.Temp();
        var folder = Remediation(work, "Contoso Agent");
        File.WriteAllText(Path.Combine(folder, IntunePublisher.ResultName), """{"scriptId":"an earlier one","published":"2026-03-01T09:00:00Z"}""");

        var (results, _) = await PublishAsync(work, [(folder, [])], refuses: true, alone: true);

        Assert.Equal("User canceled authentication.", Assert.Single(results).Error);
        Assert.Equal("User canceled authentication.", IntunePublisher.ReadManualResult(folder)!.Error);
        Assert.DoesNotContain(RemediationLibrary.ReadRecord(folder).Published, p => p.PublishedAt > DateTimeOffset.UtcNow.AddHours(-1));
    }

    [Fact]
    public async Task ReadingScopeTagsIsOnlyAskedForWhenAChosenRemediationHasThem()
    {
        using var work = TestPaths.Temp();

        var (results, calls) = await PublishAsync(work, [(Remediation(work, "Contoso Agent"), [])]);

        Assert.Null(Assert.Single(results).Error);
        Assert.Equal("connect DeviceManagementScripts.ReadWrite.All Process True", calls[0]);
    }

    [Fact]
    public async Task ACancelledSignInIsAskedOnceAndReportedForEveryRemediation()
    {
        using var work = TestPaths.Temp();

        var (results, calls) = await PublishAsync(work, [(Remediation(work, "Contoso Agent"), []), (Remediation(work, "Fabrikam Notes"), [])], refuses: true);

        Assert.Single(calls);
        Assert.All(results, r => Assert.Equal("User canceled authentication.", r.Error));
    }

    [Fact]
    public async Task AScriptChangedToSignInElsewhereDoesNotTakeTheOthersToItsTenant()
    {
        using var work = TestPaths.Temp();
        var changed = Remediation(work, "Fabrikam Notes");
        var script = Path.Combine(changed, RemovalRemediation.PublishFile);
        File.WriteAllText(script, File.ReadAllText(script).Replace("-ContextScope Process", "-TenantId 'fabrikam-tenant' -ContextScope Process", StringComparison.Ordinal));

        var (results, _) = await PublishAsync(work, [(Remediation(work, "Contoso Agent"), []), (changed, []), (Remediation(work, "Woodgrove Bank"), [])]);

        Assert.Equal(["contoso-tenant", "fabrikam-tenant", "contoso-tenant"], results.Select(r => r.TenantId));
    }

    [Fact]
    public async Task ALongListStillFitsOnTheCommandLineAndKeepsEachResultWithItsFolder()
    {
        using var work = TestPaths.Temp();
        var folders = Enumerable.Range(0, 150).Select(i => Directory.CreateDirectory(Path.Combine(work, $"A remediation with quite a long name {i}")).FullName).ToList();
        foreach (var file in folders.SelectMany(f => RemovalRemediation.OutputFiles.Select(name => Path.Combine(f, name))))
        {
            File.WriteAllText(file, "exit 0");
        }

        var copies = RemediationSnapshot.Take(folders);
        PublishLaunch? launched = null;
        string? list = null;

        var results = await IntunePublisher.RunRemediationBatchAsync(copies, (launch, _) =>
        {
            launched = launch;
            list = Directory.GetFiles(Path.GetTempPath(), "packwright-publish-*.json").Single(f => launch.Command.Contains(Path.GetFileName(f), StringComparison.Ordinal));
            using var saved = JsonDocument.Parse(File.ReadAllText(list));
            Assert.Equal(150, saved.RootElement.GetProperty("items").GetArrayLength());
            foreach (var item in launch.Items.Where((_, i) => i % 2 == 0).Reverse())
            {
                File.WriteAllText(item.ResultPath, JsonSerializer.Serialize(new { scriptId = item.Name }));
            }

            return Task.FromResult(1);
        });

        Dispose(copies);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(launched!.Command));
        Assert.True(launched.Start.ArgumentList.Sum(a => a.Length + 3) < 25_000);
        Assert.False(launched.Start.Environment.ContainsKey("PSModulePath"));
        Assert.False(File.Exists(list));
        for (var i = 0; i < folders.Count; i++)
        {
            Assert.Equal(i % 2 == 0 ? Path.GetFileName(folders[i]) : string.Empty, results[i].ScriptId);
            Assert.Equal(i % 2 != 0, results[i].Error?.Contains("window closed", StringComparison.Ordinal) == true);
        }
    }

    [Fact]
    public async Task AnEarlierResultIsNeverTakenForThisOne()
    {
        using var work = TestPaths.Temp();
        var folder = Remediation(work, "Contoso Agent");
        File.WriteAllText(Path.Combine(folder, IntunePublisher.ResultName), JsonSerializer.Serialize(new { scriptId = Earlier }));

        var copies = RemediationSnapshot.Take([folder]);
        var result = Assert.Single(await IntunePublisher.RunRemediationBatchAsync(copies, (_, _) => Task.FromResult(0)));

        Dispose(copies);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task APublishFromBeforeTheBatchThatTurnsUpInTheHistoryIsNotItsResult()
    {
        using var work = TestPaths.Temp();
        var folder = Remediation(work, "Contoso Agent");
        var copies = RemediationSnapshot.Take([folder]);

        var result = Assert.Single(await IntunePublisher.RunRemediationBatchAsync(copies, (_, _) =>
        {
            RemediationLibrary.AddPublication(folder, new PublishedRemediation { ScriptId = Earlier, PublishedAt = DateTimeOffset.UtcNow.AddDays(-1) });
            return Task.FromResult(0);
        }));

        Dispose(copies);
        Assert.Contains("window closed", result.Error);
    }
}

/// <summary>Ticking remediations on the Remediations page and publishing them together.</summary>
[Collection("Presentation")]
public sealed class PublishSelectedWorkflowTests : IDisposable
{
    private const string NotesId = "6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10";
    private readonly AppHarness _app = new();

    private RemediationsPageViewModel Page => _app.Vm.RemediationsPage;

    public void Dispose() => _app.Dispose();

    /// <summary>Three remediations in the folder. Notes was published before, and Woodgrove Bank is from a project.</summary>
    private async Task<(RemediationEntryViewModel Agent, RemediationEntryViewModel Notes, RemediationEntryViewModel Bank)> StartAsync()
    {
        var root = Path.Combine(_app.Work, "Remediations");
        _app.Vm.SettingsPage.RemediationsFolder = root;
        await BulkRemediation.GenerateAsync([TestPaths.Msi, TestPaths.NsisExe], root);

        var bank = ProjectFactory.CreateForRemovalFromInstaller(TestPaths.NsisExe);
        (bank.App.Name, bank.App.Vendor) = ("Woodgrove Bank", "Woodgrove");
        var source = TestPaths.NewTempDirectory();
        var plan = RemovalPlan.For(bank);
        RemovalRemediation.WriteTo(source, bank, plan);
        RemediationLibrary.Save(root, source, plan);

        _app.Vm.GoToSection("remediations");
        var notes = Entry("Notes");
        RemediationLibrary.AddPublication(notes.Folder, new PublishedRemediation
        {
            ScriptId = NotesId,
            TenantId = "tenant-1",
            DisplayName = notes.DisplayName,
            PublishedAt = DateTimeOffset.Now.AddDays(-2),
            ScriptsHash = RemediationLibrary.ScriptsHash(notes.Folder),
        });
        Page.Refresh();
        return (Entry("Agent"), Entry("Notes"), Entry("Woodgrove Bank"));
    }

    private RemediationEntryViewModel Entry(string app) => Page.Entries.Single(e => e.AppName == app);

    private static void Report(RemediationBatchItem item, string? error = null) => File.WriteAllText(item.ResultPath, JsonSerializer.Serialize(new
    {
        tenantId = "tenant-1",
        scriptId = error is not null ? null : item.UpdateScriptId.Length > 0 ? item.UpdateScriptId : $"new {item.Name}",
        displayName = $"Remove {item.Name}",
        updated = item.UpdateScriptId.Length > 0,
        published = DateTime.UtcNow.ToString("o"),
        error,
    }));

    [Fact]
    public async Task NothingIsTickedUntilSomeoneTicksItAndOnlyTickedRemediationsArePublished()
    {
        var (agent, notes, bank) = await StartAsync();
        Assert.All(Page.Entries, e => Assert.False(e.IsSelected));
        Assert.False(Page.PublishSelectedCommand.CanExecute(null));
        Assert.Equal("Publish selected…", Page.PublishSelectedLabel);

        agent.IsSelected = notes.IsSelected = true;
        Assert.Equal("Publish selected (2)…", Page.PublishSelectedLabel);
        PublishSelectedDialogViewModel? asked = null;
        _app.Dialogs.On<PublishSelectedDialogViewModel>(d =>
        {
            asked = d;
            return true;
        });
        var launches = new List<PublishLaunch>();
        _app.Vm.PublishRunner = (launch, _) =>
        {
            launches.Add(launch);
            Assert.True(agent.IsPublishing && notes.IsPublishing && !bank.IsPublishing);
            Assert.False(Page.CanStartBulk);
            Assert.False(Page.CanPublishSelected);
            Page.Refresh();
            foreach (var item in launch.Items)
            {
                Report(item);
            }

            return Task.FromResult(0);
        };

        await Page.PublishSelectedCommand.ExecuteAsync(null);

        Assert.Equal(2, Assert.Single(launches).Items.Count);
        Assert.Equal("Publish 2 remediations to Intune?", asked!.Title);
        var (added, updated) = (asked.Items.Single(i => i.IsNew), asked.Items.Single(i => !i.IsNew));
        Assert.Equal(agent.DisplayName, added.Name);
        Assert.Equal(notes.DisplayName, updated.Name);
        Assert.Contains($"Updates {notes.DisplayName}, published ", updated.Effect);
        Assert.Contains(NotesId, updated.Effect);

        Assert.Equal("new Agent", Assert.Single(Entry("Agent").Record.Published).ScriptId);
        Assert.Equal([NotesId, NotesId], Entry("Notes").Record.Published.Select(p => p.ScriptId));
        Assert.Empty(Entry("Woodgrove Bank").Record.Published);
        Assert.All(Page.Entries, e => Assert.False(e.IsSelected || e.IsPublishing || e.HasError || e.HasUnpublishedChanges));
        Assert.True(Page.CanStartBulk);
        Assert.Equal("1 published · 1 updated", Page.PublishSummary);
        Assert.Equal("Success", Page.PublishSummaryTone);
    }

    [Fact]
    public async Task CancellingTheQuestionSendsNothingAndKeepsTheTicks()
    {
        var (agent, _, _) = await StartAsync();
        var runs = 0;
        _app.Vm.PublishRunner = (_, _) => Task.FromResult(++runs);
        agent.IsSelected = true;
        _app.Dialogs.Ignore();

        await Page.PublishSelectedCommand.ExecuteAsync(null);

        Assert.Equal(1, _app.Dialogs.Shown);
        Assert.Equal(0, runs);
        Assert.True(agent.IsSelected);
        Assert.False(agent.HasError);
        Assert.False(Page.HasPublishSummary);
    }

    [Fact]
    public async Task AFailureAndAClosedWindowStayWithTheirOwnRemediationsAndFreeEveryRow()
    {
        var (agent, notes, bank) = await StartAsync();
        Page.SelectAllShownCommand.Execute(null);
        Assert.Equal(3, Page.SelectedCount);
        _app.Dialogs.On<PublishSelectedDialogViewModel>(_ => true);
        _app.Vm.PublishRunner = (launch, _) =>
        {
            Report(launch.Items.Single(i => i.Name == "Woodgrove Bank"));
            Report(launch.Items.Single(i => i.Name == "Agent"), "Intune refused it.");
            return Task.FromResult(1);
        };

        await Page.PublishSelectedCommand.ExecuteAsync(null);

        Assert.Equal("Intune refused it.", agent.Error);
        Assert.Contains("window closed", notes.Error);
        Assert.False(bank.HasError);
        Assert.Equal("new Woodgrove Bank", Assert.Single(bank.Record.Published).ScriptId);
        Assert.Empty(agent.Record.Published);
        Assert.Single(notes.Record.Published);
        Assert.All(Page.Entries, e => Assert.True(e.CanChange && !e.IsSelected));
        Assert.Equal("1 published · 2 failed", Page.PublishSummary);
        Assert.Equal("Warning", Page.PublishSummaryTone);
        Assert.Contains(agent.DisplayName, Page.PublishSummaryDetails);
        Page.DismissPublishSummaryCommand.Execute(null);
        Assert.False(Page.HasPublishSummary);
    }

    [Fact]
    public async Task PowerShellThatCannotStartFreesEveryRowAndSaysWhy()
    {
        var (agent, notes, _) = await StartAsync();
        agent.IsSelected = notes.IsSelected = true;
        _app.Dialogs.On<PublishSelectedDialogViewModel>(_ => true);
        IReadOnlyList<RemediationBatchItem> items = [];
        _app.Vm.PublishRunner = (launch, _) =>
        {
            items = launch.Items;
            Assert.All(items, i => Assert.True(File.Exists(i.ScriptPath)));
            throw new System.ComponentModel.Win32Exception("Blocked by your organisation.");
        };

        await Page.PublishSelectedCommand.ExecuteAsync(null);

        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.False(Directory.Exists(Path.GetDirectoryName(i.ScriptPath))));
        Assert.All([agent, notes], e => Assert.True(e.CanChange && e.Error!.Contains("Blocked by your organisation.", StringComparison.Ordinal)));
        Assert.Equal("Error", Page.PublishSummaryTone);
        Assert.True(Page.CanStartBulk);
    }

    [Fact]
    public async Task ScriptsThatCannotReportAreNamedInTheQuestionAndLeftOut()
    {
        var (agent, notes, _) = await StartAsync();
        File.WriteAllText(Path.Combine(agent.Folder, RemovalRemediation.PublishFile), "# From an earlier version");
        agent.IsSelected = notes.IsSelected = true;
        _app.Dialogs.On<PublishSelectedDialogViewModel>(d =>
        {
            Assert.Contains(agent.DisplayName, d.LeftOutText);
            Assert.Equal(notes.DisplayName, Assert.Single(d.Items).Name);
            return true;
        });
        _app.Vm.PublishRunner = (launch, _) =>
        {
            Report(Assert.Single(launch.Items));
            return Task.FromResult(0);
        };

        await Page.PublishSelectedCommand.ExecuteAsync(null);

        Assert.Contains("earlier version of Packwright", agent.Error);
        Assert.False(agent.IsSelected);
        Assert.Equal(2, notes.Record.Published.Count);
    }

    [Theory]
    [InlineData(RemovalRemediation.DetectionFile)]
    [InlineData(RemovalRemediation.RemediationFile)]
    [InlineData(RemovalRemediation.PublishFile)]
    public async Task ARemediationThatChangesWhileTheQuestionIsOpenIsNotSent(string file)
    {
        var (agent, _, _) = await StartAsync();
        agent.IsSelected = true;
        var runs = 0;
        _app.Vm.PublishRunner = (_, _) => Task.FromResult(++runs);
        _app.Dialogs.On<PublishSelectedDialogViewModel>(_ =>
        {
            File.AppendAllText(Path.Combine(agent.Folder, file), "# Changed");
            return true;
        });

        await Page.PublishSelectedCommand.ExecuteAsync(null);

        Assert.Equal(0, runs);
        Assert.All(Page.Entries, e => Assert.False(e.IsPublishing || e.HasError));
        Assert.Contains("changed in the meantime", _app.Vm.Toast);
    }

    [Fact]
    public async Task ARemediationDeletedWhileTheQuestionIsOpenStopsTheBatch()
    {
        var (agent, notes, _) = await StartAsync();
        agent.IsSelected = notes.IsSelected = true;
        var runs = 0;
        _app.Vm.PublishRunner = (_, _) => Task.FromResult(++runs);
        _app.Dialogs.On<PublishSelectedDialogViewModel>(_ =>
        {
            Directory.Delete(notes.Folder, recursive: true);
            return true;
        });

        await Page.PublishSelectedCommand.ExecuteAsync(null);

        Assert.Equal(0, runs);
        Assert.Contains("Nothing was published.", _app.Vm.Toast);
        Assert.Equal(["Agent", "Woodgrove Bank"], Page.Entries.Select(e => e.AppName).Order());
        Assert.All(Page.Entries, e => Assert.True(e.CanChange));
    }

    /// <summary>A project whose scripts were exported to the remediations folder, and its row there.</summary>
    private async Task<(IntunePageViewModel Intune, BuildPageViewModel Build, RemediationEntryViewModel Row)> ProjectAsync()
    {
        _app.Vm.SettingsPage.RemediationsFolder = Path.Combine(_app.Work, "Remediations");
        await _app.CreateAsync(TestPaths.Msi);
        _app.Vm.GoToSection("remediation");
        var intune = Assert.IsType<IntuneHubViewModel>(_app.Vm.CurrentPage).Intune;
        await intune.ExportRemediationCommand.ExecuteAsync(null);
        Page.Refresh();
        _app.Dialogs.On<PublishSelectedDialogViewModel>(_ => true);
        var row = Assert.Single(Page.Entries);
        Assert.Equal(intune.ExportedRemediationPath, row.Folder);
        return (intune, _app.Vm.NavItems.Select(n => n.Page).OfType<OverviewPageViewModel>().Single().Build, row);
    }

    private static Task ExportNewScriptsAsync(IntunePageViewModel intune, string process)
    {
        intune.Project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = process });
        return intune.ExportRemediationCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task AProjectCannotPublishARemediationThatTheListIsPublishing()
    {
        var (intune, build, row) = await ProjectAsync();
        bool[] CanPublish() => [intune.PublishRemediationCommand.CanExecute(null), build.PublishRemediationCommand.CanExecute(null)];
        Assert.Equal([true, true], CanPublish());
        var (onIntune, onBuild) = (0, 0);
        intune.PublishRemediationCommand.CanExecuteChanged += (_, _) => onIntune++;
        build.PublishRemediationCommand.CanExecuteChanged += (_, _) => onBuild++;
        var launches = new List<PublishLaunch>();
        var window = new TaskCompletionSource<int>();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _app.Vm.PublishRunner = (launch, _) =>
        {
            launches.Add(launch);
            opened.TrySetResult();
            return window.Task;
        };

        row.IsSelected = true;
        var batch = Page.PublishSelectedCommand.ExecuteAsync(null);
        Assert.Equal([false, false], CanPublish());
        Assert.True(onIntune > 0 && onBuild > 0);
        (onIntune, onBuild) = (0, 0);
        await intune.PublishRemediationAsync(row.Folder);
        Assert.Equal("Wait until the Remediations page has finished publishing, then publish.", _app.Vm.Toast);

        // The list of remediations is written before the window opens.
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Report(Assert.Single(Assert.Single(launches).Items));
        window.SetResult(0);
        await batch;

        Assert.Equal([true, true], CanPublish());
        Assert.True(onIntune > 0 && onBuild > 0);
        Assert.Single(row.Record.Published);
        Assert.Single(intune.Project.Publishing.Remediations);

        // The same goes for one published by itself.
        window = new();
        var single = Page.PublishCommand.ExecuteAsync(row);
        Assert.Equal([false, false], CanPublish());
        window.SetResult(1);
        await single;
        Assert.Equal([true, true], CanPublish());
        Assert.Equal(2, launches.Count);
    }

    [Fact]
    public async Task AnAutomaticUpdateDuringABatchSaysThatIntuneStillHasTheEarlierScripts()
    {
        var (intune, build, row) = await ProjectAsync();
        _app.Settings.UpdateIntuneAutomatically = true;
        var launches = 0;
        _app.Vm.PublishRunner = async (launch, _) =>
        {
            launches++;
            Report(Assert.Single(launch.Items));
            await ExportNewScriptsAsync(intune, "ContosoAgent");
            Assert.Contains("Intune has the earlier scripts until you publish these.", _app.Vm.Toast);
            return 0;
        };

        row.IsSelected = true;
        await Page.PublishSelectedCommand.ExecuteAsync(null);

        Assert.Equal(1, launches);
        Assert.Single(intune.Project.Publishing.Remediations);
        Assert.True(intune.ExportHasUnpublishedChanges);
        Assert.True(build.RemediationHasUnpublishedChanges);
        Assert.True(row.HasUnpublishedChanges);
    }

    [Fact]
    public async Task ExportingAProjectWhileItsRemediationIsInABatchKeepsTheResult()
    {
        var (intune, _, row) = await ProjectAsync();
        var sent = RemediationLibrary.ScriptsHash(row.Folder);
        _app.Vm.PublishRunner = async (launch, _) =>
        {
            var item = Assert.Single(launch.Items);
            Report(item);
            await ExportNewScriptsAsync(intune, "ContosoAgent");
            Assert.False(File.Exists(item.ResultPath));
            return 0;
        };

        row.IsSelected = true;
        await Page.PublishSelectedCommand.ExecuteAsync(null);

        Assert.False(row.HasError);
        Assert.Equal("1 published", Page.PublishSummary);
        var publication = Assert.Single(row.Record.Published);
        Assert.Equal(("new Agent", sent), (publication.ScriptId, publication.ScriptsHash));
        Assert.True(row.HasUnpublishedChanges);
        Assert.Equal("Update in Intune", row.PublishLabel);

        string? command = null;
        _app.Vm.PublishRunner = (launch, _) =>
        {
            command = launch.Command;
            return Task.FromResult(1);
        };
        await Page.PublishCommand.ExecuteAsync(row);
        Assert.Contains("-UpdateScriptId 'new Agent'", command);
    }

    [Fact]
    public async Task ExportingAProjectWhileItsRowIsPublishedKeepsTheResult()
    {
        var (intune, _, row) = await ProjectAsync();
        var sent = RemediationLibrary.ScriptsHash(row.Folder);
        var (copy, kept) = (string.Empty, Path.Combine(row.Folder, IntunePublisher.ResultName));
        _app.Vm.PublishRunner = async (launch, _) =>
        {
            copy = Path.GetDirectoryName(launch.ResultPath)!;
            var result = JsonSerializer.Serialize(new { scriptId = "new Agent", tenantId = "tenant-1", published = DateTime.UtcNow.ToString("o"), scriptsHash = sent });
            File.WriteAllText(launch.ResultPath, result);
            File.WriteAllText(kept, result);
            await ExportNewScriptsAsync(intune, "ContosoAgent");
            Assert.False(File.Exists(kept));
            Assert.Equal(sent, RemediationLibrary.ScriptsHash(copy));
            return 0;
        };

        await Page.PublishCommand.ExecuteAsync(row);

        Assert.False(row.HasError);
        Assert.StartsWith("Published ", _app.Vm.Toast);
        var publication = Assert.Single(row.Record.Published);
        Assert.Equal(("new Agent", sent), (publication.ScriptId, publication.ScriptsHash));
        Assert.True(row.HasUnpublishedChanges);
        Assert.Equal("Update in Intune", row.PublishLabel);
        Assert.False(Directory.Exists(copy));
    }

    [Fact]
    public async Task ScriptsExportedBeforeTheirTurnInABatchAreNotSent()
    {
        var (intune, _, row) = await ProjectAsync();
        var confirmed = RemediationLibrary.ScriptsHash(row.Folder);
        var copy = string.Empty;
        _app.Vm.PublishRunner = async (launch, _) =>
        {
            await ExportNewScriptsAsync(intune, "ContosoAgent");
            var item = Assert.Single(launch.Items);
            copy = Path.GetDirectoryName(item.ScriptPath)!;
            Assert.Equal(confirmed, RemediationLibrary.ScriptsHash(copy));
            Assert.Equal(row.Folder, Path.GetDirectoryName(item.ResultPath));
            Report(item);
            return 0;
        };

        row.IsSelected = true;
        await Page.PublishSelectedCommand.ExecuteAsync(null);

        Assert.Equal(confirmed, Assert.Single(row.Record.Published).ScriptsHash);
        Assert.True(row.HasUnpublishedChanges);
        Assert.False(Directory.Exists(copy));
    }

    [Fact]
    public async Task AFailedRowShowsAPublishThatReachedItsHistoryMeanwhileAndUpdatesItNext()
    {
        var (agent, _, _) = await StartAsync();
        _app.Dialogs.On<PublishSelectedDialogViewModel>(_ => true);
        _app.Vm.PublishRunner = (_, _) =>
        {
            RemediationLibrary.AddPublication(agent.Folder, new PublishedRemediation { ScriptId = "from before", TenantId = "tenant-1", PublishedAt = DateTimeOffset.UtcNow.AddHours(-1) });
            return Task.FromResult(1);
        };
        agent.IsSelected = true;
        await Page.PublishSelectedCommand.ExecuteAsync(null);
        Assert.Contains("window closed", agent.Error);
        Assert.Equal("from before", Assert.Single(agent.Record.Published).ScriptId);

        // The row can be older than its record, and one published by itself reads that again too.
        RemediationLibrary.AddPublication(agent.Folder, new PublishedRemediation { ScriptId = "the latest", TenantId = "tenant-1", PublishedAt = DateTimeOffset.UtcNow });
        string? command = null;
        _app.Vm.PublishRunner = (launch, _) =>
        {
            command = launch.Command;
            return Task.FromResult(1);
        };
        await Page.PublishCommand.ExecuteAsync(agent);
        Assert.Contains("-UpdateScriptId 'the latest'", command);
    }

    [Fact]
    public async Task AResultThatArrivedWhilePackwrightWasClosedBelongsToTheScriptsThatWereSent()
    {
        var (agent, _, _) = await StartAsync();
        var sent = RemediationLibrary.ScriptsHash(agent.Folder);
        File.AppendAllText(Path.Combine(agent.Folder, RemovalRemediation.DetectionFile), "# Built again");
        File.WriteAllText(Path.Combine(agent.Folder, IntunePublisher.ResultName), JsonSerializer.Serialize(new { scriptId = "new Agent", scriptsHash = sent, published = DateTime.UtcNow.ToString("o") }));

        Page.Refresh();

        Assert.Equal(sent, Assert.Single(RemediationLibrary.ReadSavedRecord(agent.Folder)!.Published).ScriptsHash);
        Assert.True(Entry("Agent").HasUnpublishedChanges);
    }

    [Fact]
    public async Task TicksStayThroughASearchAndARefreshAndGoWhenTheScriptsAreReplaced()
    {
        var (agent, _, _) = await StartAsync();
        agent.IsSelected = true;
        Page.Filter = "Notes";
        Assert.Equal("1 selected, 1 hidden by the search", Page.SelectionText);
        Page.SelectAllShownCommand.Execute(null);
        Assert.Equal(2, Page.SelectedCount);
        Page.Filter = string.Empty;
        Page.Refresh();
        Assert.Equal(["Agent", "Notes"], Page.Entries.Where(e => e.IsSelected).Select(e => e.AppName).Order());

        _app.Dialogs.On<BulkRemediationDialogViewModel>(d => d.RestartIntuneAfterRemoval = true);
        await Page.StartBulkFromPathsAsync([TestPaths.Msi]);

        Assert.Equal("Notes", Page.Entries.Single(e => e.IsSelected).AppName);
        Page.ClearSelectionCommand.Execute(null);
        Assert.False(Page.HasSelection);
    }

    [Fact]
    public async Task TickedRemediationsWaitForAPublishThatAProjectStarted()
    {
        var (agent, _, _) = await StartAsync();
        agent.IsSelected = true;

        Page.OnProjectPublishing(started: true);
        Assert.False(Page.PublishSelectedCommand.CanExecute(null));
        Page.OnProjectPublishing(started: false);
        Assert.True(Page.PublishSelectedCommand.CanExecute(null));
    }
}
