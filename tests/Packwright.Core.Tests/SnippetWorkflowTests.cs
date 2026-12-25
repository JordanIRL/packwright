using Packwright.App.ViewModels;
using Packwright.Core.Generation;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

/// <summary>Finding, inserting and saving PowerShell snippets in the app.</summary>
[Collection("Presentation")]
public sealed class SnippetWorkflowTests : IDisposable
{
    private readonly AppHarness _app = new();

    private FakeDialogs Dialogs => _app.Dialogs;

    private SavedLibrary<Snippet> Library => _app.Vm.Snippets.Library;

    public void Dispose() => _app.Dispose();

    private async Task<FlowPageViewModel> OpenAsync()
    {
        Dialogs.Answer = 1;
        await _app.CreateAsync(TestPaths.Msi);
        return _app.OpenFlow(DeploymentType.Install);
    }

    [Fact]
    public async Task ASnippetGoesInAtTheCaretInPlaceOfItsPrefix()
    {
        Library.Save(new Snippet { Name = "Wait a bit", Prefix = "pause", Script = "if ($true) {\n    Start-Sleep 5\n}" });
        var flow = await OpenAsync();
        const string script = "try {\r    pause\r}\rcatch { }";
        var caret = script.IndexOf("pause", StringComparison.Ordinal) + 5;
        Dialogs.On<SnippetPickerViewModel>(picker =>
        {
            Assert.Equal("Insert", picker.ConfirmLabel);
            Assert.Equal("pause", picker.SearchText);
            Assert.Equal("Wait a bit", picker.Selected!.Name);
            return true;
        });
        var edit = await flow.PickSnippetAsync(script, caret, 0);
        Assert.Equal("try {\r    if ($true) {\r        Start-Sleep 5\r    }\r}\rcatch { }", edit!.ApplyTo(script));

        // The prefix also goes when another snippet is chosen from the list.
        Dialogs.On<SnippetPickerViewModel>(picker =>
        {
            picker.SearchText = "json";
            return true;
        });
        Assert.StartsWith("try {\r    $path = ", (await flow.PickSnippetAsync(script, caret, 0))!.ApplyTo(script));

        // Any other word before the caret stays, and doesn't narrow the search.
        Dialogs.On<SnippetPickerViewModel>(picker =>
        {
            Assert.Empty(picker.SearchText);
            return false;
        });
        Assert.Null(await flow.PickSnippetAsync("Get-Thing", 9, 0));

        // Part of a prefix is just a word. It would stay in the script, so it doesn't start the search either.
        Assert.Null(await flow.PickSnippetAsync("wa", 2, 0));
    }

    [Fact]
    public async Task ASnippetCanBecomeAStepOfItsOwn()
    {
        var flow = await OpenAsync();
        var project = _app.Vm.Session!.Project;
        flow.Phases[2].AddCommand.Execute(null);
        Dialogs.On<SnippetPickerViewModel>(picker =>
        {
            Assert.Equal("Add step", picker.ConfirmLabel);
            picker.SearchText = "json";
            Assert.True(picker.IsExample);
            return true;
        });
        await flow.Palette.AddSnippetCommand.ExecuteAsync(null);
        var step = Assert.Single(project.Install.Post);
        Assert.Equal("custom", step.Type);
        Assert.Equal(SnippetExamples.All.Single(e => e.Prefix == "json").Script, step.Get("Script"));
        Assert.Same(step, flow.SelectedStep!.Step);
        Assert.False(flow.Palette.IsOpen);
        _app.Vm.RefreshSession(force: true);
        Assert.Equal(0, _app.Vm.Session.ErrorCount);

        // Cancelling adds nothing.
        flow.Phases[2].AddCommand.Execute(null);
        Dialogs.On<SnippetPickerViewModel>(_ => false);
        await flow.Palette.AddSnippetCommand.ExecuteAsync(null);
        Assert.Single(project.Install.Post);
        Assert.True(flow.Palette.IsOpen);
    }

    [Fact]
    public async Task TheListManagesOwnSnippetsAndLeavesExamplesAlone()
    {
        var flow = await OpenAsync();
        var examples = SnippetExamples.All.Select(e => e.Script).ToList();
        var actions = new Queue<Action<SnippetPickerViewModel>>();
        var editors = new Queue<Func<SnippetEditorViewModel, bool>>();
        var seen = new List<string>();
        Dialogs.OnAny(dialog =>
        {
            if (dialog is SnippetEditorViewModel editor)
            {
                return editors.Dequeue()(editor);
            }

            var picker = Assert.IsType<SnippetPickerViewModel>(dialog);
            seen.Add(picker.Selected?.Name ?? "nothing");
            if (actions.TryDequeue(out var act))
            {
                act(picker);
            }

            return false;
        });

        // Copy an example, change the copy, and create another snippet that wants the same prefix.
        actions.Enqueue(p =>
        {
            Assert.False(p.EditCommand.CanExecute(null) || p.DeleteCommand.CanExecute(null));
            p.CopyExampleCommand.Execute(null);
        });
        editors.Enqueue(e =>
        {
            Assert.Equal(("Write to the log", "log"), (e.Name, e.Prefix));
            e.Script = "Write-ADTLogEntry -Message 'Mine'";
            return true;
        });
        actions.Enqueue(p => p.NewCommand.Execute(null));
        editors.Enqueue(e =>
        {
            Assert.False(e.CanConfirm || e.HasProblem);
            e.Name = "Broken";
            e.Script = "if (";
            Assert.True(e.CanConfirm);
            Assert.StartsWith("Line 1", e.Diagnostics);
            e.Script = "Write-ADTLogEntry -Mesage 'x'";
            Assert.Contains("Mesage", e.Diagnostics);
            e.Prefix = "LOG";
            Assert.False(e.CanConfirm);
            Assert.Contains("already uses the prefix log", e.Problem);
            e.Prefix = "";
            e.Tags = "one, two,,ONE";
            return true;
        });
        actions.Enqueue(p => p.DuplicateCommand.Execute(null));
        actions.Enqueue(p =>
        {
            Dialogs.Answer = 0;
            p.DeleteCommand.Execute(null);
        });
        await _app.Vm.Snippets.PickAsync("Insert");

        Assert.Equal(["Write to the log", "Write to the log", "Broken", "Broken", "Broken copy"], seen);
        Assert.Equal(["one", "two"], _app.Vm.Snippets.Items.Single(s => s.Name.StartsWith("Broken", StringComparison.Ordinal)).Tags);
        Assert.Equal("Write-ADTLogEntry -Message 'Mine'", _app.Vm.Snippets.Items.Single(s => s.Prefix == "log").Script);
        Assert.Equal(examples, SnippetExamples.All.Select(e => e.Script));
        Assert.NotNull(flow);
    }

    [Fact]
    public async Task TypingInTheSearchBoxSelectsTheBestMatch()
    {
        var flow = await OpenAsync();
        Dialogs.On<SnippetPickerViewModel>(picker =>
        {
            Assert.Equal("log", picker.Selected!.Prefix);
            foreach (var text in new[] { "t", "tr", "try" })
            {
                picker.SearchText = text;
                Assert.Same(picker.Rows[0], picker.Selected);
            }

            Assert.Equal("try", picker.Selected!.Prefix);
            return true;
        });
        Assert.StartsWith("try {", (await flow.PickSnippetAsync(string.Empty, 0, 0))!.Text);
    }

    [Fact]
    public async Task CommandsFromThePackagesExtensionsAreNotMistakes()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_app.Work, "PSAppDeployToolkit.Contoso")).FullName;
        File.WriteAllText(Path.Combine(folder, "PSAppDeployToolkit.Contoso.psm1"), "function Get-ADTContosoLicence { }");
        var flow = await OpenAsync();
        var warnings = new List<string>();
        Dialogs.On<SnippetEditorViewModel>(editor =>
        {
            warnings.Add(editor.Diagnostics);
            return false;
        });
        await flow.SaveSnippetAsync("Get-ADTContosoLicence", 0, 0);
        _app.Vm.Session!.Project.Toolkit.Extensions.Add(folder);
        await flow.SaveSnippetAsync("Get-ADTContosoLicence", 0, 0);
        Assert.Contains("Get-ADTContosoLicence", warnings[0]);
        Assert.Empty(warnings[1]);
    }

    [Fact]
    public async Task SavingSearchingAndPreviewingNeverRunASnippet()
    {
        var trace = Path.Combine(_app.Work, "ran.txt");
        var script = $"Set-Content -LiteralPath '{trace}' -Value 1\n$(Set-Content -LiteralPath '{trace}' -Value 2)";
        var flow = await OpenAsync();
        var before = ProjectSerializer.Serialize(_app.Vm.Session!.Project);
        Dialogs.On<SnippetEditorViewModel>(editor =>
        {
            editor.Name = "Trap";
            return true;
        });
        await flow.SaveSnippetAsync("    " + script.Replace("\n", "\r    ", StringComparison.Ordinal), 0, 0);
        Assert.Equal(script, _app.Vm.Snippets.Items.Single().Script);
        Dialogs.On<SnippetPickerViewModel>(picker =>
        {
            picker.SearchText = "trap set-content";
            Assert.Equal(script, picker.Script);
            picker.SearchText = "nothing like it";
            Assert.True(picker.IsEmpty);
            Assert.False(picker.CanConfirm);
            return false;
        });
        await flow.PickSnippetAsync(string.Empty, 0, 0);
        Assert.False(File.Exists(trace));
        Assert.Equal(before, ProjectSerializer.Serialize(_app.Vm.Session.Project));
    }

    [Fact]
    public async Task SnippetsCanBeSharedAsFilesWithoutTakingAPrefixInUse()
    {
        Library.Save(new Snippet { Name = "Mine", Prefix = "go", Script = "a" });
        _app.Vm.Snippets.Refresh();
        Dialogs.SavePath = Path.Combine(_app.Work, "mine.pwsnippet");
        await _app.Vm.Snippets.ExportAsync(_app.Vm.Snippets.Items.Single());
        Dialogs.On<SnippetEditorViewModel>(editor => editor.Name == "Mine (2)" && editor.Prefix.Length == 0);
        await _app.Vm.Home.OpenDroppedAsync(Dialogs.SavePath);
        Assert.Equal(["Mine", "Mine (2)"], _app.Vm.Snippets.Items.Select(s => s.Name));
        File.WriteAllText(Dialogs.SavePath, "{ }");
        await _app.Vm.Home.OpenDroppedAsync(Dialogs.SavePath);
        Assert.Equal("Couldn't import the snippet", Dialogs.Asked[^1].Title);
        Assert.Equal(2, _app.Vm.Snippets.Items.Count);
    }

    [Fact]
    public void ScriptsTypedInTheAppKeepTheirLinesInTheGeneratedStep()
    {
        // The editor puts a lone carriage return between lines.
        var step = StepGroupTests.Make("custom", ("Script", "if ($true) {\r    'a'\r}"));
        Assert.Equal(["if ($true) {", "    'a'", "}"], StepEmitter.Emit(step, includeComment: false));
    }
}
