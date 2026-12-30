using System.Text.RegularExpressions;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Catalog;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

[Collection("Presentation")]
public sealed class SwarmPresentationWinUiAuditTests
{
    [Fact]
    public async Task ScriptEditorOpensSuggestionsWhenWinUiNormalisesLineEndingsToCr()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.Msi);
        var step = StepCatalog.Create("custom", new Dictionary<string, string>
        {
            ["Script"] = "# Prepare install\r\nShow-ADTInstallationWelcome ",
        });
        project.Install.Pre.Add(step);

        var flow = app.OpenFlow(DeploymentType.Install);
        flow.Select(step);
        var field = Assert.Single(flow.SelectedStep!.Fields, f => f.Editor is not null);
        var editor = field.Editor!;

        var changed = new HashSet<string>(StringComparer.Ordinal);
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                changed.Add(e.PropertyName);
            }
        };

        editor.Start(field.Value);
        await editor.Checking;
        changed.Clear();

        // WinUI TextBox with AcceptsReturn="True" normalises \r\n to \r before firing TextChanging.
        const string afterKeystroke = "# Prepare install\rShow-ADTInstallationWelcome -";
        await editor.FollowAsync(afterKeystroke, afterKeystroke.Length);

        Assert.True(editor.IsOpen);
        Assert.NotEmpty(editor.Suggestions);
        Assert.Contains(nameof(ScriptEditorViewModel.Announcement), changed);
        Assert.Contains(nameof(ScriptEditorViewModel.Anchor), changed);
        Assert.Equal(afterKeystroke.Length - 1, editor.Anchor);

        editor.Stop();
    }

    [Fact]
    public async Task ScriptEditorClampsOutOfRangeSelectionsAndNotifiesAnnouncementAndAnchor()
    {
        using var app = new AppHarness();
        app.Dialogs.On<SnippetEditorViewModel>(e =>
        {
            e.Name = "Write log entry";
            e.Prefix = "logentry";
            return true;
        });
        await app.Vm.Snippets.CreateAsync("Write-ADTLogEntry -Message 'Ready'");

        var project = await app.CreateAsync(TestPaths.Msi);
        var step = StepCatalog.Create("custom", new Dictionary<string, string>
        {
            ["Script"] = "Show-ADTInstallationWelcome",
        });
        project.Install.Pre.Add(step);

        var flow = app.OpenFlow(DeploymentType.Install);
        flow.Select(step);
        var editor = Assert.Single(flow.SelectedStep!.Fields, f => f.Editor is not null).Editor!;
        editor.Start("Show-ADTInstallationWelcome");
        await editor.Checking;

        var changed = new List<string>();
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                changed.Add(e.PropertyName);
            }
        };

        // Negative and past-EOF selection bounds must clamp cleanly without throwing.
        await editor.SuggestAsync("Show-ADTInstallationWelcome ", -10, 500);
        Assert.True(editor.IsOpen);
        Assert.Contains(nameof(ScriptEditorViewModel.Announcement), changed);

        changed.Clear();
        editor.Move(1);
        Assert.NotNull(editor.Selected);
        Assert.Contains(nameof(ScriptEditorViewModel.Announcement), changed);

        editor.MoveCaret("Show-ADTInstallationWelcome ", 3, 999);
        Assert.False(editor.IsOpen);

        await editor.FollowAsync("Show-ADTInstallationWelcome -", 999);
        Assert.True(editor.IsOpen);
        Assert.Equal("Show-ADTInstallationWelcome ".Length, editor.Anchor);

        changed.Clear();
        editor.Close();
        Assert.Contains(nameof(ScriptEditorViewModel.Anchor), changed);
        Assert.Equal("Show-ADTInstallationWelcome -".Length, editor.Anchor);

        // Ask at a place with no suggestions to verify Message also notifies Announcement.
        changed.Clear();
        await editor.SuggestAsync("# comment only", 5, 0);
        Assert.True(editor.IsOpen);
        Assert.True(editor.HasMessage);
        Assert.Contains(nameof(ScriptEditorViewModel.Announcement), changed);
        Assert.Equal(editor.Message, editor.Announcement);

        // Out-of-range caret past a snippet prefix must still replace the prefix instead of duplicating it.
        app.Dialogs.On<SnippetPickerViewModel>(_ => true);
        var edit = await editor.PickSnippetAsync("logentry", start: 999, length: -5);
        Assert.NotNull(edit);
        Assert.Equal(0, edit!.Start);
        Assert.Equal("logentry".Length, edit.Length);
        Assert.Equal("Write-ADTLogEntry -Message 'Ready'", edit.ApplyTo("logentry"));

        editor.Stop();
    }

    [Fact]
    public async Task ProjectStaysCleanWhenMultilineTextBoxesNormaliseLineEndingsToCr()
    {
        using var app = new AppHarness();
        var projectPath = Path.Combine(app.Work, "LineEndings.pwproj");
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.App.Description = "First line\r\nSecond line";
        project.Notes = @"Installer share: C:\root\release" + "\n" + "Check licence terms";
        project.Experience.CompletionPrompt.Enabled = true;
        project.Experience.CompletionPrompt.Message = "Done!\r\nYou may reopen the app.";
        project.Experience.Wording.WelcomeCloseMessage = "Please close:\nAll listed apps";
        project.Experience.WelcomeCustomMessage = "Contact IT\r\nExt 1234";

        var custom = StepCatalog.Create("custom", new Dictionary<string, string>
        {
            ["Script"] = @"$tool = 'C:\root\helper.exe'" + "\r\n" + "Write-ADTLogEntry -Message 'Running'",
        });
        custom.Note = "Step note line 1\nStep note line 2";
        project.Install.Post.Add(custom);
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.Script,
            Script = "if (Test-Path 'C:\\root\\app.exe') {\r\n    Write-Output 'Installed'\r\n}",
        });

        ProjectSerializer.Save(project, projectPath);
        app.Vm.OpenSession(project, projectPath);
        var session = app.Vm.Session!;
        Assert.False(session.IsDirty);
        Assert.True(session.IsSavedAndClean);

        // Simulate WinUI AcceptsReturn="True" TextBoxes pushing \r-normalised strings back through TwoWay bindings.
        project.App.Description = project.App.Description.ReplaceLineEndings("\r");
        project.Notes = project.Notes.ReplaceLineEndings("\r");
        project.Experience.CompletionPrompt.Message = project.Experience.CompletionPrompt.Message.ReplaceLineEndings("\r");
        project.Experience.Wording.WelcomeCloseMessage = project.Experience.Wording.WelcomeCloseMessage.ReplaceLineEndings("\r");
        project.Experience.WelcomeCustomMessage = project.Experience.WelcomeCustomMessage.ReplaceLineEndings("\r");
        custom.Set("Script", custom.Get("Script").ReplaceLineEndings("\r"));
        custom.Note = custom.Note.ReplaceLineEndings("\r");
        project.Detection.Rules[0].Script = project.Detection.Rules[0].Script.ReplaceLineEndings("\r");

        Assert.True(await session.RefreshInBackgroundAsync());
        Assert.False(session.IsDirty);
        Assert.True(session.IsSavedAndClean);
        Assert.True(session.IsSavedApartFromPublishing);

        session.Refresh(force: true);
        Assert.False(session.IsDirty);

        // Non-CRLF Unicode line separators (such as U+2028) must NOT be folded to \n.
        project.App.Description = "First line\u2028Second line";
        session.Refresh();
        Assert.True(session.IsDirty);
        project.App.Description = "First line\rSecond line";
        session.Refresh();
        Assert.False(session.IsDirty);

        // Changing an actual character (including a '\r' sequence inside a Windows path like C:\root) marks the session dirty.
        project.Notes = project.Notes.Replace(@"C:\root\release", @"C:\noot\release", StringComparison.Ordinal);
        session.Refresh();
        Assert.True(session.IsDirty);
        Assert.False(session.IsSavedAndClean);
    }

    [Fact]
    public async Task FlowPageRefreshesProgressToolkitActionWhenStepsChange()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.Msi);
        project.Experience.InstallProgress.Enabled = true;
        project.Experience.InstallProgress.StatusMessage = string.Empty;

        var flow = app.OpenFlow(DeploymentType.Install);
        string ProgressSummary() => Assert.Single(flow.Phases[0].ToolkitBefore, a => a.Title == "Progress window").Detail;

        // Starts with an MSI install step, so live Windows Installer percentage is shown.
        Assert.Contains("percentage", ProgressSummary(), StringComparison.OrdinalIgnoreCase);

        // Editing an unrelated field that doesn't change the progress summary keeps the existing ToolkitBefore instance.
        var initialBefore = flow.Phases[0].ToolkitBefore;
        var msiVm = Assert.Single(flow.Phases[1].Steps);
        var extraProps = Assert.Single(msiVm.Fields, f => f.Definition.Name == "AdditionalArgumentList");
        extraProps.Value = "ALLUSERS=1";
        Assert.Same(initialBefore, flow.Phases[0].ToolkitBefore);

        // Disabling the MSI step via StepViewModel.Enabled updates the toolkit action summary immediately.
        msiVm.Enabled = false;
        Assert.Contains("standard message", ProgressSummary(), StringComparison.OrdinalIgnoreCase);

        // Re-enabling via ToggleEnabledCommand restores percentage progress.
        flow.ToggleEnabledCommand.Execute(msiVm);
        Assert.Contains("percentage", ProgressSummary(), StringComparison.OrdinalIgnoreCase);

        // Turning on NoWait on the MSI step means msiexec is not awaited for live percentage.
        var noWait = Assert.Single(msiVm.Fields, f => f.Definition.Name == "NoWait");
        noWait.IsOn = true;
        Assert.Contains("standard message", ProgressSummary(), StringComparison.OrdinalIgnoreCase);
        noWait.IsOn = false;
        Assert.Contains("percentage", ProgressSummary(), StringComparison.OrdinalIgnoreCase);

        // Converting the MSI step to a custom script and adding an EXE step switches to the elapsed-time summary.
        flow.SelectedStep = msiVm;
        flow.ConvertToScriptCommand.Execute(null);
        Assert.Contains("standard message", ProgressSummary(), StringComparison.OrdinalIgnoreCase);

        flow.AddStep(StepCatalog.Get("exe"), flow.Phases[1]);
        flow.SelectedStep!.Step.Set("FilePath", "setup.exe");
        flow.SelectedStep.OnValuesChanged();
        Assert.Contains("elapsed time", ProgressSummary(), StringComparison.OrdinalIgnoreCase);

        // Deleting the EXE step returns to the standard progress summary.
        flow.DeleteCommand.Execute(flow.SelectedStep);
        Assert.Contains("standard message", ProgressSummary(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WelcomePreviewNotifiesShowsAnythingAndFormatsCountdownsSafely()
    {
        var preview = new WelcomePreviewViewModel();
        var notifications = new List<string>();
        preview.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                notifications.Add(e.PropertyName);
            }
        };

        preview.IsVisible = false;
        preview.ShowProgress = false;
        Assert.False(preview.ShowsAnything);
        Assert.Contains(nameof(WelcomePreviewViewModel.ShowsAnything), notifications);

        notifications.Clear();
        preview.ShowRestart = true;
        Assert.True(preview.ShowsAnything);
        Assert.Contains(nameof(WelcomePreviewViewModel.ShowsAnything), notifications);

        notifications.Clear();
        preview.ShowRestart = false;
        preview.ShowCompletion = true;
        Assert.True(preview.ShowsAnything);
        Assert.Contains(nameof(WelcomePreviewViewModel.ShowsAnything), notifications);

        var project = new PackageProject();
        project.Experience.RestartPrompt.Enabled = true;
        project.Experience.RestartPrompt.NoCountdown = false;
        project.Experience.RestartPrompt.CountdownSeconds = 0;

        preview.Update(project, DeploymentType.Install);
        Assert.Equal("Restart prompt · 00:01:00 countdown", preview.RestartHeading);
        Assert.Contains("60 seconds", preview.RestartDetail, StringComparison.Ordinal);

        // Multi-day countdowns (>= 24 hours) must report total hours rather than wrapping modulo 24 hours.
        project.Experience.RestartPrompt.CountdownSeconds = 90061;
        preview.Update(project, DeploymentType.Install);
        Assert.Equal("Restart prompt · 25:01:01 countdown", preview.RestartHeading);
    }

    [Fact]
    public void DialogViewModelNotifiesCloseLabelWhenConfirmLabelChanges()
    {
        var dialog = new TestDialogViewModel();
        var changed = new List<string>();
        dialog.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                changed.Add(e.PropertyName);
            }
        };

        Assert.Equal("Close", dialog.CloseLabel);
        dialog.SetConfirm("Save");
        Assert.Equal("Cancel", dialog.CloseLabel);
        Assert.Contains(nameof(DialogViewModel.CloseLabel), changed);

        changed.Clear();
        dialog.SetConfirm(string.Empty);
        Assert.Equal("Close", dialog.CloseLabel);
        Assert.Contains(nameof(DialogViewModel.CloseLabel), changed);
    }

    [Fact]
    public async Task SessionReplacementTearsDownOldPagesCleanlyAndKeepsPersistentToolSelection()
    {
        using var app = new AppHarness();
        await app.CreateAsync(TestPaths.Msi);
        var firstSession = app.Vm.Session!;

        // Navigate to Settings (a persistent tool page) and open a second session; Settings stays selected.
        app.Vm.GoToSection("settings-general");
        Assert.Same(app.Vm.SettingsPage, app.Vm.CurrentPage);

        var secondProject = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        app.Vm.OpenSession(secondProject, null);
        Assert.Same(app.Vm.SettingsPage, app.Vm.CurrentPage);
        Assert.NotSame(firstSession, app.Vm.Session);

        // Navigate to a session page, then close the project cleanly.
        app.Vm.GoToSection("overview");
        Assert.IsType<OverviewPageViewModel>(app.Vm.CurrentPage);
        app.Dialogs.Answer = 1; // Don't save
        await app.Vm.CloseProjectCommand.ExecuteAsync(null);
        Assert.Null(app.Vm.Session);
        Assert.Same(app.Vm.Home, app.Vm.CurrentPage);
    }

    [Fact]
    public async Task ApplicationExtensionsGuardSessionSwitchesAndRefreshSigningImmediately()
    {
        using var app = new AppHarness();
        var extDir = Path.Combine(app.Work, "PSAppDeployToolkit.ContosoExt");
        Directory.CreateDirectory(extDir);
        File.WriteAllText(Path.Combine(extDir, "PSAppDeployToolkit.ContosoExt.psd1"), "@{ RootModule = 'PSAppDeployToolkit.ContosoExt.psm1'; ModuleVersion = '1.0.0' }");
        File.WriteAllText(Path.Combine(extDir, "PSAppDeployToolkit.ContosoExt.psm1"), "function Invoke-ADTContosoThing { }");

        await app.CreateAsync(TestPaths.Msi);
        var firstSession = app.Vm.Session!;
        firstSession.Project.Signing.Enabled = true;

        app.Vm.GoToSection("overview");
        var overview = Assert.IsType<OverviewPageViewModel>(app.Vm.CurrentPage);
        var appPage = overview.Application;

        // Adding an extension updates SigningViewModel.Files immediately without waiting for a tab change.
        app.Dialogs.FolderPath = extDir;
        await appPage.AddExtensionFolderCommand.ExecuteAsync(null);
        Assert.Contains(overview.Build.Signing.Files, f => f.Contains("ContosoExt", StringComparison.OrdinalIgnoreCase));

        // Removing the custom extension immediately refreshes SigningViewModel.Files as well.
        var customRow = Assert.Single(appPage.CustomExtensions);
        appPage.RemoveCustomExtensionCommand.Execute(customRow);
        Assert.DoesNotContain(overview.Build.Signing.Files, f => f.Contains("ContosoExt", StringComparison.OrdinalIgnoreCase));

        // If the session changes while PickFolderAsync is open, AddExtensionFolder must not mutate the old session.
        var pickerTcs = new TaskCompletionSource<string?>();
        var gatedDialogs = new GatedFolderDialogs(pickerTcs.Task);
        using var main2 = new MainWindowViewModel(gatedDialogs, app.Settings, app.Vm.Toolkits, app.Vm.Extensions);
        main2.OpenSession(ProjectFactory.CreateFromInstaller(TestPaths.Msi), null);
        main2.GoToSection("overview");
        var oldSession = main2.Session!;
        var oldAppPage = Assert.IsType<OverviewPageViewModel>(main2.CurrentPage).Application;

        var pendingAdd = oldAppPage.AddExtensionFolderCommand.ExecuteAsync(null);
        main2.OpenSession(ProjectFactory.CreateFromInstaller(TestPaths.NsisExe), null);
        pickerTcs.SetResult(extDir);
        await pendingAdd;

        Assert.Empty(oldSession.Project.Toolkit.Extensions);
        Assert.Empty(main2.Session!.Project.Toolkit.Extensions);
    }

    [Fact]
    public async Task PackageFileViewModelTracksModelPropertyChangesAndDetachesOnRemove()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.Msi);
        var subDir = Directory.CreateDirectory(Path.Combine(app.Work, "Sub")).FullName;
        var extraPath = Path.Combine(subDir, "settings.json");
        File.WriteAllText(extraPath, "{}");

        app.Vm.GoToSection("files");
        var hub = Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage);
        var filesPage = hub.Files;
        await filesPage.AddPathsAsync([extraPath]);

        var row = Assert.Single(filesPage.Files, f => f.Name == "settings.json");
        var changed = new HashSet<string>(StringComparer.Ordinal);
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                changed.Add(e.PropertyName);
            }
        };

        // Mutating the underlying model directly (for example when ProjectSerializer.Save rebases SourcePath) notifies the row.
        row.File.Folder = PackageFolder.Files;
        row.File.SubFolder = "Config";
        var projectFile = Path.Combine(app.Work, "Pkg.pwproj");
        ProjectSerializer.Save(project, projectFile);

        Assert.Contains(nameof(PackageFileViewModel.Folder), changed);
        Assert.Contains(nameof(PackageFileViewModel.FolderBadge), changed);
        Assert.Contains(nameof(PackageFileViewModel.SubFolder), changed);
        Assert.Contains(nameof(PackageFileViewModel.Destination), changed);
        Assert.Contains(nameof(PackageFileViewModel.SourcePath), changed);
        Assert.Equal(@"Files\Config\settings.json", row.Destination);

        // Removing the row detaches its model PropertyChanged subscription.
        filesPage.RemoveCommand.Execute(row);
        changed.Clear();
        row.File.SubFolder = "Detached";
        Assert.Empty(changed);
    }

    [Fact]
    public void EveryWinUiXamlToneStaticResourceAndStepIconResolvesCleanly()
    {
        var xamlDir = Path.Combine(AppContext.BaseDirectory, "Xaml");
        var xamlFiles = Directory.GetFiles(xamlDir, "*.xaml", SearchOption.AllDirectories);
        Assert.NotEmpty(xamlFiles);

        var genericText = File.ReadAllText(Path.Combine(xamlDir, "Themes", "Generic.xaml"));
        var controlStates = ParseControlVisualStates(genericText);
        Assert.NotEmpty(controlStates["c:GlyphIcon"]);
        Assert.NotEmpty(controlStates["c:StatusBadge"]);
        Assert.NotEmpty(controlStates["c:ToneBorder"]);

        // Global keys from App.xaml, Styles/Theme.xaml, Themes/Generic.xaml, and WinUI's built-in XamlControlsResources.
        var globalKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "AccentButtonStyle",
            "BodyStrongTextBlockStyle",
            "BodyTextBlockStyle",
            "CaptionTextBlockStyle",
            "ControlCornerRadius",
            "DefaultContentDialogStyle",
            "DefaultListViewItemStyle",
            "OverlayCornerRadius",
            "SubtitleTextBlockStyle",
            "SubtleButtonStyle",
            "TitleTextBlockStyle",
        };
        foreach (var globalFile in new[]
        {
            Path.Combine(xamlDir, "App.xaml"),
            Path.Combine(xamlDir, "Styles", "Theme.xaml"),
            Path.Combine(xamlDir, "Themes", "Generic.xaml"),
        })
        {
            foreach (Match m in Regex.Matches(File.ReadAllText(globalFile), @"x:Key=""([^""]+)"""))
            {
                globalKeys.Add(m.Groups[1].Value);
            }
        }

        var knownIcons = LoadWinUiIconKeys();
        var missingResources = new List<string>();
        var invalidTones = new List<string>();
        var missingIcons = new List<string>();

        foreach (var file in xamlFiles)
        {
            var text = File.ReadAllText(file);
            var viewName = Path.GetFileName(file);
            var localKeys = new HashSet<string>(globalKeys, StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(text, @"x:Key=""([^""]+)"""))
            {
                localKeys.Add(m.Groups[1].Value);
            }

            foreach (Match m in Regex.Matches(text, @"\{StaticResource\s+([^}\s,]+)"))
            {
                var key = m.Groups[1].Value;
                if (!localKeys.Contains(key))
                {
                    missingResources.Add($"{viewName}: {key}");
                }
            }

            foreach (Match m in Regex.Matches(text, @"<(c:\w+)[^>]*?\sTone=""([^""{]+)""", RegexOptions.Singleline))
            {
                var control = m.Groups[1].Value;
                var tone = m.Groups[2].Value;
                if (!controlStates.TryGetValue(control, out var states) || !states.Contains(tone))
                {
                    invalidTones.Add($"{viewName}: {control} Tone=\"{tone}\"");
                }
            }

            if (knownIcons.Count > 0)
            {
                foreach (Match m in Regex.Matches(text, @"IconKey=""([^""{]+)"""))
                {
                    var icon = m.Groups[1].Value;
                    if (!knownIcons.Contains(icon))
                    {
                        missingIcons.Add($"{viewName}: IconKey=\"{icon}\"");
                    }
                }
            }
        }

        if (knownIcons.Count > 0)
        {
            foreach (var def in StepCatalog.All)
            {
                var mapped = StepIcons.For(def);
                if (!knownIcons.Contains(mapped))
                {
                    missingIcons.Add($"StepCatalog '{def.Id}': '{def.Icon}' -> '{mapped}'");
                }
            }
        }

        Assert.Empty(missingResources);
        Assert.Empty(invalidTones);
        Assert.Empty(missingIcons);
    }

    private static Dictionary<string, HashSet<string>> ParseControlVisualStates(string genericXaml)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var chunks = Regex.Split(genericXaml, @"<Style\s+TargetType=""");
        for (var i = 1; i < chunks.Length; i++)
        {
            var chunk = chunks[i];
            var quote = chunk.IndexOf('"');
            if (quote <= 0)
            {
                continue;
            }

            var targetType = chunk[..quote];
            var states = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(chunk, @"<VisualState\s+x:Name=""([^""]+)"""))
            {
                states.Add(m.Groups[1].Value);
            }

            result[targetType] = states;
        }

        return result;
    }

    private static HashSet<string> LoadWinUiIconKeys()
    {
        var icons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Packwright.WinUI", "Services", "Icons.cs");
            if (File.Exists(candidate))
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(candidate), @"\[""([^""]+)""\]\s*="))
                {
                    icons.Add(m.Groups[1].Value);
                }

                break;
            }

            dir = dir.Parent;
        }

        return icons;
    }

    private sealed class TestDialogViewModel : DialogViewModel
    {
        public override string Title => "Test dialog";

        public void SetConfirm(string label) => ConfirmLabel = label;
    }

    private sealed class GatedFolderDialogs(Task<string?> pickFolder) : IDialogs
    {
        public Task<string?> OpenFileAsync(string title, params FileType[] types) => Task.FromResult<string?>(null);

        public Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FileType[] types) => Task.FromResult<string?>(null);

        public Task<string?> PickFolderAsync(string title) => pickFolder;

        public Task<int> AskAsync(string title, string message, params string[] buttons) => Task.FromResult(0);

        public Task<InstallerUpdateChoice> ConfirmInstallerUpdateAsync(Core.InstallerUpdate update, KeepPreviousOffer? keep) => Task.FromResult(InstallerUpdateChoice.Cancel);

        public Task<bool> ShowAsync(DialogViewModel dialog) => Task.FromResult(false);

        public Task CopyTextAsync(string text) => Task.CompletedTask;
    }
}
