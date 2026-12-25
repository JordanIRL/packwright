using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

/// <summary>Saving, choosing and managing package templates in the app.</summary>
[Collection("Presentation")]
public sealed class TemplateWorkflowTests : IDisposable
{
    private sealed class TestUiPlatform : UiPlatform
    {
        public override IUiTimer CreateTimer(TimeSpan interval, Action tick) => new NoOpTimer();

        public override void Post(Action action) => action();

        public override void ApplyTheme(string theme)
        {
        }

        private sealed class NoOpTimer : IUiTimer
        {
            public void Start()
            {
            }

            public void Stop()
            {
            }
        }
    }

    private sealed class Dialogs : IDialogs
    {
        public string? OpenPath { get; set; }

        public string? SavePath { get; set; }

        public int Answer { get; set; }

        /// <summary>Works the dialog the way a person would. True confirms it.</summary>
        public Func<TemplateReviewViewModel, bool> Review { get; set; } = _ => false;

        public List<(string Title, string Message)> Asked { get; } = [];

        public Task<string?> OpenFileAsync(string title, params FileType[] types) => Task.FromResult(OpenPath);

        public Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FileType[] types) => Task.FromResult(SavePath);

        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);

        public Task<int> AskAsync(string title, string message, params string[] buttons)
        {
            Asked.Add((title, message));
            return Task.FromResult(Answer);
        }

        public Task<bool> ConfirmInstallerUpdateAsync(InstallerUpdate update) => Task.FromResult(true);

        public Task<bool> ShowAsync(DialogViewModel dialog)
        {
            var review = Assert.IsType<TemplateReviewViewModel>(dialog);
            var confirmed = Review(review);
            Assert.True(!confirmed || review.CanConfirm, "The dialog was confirmed while its button was off.");
            return Task.FromResult(confirmed);
        }

        public Task CopyTextAsync(string text) => Task.CompletedTask;
    }

    private readonly TestPaths.TempDirectory _work = TestPaths.Temp();
    private readonly Dialogs _dialogs = new();
    private readonly AppSettings _settings;
    private readonly MainWindowViewModel _vm;

    public TemplateWorkflowTests()
    {
        UiPlatform.Current = new TestUiPlatform();
        var toolkits = new ToolkitLibrary(Path.Combine(_work, "Toolkits"));
        AddToolkit(toolkits, "4.1.8");
        AddToolkit(toolkits, "4.2.0");
        _settings = new AppSettings { StorageFolder = _work, DefaultToolkitVersion = "4.1.8", Author = "Packaging team", Company = "Contoso IT" };
        _vm = new MainWindowViewModel(_dialogs, _settings, toolkits);
    }

    public void Dispose()
    {
        _vm.Dispose();
        _work.Dispose();
    }

    private void AddToolkit(ToolkitLibrary library, string version)
    {
        var folder = Path.Combine(_work, "src-" + version);
        Directory.CreateDirectory(Path.Combine(folder, "PSAppDeployToolkit"));
        File.WriteAllBytes(Path.Combine(folder, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
        File.WriteAllText(Path.Combine(folder, "PSAppDeployToolkit", "PSAppDeployToolkit.psd1"), $"@{{ ModuleVersion = '{version}' }}");
        library.Import(folder);
    }

    private void UseToolkit(string version) => _vm.SettingsPage.Toolkits.Single(t => t.Version == version).MakeDefaultCommand.Execute(null);

    /// <summary>Creates a package the way Start does, without looking its installer up online.</summary>
    private async Task<PackageProject> CreateAsync(string installer)
    {
        await _vm.Home.OpenDroppedAsync(installer);
        _vm.GoToSection("installer");
        Assert.IsType<InstallerHubViewModel>(_vm.CurrentPage).Installer.StopChecks();
        return _vm.Session!.Project;
    }

    private async Task<PackageProject> ConfiguredMsiAsync()
    {
        var project = await CreateAsync(TestPaths.Msi);
        ExperiencePresets.Apply(project.Experience.InstallWelcome, ExperiencePreset.AlwaysAsk);
        project.Experience.InstallWelcome.DeferTimes = 5;
        project.Toolkit.FluentAccentColor = "0xFF5C2E91";
        project.Toolkit.LogPath = @"C:\Logs\Apps";
        project.Toolkit.CompressLogs = true;
        return project;
    }

    private async Task<TemplateRowViewModel> SaveTemplateAsync(string name, params TemplateSection[] sections)
    {
        _dialogs.Review = review =>
        {
            review.Name = name;
            foreach (var section in review.Sections.Where(_ => sections.Length > 0))
            {
                section.IsIncluded = sections.Contains(section.Section);
            }

            return true;
        };
        await _vm.SaveAsTemplateCommand.ExecuteAsync(null);
        _dialogs.Review = _ => false;
        return _vm.Templates.Rows.Single(r => r.Name == name);
    }

    private void Choose(string? name) =>
        _vm.Templates.SelectedChoice = _vm.Templates.Choices.Single(c => c.Display == (name ?? "No template"));

    /// <summary>The project as text without the values that differ each time one is made.</summary>
    private static string Comparable(PackageProject project)
    {
        var copy = ProjectSerializer.Snapshot(project);
        foreach (var (_, _, step) in copy.AllSteps())
        {
            step.Id = Guid.Empty;
        }

        foreach (var file in copy.Files)
        {
            file.Analysis = null;
        }

        return ProjectSerializer.Serialize(copy);
    }

    [Fact]
    public async Task ATemplateFromAnMsiOnlyChangesTheChosenSettingsOfAnUnrelatedExe()
    {
        _dialogs.Answer = 1;
        var plain = ProjectSerializer.Snapshot(await CreateAsync(TestPaths.NsisExe));
        var source = await ConfiguredMsiAsync();
        source.Intune.InstallExperience = "user";
        source.Publishing.History.Add(new PublishedApp { TenantId = "tenant", AppId = "published" });

        // The groups changed in the package are offered. The account comes from the installer, so it isn't.
        TemplateReviewViewModel? shown = null;
        _dialogs.Review = review =>
        {
            shown = review;
            Assert.False(review.CanConfirm);
            review.Name = "User-facing upgrade";
            return true;
        };
        await _vm.SaveAsTemplateCommand.ExecuteAsync(null);
        Assert.Equal([TemplateSection.Prompts, TemplateSection.Branding, TemplateSection.Logging], shown!.Sections.Where(s => s.IsIncluded).Select(s => s.Section));
        Assert.Equal("Saved the template \"User-facing upgrade\".", _vm.Toast);

        Choose("User-facing upgrade");
        var project = await CreateAsync(TestPaths.NsisExe);
        Assert.Equal("Used the template \"User-facing upgrade\".", _vm.Toast);
        Assert.NotEqual(Comparable(plain), Comparable(project));

        // Putting the chosen settings back gives the package made without a template, so nothing else changed.
        Assert.Equal(5, project.Experience.InstallWelcome.DeferTimes);
        ExperiencePresets.Apply(project.Experience.InstallWelcome, ExperiencePresets.Default);
        project.Toolkit.FluentAccentColor = string.Empty;
        project.Toolkit.LogPath = string.Empty;
        project.Toolkit.CompressLogs = false;
        Assert.Equal(Comparable(plain), Comparable(project));
        Assert.Contains("Fabrikam", project.App.Vendor);
        Assert.Equal("system", project.Intune.InstallExperience);
        Assert.Empty(project.Publishing.History);
        Assert.Equal("4.1.8", project.Toolkit.Version);
    }

    [Fact]
    public async Task SettingsDefaultsComeAfterTheInstallerAndBeforeTheTemplate()
    {
        _dialogs.Answer = 1;
        await ConfiguredMsiAsync();
        await SaveTemplateAsync("Logs", TemplateSection.Logging);
        _settings.DefaultLogPath = @"C:\Logs\FromSettings";
        _settings.DefaultAccentColor = "0xFFA4262C";
        Choose("Logs");
        var project = await CreateAsync(TestPaths.NsisExe);
        Assert.Equal(@"C:\Logs\Apps", project.Toolkit.LogPath);
        Assert.Equal("0xFFA4262C", project.Toolkit.FluentAccentColor);

        Choose(null);
        project = await CreateAsync(TestPaths.NsisExe);
        Assert.Equal(@"C:\Logs\FromSettings", project.Toolkit.LogPath);
    }

    [Fact]
    public async Task SettingsForANewerToolkitAreLeftOutUntilThatToolkitIsUsed()
    {
        _dialogs.Answer = 1;
        UseToolkit("4.2.0");
        var source = await ConfiguredMsiAsync();
        source.Toolkit.FluentAccentColorDark = "0xFF46AE95";
        source.Experience.InstallWelcome.AllowMinimize = true;
        await SaveTemplateAsync("Newer toolkit");
        Choose("Newer toolkit");
        Assert.True((await CreateAsync(TestPaths.NsisExe)).Experience.InstallWelcome.AllowMinimize);

        UseToolkit("4.1.8");
        var project = await CreateAsync(TestPaths.NsisExe);
        Assert.False(project.Experience.InstallWelcome.AllowMinimize);
        Assert.Empty(project.Toolkit.FluentAccentColorDark);
        Assert.Equal(5, project.Experience.InstallWelcome.DeferTimes);
        Assert.Contains("without 2 settings that need a newer toolkit", _vm.Toast);
        _vm.RefreshSession(force: true);
        Assert.DoesNotContain(_vm.Session!.Issues, i => i.Message.Contains("4.2", StringComparison.Ordinal));
        var previews = 0;
        _dialogs.Review = review =>
        {
            previews++;
            Assert.Contains(review.Sections.SelectMany(s => s.Lines), l => l.Value == "Yes (left out: needs toolkit 4.2, you use 4.1.8)");
            Assert.False(review.CanEditDetails || review.CanChooseSections);
            return false;
        };
        await _vm.Templates.PreviewChoiceCommand.ExecuteAsync(null);
        Assert.Equal(1, previews);

        // Before a toolkit is added nothing can be ruled out, so nothing is lost.
        foreach (var toolkit in _vm.Toolkits.List())
        {
            _vm.Toolkits.Remove(toolkit);
        }

        _vm.SettingsPage.RefreshToolkits();
        Assert.True((await CreateAsync(TestPaths.NsisExe)).Experience.InstallWelcome.AllowMinimize);
    }

    [Fact]
    public async Task AnInstallAccountInATemplateIsShownAsAnOverrideForEveryInstaller()
    {
        _dialogs.Answer = 1;
        await ConfiguredMsiAsync();
        await SaveTemplateAsync("As System", TemplateSection.InstallAccount);
        var previews = 0;
        _dialogs.Review = review =>
        {
            previews++;
            var section = Assert.Single(review.Sections);
            Assert.Equal("Replaces the account each installer suggests", section.Summary);
            Assert.Equal("Install as: System", Assert.Single(section.Lines).Text);
            return false;
        };
        Choose("As System");
        await _vm.Templates.PreviewChoiceCommand.ExecuteAsync(null);
        Assert.Equal(1, previews);

        // Squirrel installs for one person, so its account really changes.
        var squirrel = Path.Combine(_work, "ContosoChatSetup.exe");
        File.WriteAllText(squirrel, "MZ SquirrelTemp Update.exe SquirrelSetup");
        Assert.Equal("user", ProjectFactory.CreateFromInstaller(squirrel).Intune.InstallExperience);
        var project = await CreateAsync(squirrel);
        Assert.Equal("system", project.Intune.InstallExperience);
        Assert.True(project.App.RequireAdmin);
    }

    [Fact]
    public async Task TheDefaultIsOfferedAfterARestartEvenWhenItCannotBeRead()
    {
        _dialogs.Answer = 1;
        await ConfiguredMsiAsync();
        var row = await SaveTemplateAsync("Standard");
        row.MakeDefaultCommand.Execute(null);
        using (var restarted = new MainWindowViewModel(_dialogs, AppSettings.Load(_work), _vm.Toolkits))
        {
            Assert.Equal("Standard", restarted.Templates.SelectedChoice.Display);
        }

        // Skipping a damaged default would leave out settings people rely on, so it stays chosen and asks.
        var path = _vm.Templates.Library.PathOf(row.Template.Id);
        var saved = File.ReadAllText(path);
        File.WriteAllText(path, "{");
        using (var restarted = new MainWindowViewModel(_dialogs, AppSettings.Load(_work), _vm.Toolkits))
        {
            Assert.Equal("Default template (can't be read)", restarted.Templates.SelectedChoice.Display);
            Assert.True(restarted.Templates.HasChoices);
            Assert.False(restarted.Templates.PreviewChoiceCommand.CanExecute(null));
            await restarted.Home.OpenDroppedAsync(TestPaths.NsisExe);
            Assert.Equal("Start without the template?", _dialogs.Asked[^1].Title);
            Assert.Null(restarted.Session);
            File.WriteAllText(path, saved);
            restarted.Home.OnShown();
            Assert.Equal("Standard", restarted.Templates.SelectedChoice.Display);
        }
    }

    [Fact]
    public async Task ChangingTheDefaultLeavesAnotherChoiceOnStartAlone()
    {
        _dialogs.Answer = 1;
        await ConfiguredMsiAsync();
        (await SaveTemplateAsync("A")).MakeDefaultCommand.Execute(null);
        await SaveTemplateAsync("B");
        await SaveTemplateAsync("C");
        Assert.Equal("A", _vm.Templates.SelectedChoice.Display);
        Choose("B");
        _vm.Templates.Rows.Single(r => r.Name == "A").ClearDefaultCommand.Execute(null);
        Assert.Equal("B", _vm.Templates.SelectedChoice.Display);
        _vm.Templates.Rows.Single(r => r.Name == "C").MakeDefaultCommand.Execute(null);
        Assert.Equal("B", _vm.Templates.SelectedChoice.Display);
        Choose("C");
        _vm.Templates.Rows.Single(r => r.Name == "A").MakeDefaultCommand.Execute(null);
        Assert.Equal("A", _vm.Templates.SelectedChoice.Display);
    }

    [Fact]
    public async Task OpeningSavingAndUpdatingAProjectNeverApplyTheDefaultTemplate()
    {
        _dialogs.Answer = 1;
        await ConfiguredMsiAsync();
        var row = await SaveTemplateAsync("Default one");
        row.MakeDefaultCommand.Execute(null);
        Assert.Equal("Default one", _vm.Templates.SelectedChoice.Display);
        Assert.True(_vm.Templates.Rows.Single().IsDefault);

        var installer = Path.Combine(_work, Path.GetFileName(TestPaths.Msi));
        File.Copy(TestPaths.Msi, installer);
        var path = Path.Combine(_work, "Plain.pwproj");
        ProjectSerializer.Save(ProjectFactory.CreateFromInstaller(installer), path);
        var before = File.ReadAllText(path);
        await _vm.OpenProjectAsync(path);
        Assert.Equal(before, ProjectSerializer.Serialize(_vm.Session!.Project));
        await _vm.SaveAsync();
        Assert.Equal(before, File.ReadAllText(path));

        _dialogs.OpenPath = installer;
        await _vm.UpdateInstallerCommand.ExecuteAsync(null);
        Assert.Contains("Installer updated", _vm.Toast);
        Assert.NotEqual(5, _vm.Session!.Project.Experience.InstallWelcome.DeferTimes);
        Assert.Empty(_vm.Session.Project.Toolkit.LogPath);

        // Building saves the project first. Neither changes its settings.
        _vm.GoToSection("build");
        var build = Assert.IsType<BuildPageViewModel>(_vm.CurrentPage);
        await build.BuildCommand.ExecuteAsync(null);
        Assert.NotEqual(5, _vm.Session.Project.Experience.InstallWelcome.DeferTimes);
        Assert.Empty(ProjectSerializer.Load(path).Toolkit.LogPath);

        // The default is remembered for the next start of the app, and can be cleared.
        Assert.Equal(row.Template.Id.ToString("N"), AppSettings.Load(_work).DefaultTemplateId);
        _vm.Templates.Rows.Single().ClearDefaultCommand.Execute(null);
        Assert.False(_vm.Templates.HasChoice);
        Assert.Empty(AppSettings.Load(_work).DefaultTemplateId);
    }

    [Fact]
    public async Task CancellingKeepsTheOpenPackageAndTheTemplates()
    {
        _dialogs.Answer = 1;
        await ConfiguredMsiAsync();
        await SaveTemplateAsync("Kept");
        Choose("Kept");
        var session = _vm.Session;
        var before = ProjectSerializer.Serialize(session!.Project);

        // Cancel on "Save changes?" when the next package would replace this one.
        _dialogs.Answer = 2;
        await _vm.Home.OpenDroppedAsync(TestPaths.NsisExe);
        Assert.Same(session, _vm.Session);
        Assert.Equal(before, ProjectSerializer.Serialize(session.Project));

        // Cancel in the template dialog itself.
        _dialogs.Review = review =>
        {
            review.Name = "Never saved";
            return false;
        };
        await _vm.SaveAsTemplateCommand.ExecuteAsync(null);
        Assert.Equal(["Kept"], _vm.Templates.Rows.Select(r => r.Name));
        Assert.Equal(before, ProjectSerializer.Serialize(session.Project));
    }

    [Fact]
    public async Task ATemplateThatIsGoneAsksBeforeStartingWithoutIt()
    {
        _dialogs.Answer = 1;
        await ConfiguredMsiAsync();
        var row = await SaveTemplateAsync("Short-lived");
        Choose("Short-lived");
        var session = _vm.Session;
        File.Delete(_vm.Templates.Library.PathOf(row.Template.Id));

        await _vm.Home.OpenDroppedAsync(TestPaths.NsisExe);
        Assert.Contains("\"Short-lived\"", _dialogs.Asked[^1].Message);
        Assert.Same(session, _vm.Session);
        Assert.False(_vm.Templates.HasTemplates || _vm.Templates.HasChoice);

        // A damaged file says what's wrong, and starting without it works.
        row = await SaveTemplateAsync("Damaged");
        Choose("Damaged");
        File.WriteAllText(_vm.Templates.Library.PathOf(row.Template.Id), "{");
        _vm.Session = null;
        _dialogs.Answer = 0;
        var project = await CreateAsync(TestPaths.NsisExe);
        Assert.Equal("Start without the template?", _dialogs.Asked[^1].Title);
        Assert.NotEqual(5, project.Experience.InstallWelcome.DeferTimes);
        Assert.Contains("can't be used", _vm.Templates.Message);
    }

    [Fact]
    public async Task DeletingATemplateLeavesPackagesMadeWithItAlone()
    {
        _dialogs.Answer = 1;
        await ConfiguredMsiAsync();
        var row = await SaveTemplateAsync("Used once");
        row.MakeDefaultCommand.Execute(null);
        var project = await CreateAsync(TestPaths.NsisExe);
        var path = Path.Combine(_work, "Notes.pwproj");
        _vm.Session!.Save(path);
        var saved = File.ReadAllText(path);

        _dialogs.Answer = 0;
        await _vm.Templates.Rows.Single().DeleteCommand.ExecuteAsync(null);
        Assert.False(_vm.Templates.HasTemplates);
        Assert.Empty(_settings.DefaultTemplateId);
        Assert.Equal(5, project.Experience.InstallWelcome.DeferTimes);
        await _vm.OpenProjectAsync(path);
        Assert.Equal(saved, ProjectSerializer.Serialize(_vm.Session!.Project));
        Assert.DoesNotContain("Used once", saved);
    }

    [Fact]
    public async Task SavingUnderAnExistingNameReplacesThatTemplateAndSaysSo()
    {
        _dialogs.Answer = 1;
        var project = await ConfiguredMsiAsync();
        var first = await SaveTemplateAsync("Standard");
        first.MakeDefaultCommand.Execute(null);
        project.Experience.InstallWelcome.DeferTimes = 9;
        _dialogs.Review = review =>
        {
            review.Name = " standard ";
            Assert.Equal("Replace template", review.ConfirmLabel);
            Assert.Contains("replaces your saved template \"Standard\"", review.Notice);
            foreach (var section in review.Sections)
            {
                section.IsIncluded = false;
            }

            Assert.False(review.CanConfirm);
            review.Sections[0].IsIncluded = true;
            return true;
        };
        await _vm.SaveAsTemplateCommand.ExecuteAsync(null);
        var row = Assert.Single(_vm.Templates.Rows);
        Assert.Equal(first.Template.Id, row.Template.Id);
        Assert.True(row.IsDefault);
        Assert.Equal([TemplateSection.Prompts], row.Template.Sections);
        Assert.Equal(9, (await CreateAsync(TestPaths.NsisExe)).Experience.InstallWelcome.DeferTimes);
    }

    [Fact]
    public async Task ImportingShowsTheTemplateFirstAndABrokenFileChangesNothing()
    {
        _dialogs.Answer = 1;
        await ConfiguredMsiAsync();
        var row = await SaveTemplateAsync("Shared");
        _dialogs.SavePath = Path.Combine(_work, "Shared.pwtemplate");
        await row.ExportCommand.ExecuteAsync(null);
        var before = ProjectSerializer.Serialize(_vm.Session!.Project);
        var files = Directory.GetFiles(_vm.Templates.Library.Root);

        var broken = Path.Combine(_work, "Broken.pwtemplate");
        File.WriteAllText(broken, File.ReadAllText(_dialogs.SavePath).Replace("\"always\"", "\"sometimes\"", StringComparison.Ordinal));
        await _vm.Home.OpenDroppedAsync(broken);
        Assert.Equal("Couldn't import the template", _dialogs.Asked[^1].Title);
        _dialogs.Asked.Clear();
        await _vm.Home.OpenDroppedForRemediationAsync(broken);
        Assert.Equal("Couldn't import the template", Assert.Single(_dialogs.Asked).Title);
        Assert.StartsWith("Broken.pwtemplate: ", _dialogs.Asked[^1].Message);
        Assert.Equal(files, Directory.GetFiles(_vm.Templates.Library.Root));
        Assert.Equal(before, ProjectSerializer.Serialize(_vm.Session!.Project));

        // The name is free by default, and one that's taken can't be used.
        _dialogs.OpenPath = _dialogs.SavePath;
        _dialogs.Review = review =>
        {
            Assert.Equal("Shared (2)", review.Name);
            review.Name = "shared";
            Assert.False(review.CanConfirm);
            Assert.Contains("already a template", review.Notice);
            review.Name = "From a colleague";
            return true;
        };
        await _vm.Templates.ImportCommand.ExecuteAsync(null);
        Assert.Equal(["From a colleague", "Shared"], _vm.Templates.Rows.Select(r => r.Name));
        Assert.Equal(before, ProjectSerializer.Serialize(_vm.Session!.Project));
    }

    [Fact]
    public async Task TemplatesCanBeRenamedAndDuplicatedWithoutLosingTheDefault()
    {
        _dialogs.Answer = 1;
        await ConfiguredMsiAsync();
        (await SaveTemplateAsync("One")).MakeDefaultCommand.Execute(null);
        await _vm.Templates.Rows.Single().DuplicateCommand.ExecuteAsync(null);
        Assert.Equal(["One", "One copy"], _vm.Templates.Rows.Select(r => r.Name));

        _dialogs.Review = review =>
        {
            Assert.False(review.ShowSections);
            review.Name = "Renamed";
            review.Description = "For user-facing apps";
            return true;
        };
        await _vm.Templates.Rows[0].RenameCommand.ExecuteAsync(null);
        var row = _vm.Templates.Rows.Single(r => r.Name == "Renamed");
        Assert.True(row.IsDefault && row.HasDescription);
        Assert.Equal("Renamed", _vm.Templates.SelectedChoice.Display);
        Assert.Equal(5, (await CreateAsync(TestPaths.NsisExe)).Experience.InstallWelcome.DeferTimes);
    }

    [Fact]
    public async Task ThePreviewWarnsAboutExtensionsAndFoldersThatWouldNotSuitOtherApps()
    {
        _dialogs.Answer = 1;
        var project = await ConfiguredMsiAsync();
        project.Toolkit.Extensions.Add("PSAppDeployToolkit.Missing");
        project.Toolkit.LogPath = @$"C:\Logs\{project.App.Name}";
        _dialogs.Review = review =>
        {
            Assert.Contains("PSAppDeployToolkit.Missing", review.Sections.Single(s => s.Section == TemplateSection.Extensions).Note);
            Assert.Contains(project.App.Name, review.Sections.Single(s => s.Section == TemplateSection.Logging).Note);
            review.Name = "With an extension";
            return true;
        };
        await _vm.SaveAsTemplateCommand.ExecuteAsync(null);

        // The package keeps the extension it needs and says it's missing, rather than building without it.
        Choose("With an extension");
        await CreateAsync(TestPaths.NsisExe);
        _vm.RefreshSession(force: true);
        Assert.Contains(_vm.Session!.Issues, i => i.Message.Contains("PSAppDeployToolkit.Missing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TemplatesAreForFullPackagesOnly()
    {
        Assert.False(_vm.SaveAsTemplateCommand.CanExecute(null));
        await _vm.NewRemediationCommand.ExecuteAsync(null);
        Assert.True(_vm.IsRemediationOnly);
        Assert.False(_vm.SaveAsTemplateCommand.CanExecute(null));
        _vm.ConvertToPackageCommand.Execute(null);
        Assert.True(_vm.SaveAsTemplateCommand.CanExecute(null));
        _vm.GoToSection("settings-templates");
        Assert.True(_vm.SettingsPage.IsTemplatesTab);
    }
}
