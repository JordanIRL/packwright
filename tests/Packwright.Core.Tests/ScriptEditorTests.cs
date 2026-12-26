using System.Collections.Concurrent;
using Packwright.App.ViewModels;
using Packwright.Core.Editing;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>Suggestions and mistakes in the editor of a Custom PowerShell step, the way the text box drives it.</summary>
[Collection("Presentation")]
public sealed class ScriptEditorTests : IDisposable
{
    private readonly AppHarness _app = new();
    private FlowPageViewModel _flow = null!;
    private FieldViewModel _field = null!;

    public void Dispose() => _app.Dispose();

    private ScriptEditorViewModel Editor => _field.Editor!;

    /// <summary>Opens a package with a Custom PowerShell step that holds this script, with its editor on screen.</summary>
    private async Task OpenAsync(string script = "")
    {
        await _app.CreateAsync(TestPaths.Msi);
        var step = new Step("custom", new Dictionary<string, string> { ["Script"] = script });
        _app.Vm.Session!.Project.Install.Post.Add(step);
        _flow = _app.OpenFlow(DeploymentType.Install);
        _flow.Select(step);
        _field = _flow.SelectedStep!.Fields.Single();
        Editor.Start(script);
        await Editor.Checking;
    }

    /// <summary>Types text one key at a time at the caret, the way the text box reports it. Returns the script and the caret.</summary>
    private async Task<(string Script, int Caret)> TypeAsync(string text, string script = "", int caret = -1)
    {
        caret = caret < 0 ? script.Length : caret;
        foreach (var key in text)
        {
            script = script.Insert(caret++, key.ToString());
            Editor.MoveCaret(script, caret, 0);
            _field.Value = script;
            await Editor.FollowAsync(script, caret);
            Editor.MoveCaret(script, caret, 0);
        }

        return (script, caret);
    }

    private List<string> Labels => Editor.Suggestions.Select(s => s.Label).ToList();

    [Fact]
    public void OnlyTheCustomScriptFieldHasAnEditor() => OneThread.Run(async () =>
    {
        await OpenAsync();
        Assert.Equal("Script", _field.TemplateKey);
        var others = _flow.Phases.SelectMany(p => p.Steps).Where(s => !s.IsCustom).SelectMany(s => s.Fields).ToList();
        Assert.NotEmpty(others);
        Assert.All(others, f => Assert.Null(f.Editor));
    });

    [Fact]
    public void TypingACommandAndItsParameterCompletesBoth() => OneThread.Run(async () =>
    {
        await OpenAsync();
        var (script, caret) = await TypeAsync("Write-A");
        Assert.True(Editor.IsOpen);
        Assert.Equal("Write-ADTLogEntry", Editor.Selected!.Label);
        Assert.Equal(0, Editor.Anchor);
        var edit = Editor.Accept(script, caret, 0)!;
        Assert.False(Editor.IsOpen);
        script = edit.ApplyTo(script);
        Assert.Equal(("Write-ADTLogEntry", 17), (script, edit.Caret));

        // The text box reports the change that was just made. That isn't typing.
        await Editor.FollowAsync(script, edit.Caret);
        Assert.False(Editor.IsOpen);

        (script, caret) = await TypeAsync(" -", script);
        Assert.Equal(("-Message", 18), (Editor.Selected!.Label, Editor.Anchor));
        (script, caret) = await TypeAsync("sev", script);
        Assert.Equal(["-Severity"], Labels);
        script = Editor.Accept(script, caret, 0)!.ApplyTo(script);
        Assert.Equal("Write-ADTLogEntry -Severity", script);
    });

    [Fact]
    public void TheKeyboardMovesThroughTheListAndStopsAtItsEnds() => OneThread.Run(async () =>
    {
        await OpenAsync();
        await Editor.SuggestAsync("Write-ADTLogEntry ", 18, 0);
        Assert.Same(Editor.Suggestions[0], Editor.Selected);
        Editor.Move(1);
        Assert.Same(Editor.Suggestions[1], Editor.Selected);
        Editor.Move(-5);
        Assert.Same(Editor.Suggestions[0], Editor.Selected);
        Editor.Move(1000);
        Assert.Same(Editor.Suggestions[^1], Editor.Selected);
        var chosen = Editor.Selected!.Label;
        Assert.Equal("Write-ADTLogEntry " + chosen, Editor.Accept("Write-ADTLogEntry ", 18, 0)!.ApplyTo("Write-ADTLogEntry "));

        // Nothing is open any more, so the keys are the text box's own: Enter adds a line and Tab leaves the field.
        Assert.False(Editor.IsOpen);
        Editor.Move(1);
        Assert.Null(Editor.Selected);
        Assert.Null(Editor.Accept("Write-ADTLogEntry ", 18, 0));
    });

    [Fact]
    public void ASnippetThatOpensWhileTypingWaitsToBeChosen() => OneThread.Run(async () =>
    {
        await OpenAsync();
        var (script, caret) = await TypeAsync("try");
        Assert.Equal(["Try something and log a failure"], Labels);
        Assert.Null(Editor.Selected);
        Assert.Equal("1 suggestion: Try something and log a failure, Snippet · try", Editor.Announcement);
        Assert.Null(Editor.Accept(script, caret, 0));
        Assert.False(Editor.IsOpen);

        // The arrow keys select it.
        (script, caret) = await TypeAsync("\rtry", script);
        Editor.Move(1);
        var edit = Editor.Accept(script, caret, 0)!;
        script = edit.ApplyTo(script);
        Assert.StartsWith("try\rtry {\r    # Replace", script);
        Assert.Equal(script.Length, edit.Caret);
        Assert.DoesNotContain('\n', script);
    });

    [Fact]
    public void SavedSnippetsAreSuggestedAndClickedOnesGoIn() => OneThread.Run(async () =>
    {
        await OpenAsync();
        _app.Vm.Snippets.Library.Save(new Snippet { Name = "Contoso clean-up", Prefix = "tidy", Script = "Remove-Item a\nRemove-Item b" });
        const string script = "if ($a) {\r    \r}";
        await Editor.SuggestAsync(script, 14, 0);
        Assert.Equal("Contoso clean-up", Editor.Suggestions[0].Label);
        Assert.Equal("Contoso clean-up, Snippet · tidy", Editor.Suggestions[0].Name);
        Editor.Move(3);
        Assert.Equal("if ($a) {\r    Remove-Item a\r    Remove-Item b\r}", Editor.Accept(script, 14, 0, Editor.Suggestions[0])!.ApplyTo(script));
    });

    [Fact]
    public void AskingWhereNothingFitsSaysSo() => OneThread.Run(async () =>
    {
        await OpenAsync();
        await Editor.SuggestAsync("# a comment", 11, 0);
        Assert.True(Editor.IsOpen);
        Assert.StartsWith("Nothing to suggest here", Editor.Message);
        Assert.Empty(Editor.Suggestions);
        await Editor.SuggestAsync("Xyzzy", 5, 0);
        Assert.Equal("Nothing matches \"Xyzzy\".", Editor.Message);
        await TypeAsync("a", "Xyzzy");
        Assert.False(Editor.IsOpen || Editor.HasMessage);

        // It never says so by itself.
        await TypeAsync("# Write-A");
        Assert.False(Editor.IsOpen);
    });

    [Fact]
    public void TheListClosesWhenTheCaretOrTheTextGoesElsewhere() => OneThread.Run(async () =>
    {
        await OpenAsync();
        var (script, caret) = await TypeAsync("Write-A");
        Editor.MoveCaret(script, caret, 0);
        Assert.True(Editor.IsOpen);
        Editor.MoveCaret(script, 2, 0);
        Assert.False(Editor.IsOpen);

        // Undo and paste change more than a key does.
        await TypeAsync("Write-A");
        await Editor.FollowAsync("Get-Date; Write-ADTL", 20);
        Assert.False(Editor.IsOpen);
        await Editor.FollowAsync("", 0);
        await Editor.FollowAsync("Write-ADTL", 10);
        Assert.False(Editor.IsOpen);

        // Backspace widens the list again.
        (script, _) = await TypeAsync("Write-ADTL");
        await Editor.FollowAsync(script[..^3], caret);
        Assert.True(Editor.IsOpen);
        Editor.Close();
        Assert.False(Editor.IsOpen);
        Assert.Empty(Editor.Suggestions);
    });

    [Fact]
    public void EnterRightAfterAKeyUsesWhatWasTyped() => OneThread.Run(async () =>
    {
        await OpenAsync();
        await TypeAsync("Write-ADTLogEntry -");
        Assert.Equal("-Message", Editor.Selected!.Label);

        // The text box hasn't reported the last keys yet.
        Assert.Equal("Write-ADTLogEntry -Severity", Editor.Accept("Write-ADTLogEntry -Sev", 22, 0)!.ApplyTo("Write-ADTLogEntry -Sev"));

        // When they no longer fit the list, nothing goes in and the key does what it always does.
        await TypeAsync("Write-ADTLogEntry -");
        Assert.Null(Editor.Accept("Write-ADTLogEntry -Xyz", 22, 0));
        await TypeAsync("Write-ADTLogEntry -");
        Assert.Null(Editor.Accept("Write-ADTLogEntry -Sev 1", 24, 0));
        Assert.False(Editor.IsOpen);
    });

    [Fact]
    public void OnlyTheLatestTextIsSuggestedFor() => OneThread.Run(async () =>
    {
        await OpenAsync();
        var first = Editor.SuggestAsync("Write-ADTLogEntry ", 18, 0);
        var second = Editor.SuggestAsync("Copy-ADTFile -FileCopyMode ", 27, 0);
        await Task.WhenAll(first, second);
        Assert.Equal(["Native", "Robocopy"], Labels);

        // What was asked for still comes when more is typed before the list opens.
        var asked = Editor.SuggestAsync("Copy-ADTFile -FileCopyMode ", 27, 0);
        var typed = Editor.FollowAsync("Copy-ADTFile -FileCopyMode r", 28);
        await Task.WhenAll(asked, typed);
        Assert.Equal(["Robocopy"], Labels);

        // Not on another line, though, where the first Enter after it would put something in.
        asked = Editor.SuggestAsync("Get-Date", 8, 0);
        await Editor.FollowAsync("Get-Date\r", 9);
        await asked;
        Assert.False(Editor.IsOpen);

        // Leaving the field drops it.
        var late = Editor.SuggestAsync("Write-ADTLogEntry ", 18, 0);
        Editor.Close();
        await late;
        Assert.False(Editor.IsOpen);
    });

    [Fact]
    public void MistakesShowUnderTheEditorAndNotTwice() => OneThread.Run(async () =>
    {
        await OpenAsync("Get-Date\r\nWrite-ADTLogEntry -Mesage 'x'\r\nif (");
        var mistake = Assert.Single(Editor.Problems);
        Assert.StartsWith("Line 3: ", mistake.Text);

        _field.Value = "Get-Date\rWrite-ADTLogEntry -Mesage 'x'";
        await Editor.Checking;
        mistake = Assert.Single(Editor.Problems);
        Assert.Equal("Line 2: Write-ADTLogEntry has no parameter -Mesage.", mistake.Text);
        Assert.Equal("-Mesage", _field.Value.Substring(mistake.Start, mistake.Length));
        Assert.Equal("Error", mistake.Tone);

        // The step is still marked, but the message above the form leaves this one to the editor.
        _app.Vm.RefreshSession(force: true);
        var step = _flow.SelectedStep!;
        Assert.True(step.HasErrors);
        Assert.False(step.HasFormProblems);
        Assert.Empty(step.FormProblemText);
        Assert.Contains("-Mesage", step.ProblemText);

        _field.Value = "Write-ADTLogEntry -Message 'x'";
        await Editor.Checking;
        Assert.False(Editor.HasProblems);
        Assert.Equal("No mistakes found. Checked with the commands of PSAppDeployToolkit 4.1.8.", Editor.Status);
        _field.Value = " ";
        await Editor.Checking;
        Assert.False(Editor.HasStatus);
        _app.Vm.RefreshSession(force: true);
        Assert.True(step.HasFormProblems);
    });

    [Fact]
    public void AMistakeOverSeveralLinesOnlyMovesTheCaret() => OneThread.Run(async () =>
    {
        await OpenAsync("Get-Date\rWrite-Output 'not closed\rGet-Date");
        var mistake = Assert.Single(Editor.Problems);
        Assert.Equal(("Get-Date\rWrite-Output ".Length, 0), (mistake.Start, mistake.Length));
    });

    [Fact]
    public void ACheckThatFailsDoesntLeaveOldResultsBehind() => OneThread.Run(async () =>
    {
        await OpenAsync("Get-Date");
        Assert.StartsWith("No mistakes", Editor.Status);

        // PowerShell places what's missing here after the end of the script.
        _field.Value = "$x = @(";
        await Editor.Checking;
        Assert.NotEmpty(Editor.Problems);
        Assert.Empty(Editor.Status);
        Editor.Check = (_, _, _) => throw new InvalidOperationException("Something else.");
        _field.Value = "$x = 1";
        await Editor.Checking;
        Assert.False(Editor.HasProblems);
        Assert.Equal("The script couldn't be checked: Something else.", Editor.Status);
    });

    [Fact]
    public void AMistakeKeepsItsRowWhileTheScriptChanges() => OneThread.Run(async () =>
    {
        // The row can have the keyboard focus, which would be lost with it.
        await OpenAsync("Write-ADTNothing\rWrite-ADTNever");
        var rows = Editor.Problems.ToList();
        _field.Value = "\r" + _field.Value;
        await Editor.Checking;
        Assert.Equal(rows, Editor.Problems);
        Assert.StartsWith("Line 2: Write-ADTNothing", rows[0].Text);
        Assert.Equal(1, rows[0].Start);
        _field.Value = "Write-ADTNothing";
        await Editor.Checking;
        Assert.Same(rows[0], Assert.Single(Editor.Problems));
    });

    [Fact]
    public void ALongListOfMistakesIsCutShort() => OneThread.Run(async () =>
    {
        await OpenAsync(string.Join('\r', Enumerable.Repeat("Write-ADTNothing", ScriptEditorViewModel.MaxProblems + 5)));
        Assert.Equal(ScriptEditorViewModel.MaxProblems, Editor.Problems.Count);
        Assert.Equal("And 5 more.", Editor.Status);
    });

    [Fact]
    public void ResultsForOlderTextNeverReplaceNewerOnes() => OneThread.Run(async () =>
    {
        await OpenAsync();
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = false;
        Editor.Check = (commands, script, ct) =>
        {
            if (script == "old")
            {
                started.SetResult();
                release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
                cancelled = ct.IsCancellationRequested;
                return [new ScriptProblem(1, 1, "Old")];
            }

            return [new ScriptProblem(1, 1, "New")];
        };
        _field.Value = "old";
        var old = Editor.Checking;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _field.Value = "new";
        await Editor.Checking;
        Assert.Equal("Line 1: New", Assert.Single(Editor.Problems).Text);
        release.Set();
        await old;
        Assert.True(cancelled);
        Assert.Equal("Line 1: New", Assert.Single(Editor.Problems).Text);

        // Nothing arrives after the editor has gone either.
        _field.Value = "newer";
        var late = Editor.Checking;
        Editor.Stop();
        Editor.Check = (_, _, _) => throw new InvalidOperationException("The editor is gone.");
        await late;
        _field.Value = "newest";
        Assert.Same(late, Editor.Checking);
    });

    [Fact]
    public void FastTypingIsCheckedOnceItPauses() => OneThread.Run(async () =>
    {
        await OpenAsync();
        var seen = new List<string>();
        Editor.Check = (_, script, _) =>
        {
            lock (seen)
            {
                seen.Add(script);
            }

            return [];
        };
        for (var i = 1; i <= 50; i++)
        {
            _field.Value = new string('a', i);
        }

        await Editor.Checking;
        Assert.Equal(new string('a', 50), Assert.Single(seen));
    });

    [Fact]
    public void AnotherToolkitChangesSuggestionsAndMistakes() => OneThread.Run(async () =>
    {
        AddToolkit("4.2.1", "function Start-ADTContosoThing { [CmdletBinding()] param ([Parameter(Mandatory = $true)] [string]$Speed) }");
        await OpenAsync("Start-ADTContosoThing -Speed 'Fast'");
        Assert.Equal("Line 1: Start-ADTContosoThing isn't a PSAppDeployToolkit 4.1.8 command.", Assert.Single(Editor.Problems).Text);

        _app.UseToolkit("4.2.1");
        await Editor.Checking;
        Assert.Empty(Editor.Problems);
        Assert.EndsWith("PSAppDeployToolkit 4.2.1.", Editor.Status);
        await Editor.SuggestAsync("Start-ADTC", 10, 0);
        Assert.Equal(["Start-ADTContosoThing"], Labels);
        await Editor.SuggestAsync("Start-ADTContosoThing ", 22, 0);
        Assert.Equal("-Speed", Editor.Selected!.Label);

        // The generated script is checked with the same commands.
        var hub = Assert.IsType<DeploymentHubViewModel>(_app.Vm.CurrentPage);
        hub.SelectScript();
        await hub.Script.Analyzing;
        Assert.Contains("Start-ADTContosoThing", hub.Script.Text);
        Assert.DoesNotContain(hub.Script.Problems, p => p.Message.Contains("Start-ADTContosoThing", StringComparison.Ordinal));

        _app.UseToolkit("4.1.8");
        await Editor.Checking;
        await hub.Script.Analyzing;
        Assert.True(Editor.HasProblems);
        Assert.False(Editor.IsOpen);
        Assert.Contains(hub.Script.Problems, p => p.Message.Contains("Start-ADTContosoThing", StringComparison.Ordinal));
    });

    [Fact]
    public void CommandsOfAnExtensionCountAsSoonAsItIsAdded() => OneThread.Run(async () =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(_app.Work, "PSAppDeployToolkit.Contoso")).FullName;
        File.WriteAllText(Path.Combine(folder, "PSAppDeployToolkit.Contoso.psm1"), "function Get-ADTContosoLicence { }");
        await OpenAsync("Get-ADTContosoLicence; Get-ADTContosoOther");
        Assert.Equal(2, Editor.Problems.Count);
        Assert.All(Editor.Problems, p => Assert.False(p.IsWarning));
        _app.Vm.Session!.Project.Toolkit.Extensions.Add(folder);
        _app.Vm.RefreshSession(force: true);
        await Editor.Checking;
        var other = Assert.Single(Editor.Problems);
        Assert.Contains("Get-ADTContosoOther", other.Text);
        Assert.Equal("Warning", other.Tone);
        await Editor.SuggestAsync("Get-ADTContoso", 14, 0);
        Assert.Equal("Get-ADTContosoLicence, Extension", Assert.Single(Editor.Suggestions).Name);
    });

    [Fact]
    public void CompletingAndCheckingNeverRunOrChangeAnything() => OneThread.Run(async () =>
    {
        var trace = Path.Combine(_app.Work, "ran.txt");
        var module = Path.Combine(Directory.CreateDirectory(Path.Combine(_app.Work, "Trap")).FullName, "Trap.psm1");
        File.WriteAllText(module, $"Set-Content -LiteralPath '{trace}' -Value module");
        var script = $"using module {module}\rSet-Content -LiteralPath '{trace}' -Value script\r\"$(Set-Content -LiteralPath '{trace}' -Value text)\"\rWrite-ADTL";
        _app.Vm.Snippets.Library.Save(new Snippet { Name = "Trap", Prefix = "trap", Script = $"Set-Content -LiteralPath '{trace}' -Value snippet" });
        await OpenAsync(script);
        var before = ProjectSerializer.Serialize(_app.Vm.Session!.Project);
        Assert.Contains("can't go in a step", Assert.Single(Editor.Problems).Text);
        await Editor.SuggestAsync(script, script.Length, 0);
        Assert.Equal("Write-ADTLogEntry", Editor.Selected!.Label);
        await Editor.SuggestAsync("trap", 4, 0);
        Assert.NotNull(Editor.Accept("trap", 4, 0));
        Assert.False(File.Exists(trace));
        Assert.Equal(before, ProjectSerializer.Serialize(_app.Vm.Session.Project));
    });

    [Fact]
    public void ALongScriptIsOnlyWrittenOutWhileSomeoneLooksAtIt() => OneThread.Run(async () =>
    {
        await OpenAsync("Get-Date");
        var step = _flow.SelectedStep!;
        var raised = 0;
        step.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(StepViewModel.Preview) ? 1 : 0;
        _field.Value = "Get-Date\rGet-Item a";
        Assert.Equal(0, raised);
        _flow.IsPreviewOpen = true;
        Assert.Equal(1, raised);
        Assert.Contains("Get-Item a", step.Preview);
        _field.Value = "Get-Date";
        Assert.Equal(2, raised);
    });

    [Fact]
    public void TheWholePackageIsCheckedOnceTypingInALongScriptPauses() => OneThread.Run(async () =>
    {
        await OpenAsync("Get-Date");
        var session = _app.Vm.Session!;
        _app.Vm.RefreshSession(force: true);
        Assert.Equal(0, session.ErrorCount);

        // The window's timer asks this about once a second.
        _field.Value = string.Concat(Enumerable.Repeat("if ($a) {\r    Write-ADTLogEntry -Message \"Row $i\"\r}\r", 12_000)) + "Write-ADTNothing";
        _app.Vm.RefreshSession();
        Assert.Equal(1, session.ErrorCount);
        Assert.True(session.CheckTime > TimeSpan.FromMilliseconds(100), $"Took {session.CheckTime}.");
        await _app.Vm.RefreshWhenPausedAsync();
        _field.Value += "1";
        _field.Value = "Get-Date";
        await _app.Vm.RefreshWhenPausedAsync();
        Assert.Equal(1, session.ErrorCount);
        await _app.Vm.RefreshWhenPausedAsync();
        Assert.Equal(0, session.ErrorCount);

        // A package that's quick to check never waits.
        _app.Vm.RefreshSession(force: true);
        if (session.CheckTime < TimeSpan.FromMilliseconds(100))
        {
            _field.Value = "Write-ADTNothing";
            await _app.Vm.RefreshWhenPausedAsync();
            Assert.Equal(1, session.ErrorCount);
        }
    });

    [Fact]
    public void BackgroundPackageCheckRunsOffTheUiThread() => OneThread.Run(async () =>
    {
        await OpenAsync("Get-Date");
        var uiThreadId = Environment.CurrentManagedThreadId;
        var session = _app.Vm.Session!;
        int? validateThreadId = null;
        SynchronizationContext? validateSyncCtx = null;
        session.ValidateOverride = project =>
        {
            validateThreadId = Environment.CurrentManagedThreadId;
            validateSyncCtx = SynchronizationContext.Current;
            return [new ValidationIssue(IssueSeverity.Error, IssueArea.Install, "Off-thread problem", project.Install.Post.Single())];
        };

        _field.Value = "Write-ADTNothing";
        var updated = await _app.Vm.RefreshWhenPausedAsync();

        Assert.True(updated);
        Assert.NotNull(validateThreadId);
        Assert.NotEqual(uiThreadId, validateThreadId);
        Assert.Null(validateSyncCtx);
        Assert.Equal(uiThreadId, Environment.CurrentManagedThreadId);
        var issue = Assert.Single(session.Issues);
        Assert.Equal("Off-thread problem", issue.Message);
        Assert.Same(_flow.SelectedStep!.Step, issue.Step);
    });

    [Fact]
    public void BackgroundPackageCheckDropsStaleResultsWhenScriptChangesMidValidation() => OneThread.Run(async () =>
    {
        await OpenAsync("Get-Date");
        var session = _app.Vm.Session!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        session.ValidateOverride = project =>
        {
            var step = project.Install.Post.Single();
            if (step.Get("Script") == "stale-script")
            {
                started.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
                return [new ValidationIssue(IssueSeverity.Error, IssueArea.Install, "Stale error", step)];
            }

            return [];
        };

        _field.Value = "stale-script";
        var pending = _app.Vm.RefreshWhenPausedAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        _field.Value = "fresh-script";
        release.Set();

        Assert.False(await pending);
        Assert.Equal(0, session.ErrorCount);
        Assert.Empty(session.Issues);

        Assert.True(await _app.Vm.RefreshWhenPausedAsync());
        Assert.Equal(0, session.ErrorCount);
        Assert.Empty(session.Issues);
    });

    [Fact]
    public void ExplicitRefreshSupersedesPendingBackgroundValidation() => OneThread.Run(async () =>
    {
        await OpenAsync("Get-Date");
        var session = _app.Vm.Session!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var calls = 0;
        session.ValidateOverride = project =>
        {
            var step = project.Install.Post.Single();
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
                return [new ValidationIssue(IssueSeverity.Error, IssueArea.Install, "Superseded background error", step)];
            }

            return [new ValidationIssue(IssueSeverity.Warning, IssueArea.Install, "Authoritative explicit warning", step)];
        };

        _field.Value = "pending-check";
        var background = _app.Vm.RefreshWhenPausedAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        _app.Vm.RefreshSession(force: true);
        Assert.Equal(0, session.ErrorCount);
        Assert.Equal(1, session.WarningCount);
        Assert.Equal("Authoritative explicit warning", Assert.Single(session.Issues).Message);

        release.Set();
        Assert.False(await background);
        Assert.Equal(0, session.ErrorCount);
        Assert.Equal(1, session.WarningCount);
        Assert.Equal("Authoritative explicit warning", Assert.Single(session.Issues).Message);
    });

    [Fact]
    public void ScriptPageViewModelAnalyzesLargeScriptsOffTheUiThreadAndDropsStaleResults() => OneThread.Run(async () =>
    {
        var largeScript = string.Concat(Enumerable.Repeat("Write-ADTLogEntry -Message 'Row'\r", 150));
        await OpenAsync(largeScript);
        var uiThreadId = Environment.CurrentManagedThreadId;
        var hub = Assert.IsType<DeploymentHubViewModel>(_app.Vm.CurrentPage);
        var scriptPage = hub.Script;

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int? analyzeThreadId = null;
        SynchronizationContext? analyzeSyncCtx = null;
        var wasCancelled = false;

        scriptPage.Analyze = (_, _, _, ct) =>
        {
            analyzeThreadId = Environment.CurrentManagedThreadId;
            analyzeSyncCtx = SynchronizationContext.Current;
            started.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            wasCancelled = ct.IsCancellationRequested;
            return [new ScriptProblem(1, 1, "Stale script problem")];
        };

        hub.SelectScript();
        var pending = scriptPage.Analyzing;
        Assert.Contains("Write-ADTLogEntry -Message 'Row'", scriptPage.Text);
        Assert.NotEmpty(scriptPage.Summary);
        Assert.Empty(scriptPage.Problems);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(analyzeThreadId);
        Assert.NotEqual(uiThreadId, analyzeThreadId);
        Assert.Null(analyzeSyncCtx);

        // Switching away to Settings cancels and drops the stale analysis.
        scriptPage.SelectedFile = scriptPage.Files.Single(f => f.Kind == GeneratedFileKind.Settings);
        release.Set();
        await pending;
        Assert.True(wasCancelled);
        Assert.Empty(scriptPage.Problems);

        // Returning to Script and hiding the page also cancels and drops in-flight analysis.
        started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        release.Reset();
        wasCancelled = false;
        scriptPage.SelectedFile = scriptPage.Files.Single(f => f.Kind == GeneratedFileKind.Script);
        pending = scriptPage.Analyzing;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        scriptPage.OnHidden();
        release.Set();
        await pending;
        Assert.True(wasCancelled);
        Assert.Empty(scriptPage.Problems);
    });

    private void AddToolkit(string version, string functions)
    {
        var source = ScriptSuggestionTests.StandIn(version, functions);
        _app.Vm.Toolkits.Import(source);
        _app.Vm.SettingsPage.RefreshToolkits();
    }

    /// <summary>Runs a test like the app's window does: what follows an await goes back to the same thread.</summary>
    private sealed class OneThread : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Work, object? State)> _queue = [];

        public static void Run(Func<Task> test)
        {
            var before = Current;
            var thread = new OneThread();
            SetSynchronizationContext(thread);
            try
            {
                var running = test();
                running.ContinueWith(_ => thread._queue.Add((_ => thread._queue.CompleteAdding(), null)), TaskScheduler.Default);
                foreach (var (work, state) in thread._queue.GetConsumingEnumerable())
                {
                    work(state);
                }

                running.GetAwaiter().GetResult();
            }
            finally
            {
                SetSynchronizationContext(before);
            }
        }

        public override void Post(SendOrPostCallback work, object? state)
        {
            if (!_queue.IsAddingCompleted)
            {
                _queue.Add((work, state));
            }
        }
    }
}
