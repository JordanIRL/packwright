using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Packwright.App;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.App.Views;
using Packwright.Core;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;

// Renders every page of Packwright without a display and saves PNG screenshots.
// Usage: Packwright.Screenshots <fixtures folder> <output folder> [Light|Dark] [page filter]
var fixtures = Path.GetFullPath(args.ElementAtOrDefault(0) ?? "tests/Packwright.Core.Tests/Fixtures");
var output = Path.GetFullPath(args.ElementAtOrDefault(1) ?? "screenshots");
var theme = args.ElementAtOrDefault(2) ?? "Light";
var filter = args.ElementAtOrDefault(3);
Directory.CreateDirectory(output);

AppBuilder.Configure<App>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .With(new FontManagerOptions { DefaultFamilyName = "avares://Packwright/Assets/Fonts#IBM Plex Sans" })
    .SetupWithoutStarting();

SettingsPageViewModel.ApplyTheme(theme);

var work = Path.Combine(Path.GetTempPath(), "packwright-shots");
if (Directory.Exists(work))
{
    Directory.Delete(work, recursive: true);
}

Directory.CreateDirectory(work);

// Toolkit library with the 4.1.8 template from the test fixtures.
var toolkitSource = Path.Combine(work, "toolkit-src");
ToolkitLibrary.CopyDirectory(Path.Combine(fixtures, "Toolkit-4.1.8"), toolkitSource);
File.WriteAllBytes(Path.Combine(toolkitSource, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
var library = new ToolkitLibrary(Path.Combine(work, "toolkits"));
library.Import(toolkitSource);

var settings = new AppSettings { PersistChanges = false, Author = "Packaging team", Company = "Contoso IT", Theme = theme };
var projectDir = Path.Combine(work, "Contoso Agent");
Directory.CreateDirectory(projectDir);
var msi = Path.Combine(projectDir, "ContosoAgent-2.4.1-x64.msi");
File.Copy(Path.Combine(fixtures, "Installers", "ContosoAgent-2.4.1-x64.msi"), msi);
File.WriteAllText(Path.Combine(projectDir, "settings.json"), "{ \"updates\": false }");
var projectPath = Path.Combine(projectDir, "Contoso Agent.pwproj");
settings.RecentProjects.Add(projectPath);

var window = new MainWindow { Width = 1440, Height = 900 };
var dialogs = new NoDialogs();
var vm = new MainWindowViewModel(dialogs, settings, library);
window.DataContext = vm;
window.Show();

void Pump(int rounds = 6)
{
    for (var i = 0; i < rounds; i++)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }
}

void Wait(Task task)
{
    var until = DateTime.UtcNow.AddSeconds(60);
    while (!task.IsCompleted && DateTime.UtcNow < until)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(15);
    }

    task.GetAwaiter().GetResult();
}

var shot = 0;
void Shoot(string name)
{
    shot++;
    if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
    {
        return;
    }

    Pump();
    var frame = window.CaptureRenderedFrame();
    var file = Path.Combine(output, $"{shot:00}-{name}-{theme.ToLowerInvariant()}.png");
    frame?.Save(file, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    Console.WriteLine(file);
}

Shoot("start-empty");

// A realistic package.
var project = ProjectFactory.CreateFromInstaller(msi, settings.Author, settings.Company, showProgress: true);
project.Toolkit.CompanyName = "Contoso IT";
project.App.Description = "Endpoint agent that reports device health to the Contoso service desk.";
project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "contosoagent", Description = "Contoso Agent" });
project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "contosotray", Description = "Contoso tray helper" });
project.Experience.InstallWelcome.CloseProcessesCountdown = 600;
project.Experience.InstallProgress.StatusMessage = "Installing Contoso Agent. This takes about two minutes.";
project.Experience.RestartPrompt.Enabled = true;
project.Install.Pre.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "Contoso Agent Legacy", ["ApplicationType"] = "MSI" }));
project.Install.Post.Add(StepCatalog.Create("set-reg", new Dictionary<string, string>
{
    ["LiteralPath"] = "HKLM\\SOFTWARE\\Contoso\\Agent",
    ["Name"] = "DisableUpdates",
    ["Value"] = "1",
    ["Type"] = "DWord",
}));
project.Files.Add(new PackageFile { SourcePath = Path.Combine(projectDir, "settings.json"), Folder = PackageFolder.SupportFiles });
project.Install.Post.Add(StepCatalog.Create("copy-file", new Dictionary<string, string>
{
    ["Path"] = "$($adtSession.DirSupportFiles)\\settings.json",
    ["Destination"] = "$envProgramData\\Contoso\\Agent",
}));
var conditional = StepCatalog.Create("remove-file", new Dictionary<string, string> { ["Path"] = "$envCommonDesktop\\Contoso Agent.lnk" });
conditional.Condition.Kind = ConditionKind.FileExists;
conditional.Condition.Value = "$envCommonDesktop\\Contoso Agent.lnk";
conditional.ContinueOnError = true;
conditional.Note = "Older versions put a shortcut on the desktop.";
project.Install.Post.Add(conditional);
project.Install.Post.Add(StepCatalog.Create("service-startmode", new Dictionary<string, string> { ["Service"] = "ContosoUpdater", ["StartMode"] = "Disabled" }));
var custom = StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = "$config = Get-Content -LiteralPath \"$envProgramData\\Contoso\\Agent\\settings.json\" -Raw\nWrite-ADTLogEntry -Message \"Config length: $($config.Length)\"" });
project.Install.Post.Add(custom);
project.Uninstall.Post.Add(StepCatalog.Create("remove-folder", new Dictionary<string, string> { ["Path"] = "$envProgramData\\Contoso\\Agent" }));
ProjectSerializer.Save(project, projectPath);
project = ProjectSerializer.Load(projectPath);

var before = ProjectSerializer.Serialize(project);
vm.OpenSession(project, projectPath, [project.Install.Post[^1].Id]);
vm.Home.RefreshRecent();
Pump();
if (Environment.GetEnvironmentVariable("PACKWRIGHT_DEBUG") == "1")
{
    File.WriteAllText("/tmp/before.json", before);
    File.WriteAllText("/tmp/after.json", ProjectSerializer.Serialize(project));
}

void ShowPage<T>()
    where T : PageViewModel
{
    vm.Navigate<T>();
    Pump();

    // The installer page looks inside the installer on its own; wait for it so the shot shows the result.
    var until = DateTime.UtcNow.AddSeconds(20);
    while (vm.CurrentPage is InstallerPageViewModel { IsScanningOptions: true } && DateTime.UtcNow < until)
    {
        Thread.Sleep(20);
        Pump();
    }
}

void Tall(int height, Action action)
{
    var old = window.Height;
    window.Height = height;
    Pump();
    action();
    window.Height = old;
    Pump();
}

foreach (var item in vm.NavItems.ToList())
{
    vm.SelectedNav = item;
    Pump();
    switch (item.Page)
    {
        case FlowPageViewModel flow when flow.Type == DeploymentType.Install:
            flow.Select(project.Install.Post[2]);
            Shoot("install");
            flow.Select(project.Install.Main[0]);
            Shoot("install-msi-step");
            flow.Select(project.Install.Post[^1]);
            Shoot("install-review-step");
            flow.OpenPalette(flow.Phases[2]);
            Shoot("install-add-step");
            flow.Palette.IsOpen = false;
            break;
        case FlowPageViewModel flow:
            Shoot(flow.Type.ToString().ToLowerInvariant());
            break;
        case BuildPageViewModel build:
            Shoot("build");
            Wait(build.BuildCommand.ExecuteAsync(null));
            if (build.BuildError is not null && Environment.GetEnvironmentVariable("PACKWRIGHT_DEBUG") == "1")
            {
                try
                {
                    Wait(PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = build.DefaultToolkit!.Path, OutputPath = Path.Combine(work, "debug-out") }));
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex);
                }
            }

            vm.Toast = null;
            Shoot("build-done");
            if (build.Result is { } result)
            {
                SampleResults.Write(result.SandboxPath, result.BuildId);
                build.OnShown();
                vm.Toast = null;
                Tall(3300, () =>
                {
                    Shoot("build-test-results");
                    if (filter is null || "build-results-card".Contains(filter, StringComparison.OrdinalIgnoreCase))
                    {
                        var view = window.GetVisualDescendants().OfType<BuildView>().Single();
                        var card = view.FindControl<Border>("ResultsCard")!;
                        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(PixelSize.FromSize(card.Bounds.Size, 1));
                        bitmap.Render(card);
                        bitmap.Save(Path.Combine(output, $"build-results-card-{theme.ToLowerInvariant()}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                    }
                });
                var cleanup = build.LeftoverGroups.First(g => g.CanApply && g.Group.Kind == LeftoverGroupKind.LeftBehind);
                build.ApplyLeftoverFixCommand.Execute(cleanup);
                vm.Toast = null;
                Tall(3300, () => Shoot("build-test-results-fixed"));

                // The cleanup step the fix added, open in the Uninstall page.
                var uninstallPage = vm.NavItems.Select(n => n.Page).OfType<FlowPageViewModel>().First(f => f.Type == DeploymentType.Uninstall);
                vm.SelectedNav = vm.NavItems.First(n => n.Page == uninstallPage);
                Pump();
                uninstallPage.SelectedStep = uninstallPage.Phases.SelectMany(p => p.Steps).FirstOrDefault(st => st.Step.Type == "remove-leftovers");
                Pump();
                Tall(1500, () => Shoot("uninstall-cleanup"));
                vm.SelectedNav = vm.NavItems.First(n => n.Page is BuildPageViewModel);
                Pump();
            }

            break;
        case HomeViewModel:
            Shoot("start");
            break;
        case ScriptPageViewModel:
            // TextMate tokenises the bound document on a background thread after the editor loads.
            Wait(Task.Delay(300));
            Shoot("script");
            break;
        default:
            Shoot(item.Page.Title.ToLowerInvariant().Replace(' ', '-').Replace("&", "and"));
            break;
    }
}

// The guide after building and testing.
ShowPage<OverviewPageViewModel>();
vm.Toast = null;
Shoot("overview-tested");

// Advanced settings shown.
vm.Ui.ShowAdvanced = true;
Pump();
ShowPage<ApplicationPageViewModel>();
Shoot("application-advanced");
ShowPage<ExperiencePageViewModel>();
Shoot("user-experience-advanced");
if (vm.NavItems.Select(n => n.Page).OfType<FlowPageViewModel>().FirstOrDefault() is { } installFlow)
{
    vm.Navigate(installFlow);
    Pump();
    installFlow.Select(project.Install.Post[2]);
    Shoot("install-advanced");
}

ShowPage<DetectionPageViewModel>();
if (vm.CurrentPage is DetectionPageViewModel advancedDetection)
{
    advancedDetection.AddAnotherRuleCommand.Execute(null);
    vm.Toast = null;
    Shoot("detection-advanced");
    advancedDetection.RemoveRuleCommand.Execute(null);
}

vm.Ui.ShowAdvanced = false;
Pump();

Wait(vm.SaveAsync());

// An EXE installer, with switch finder results from Windows Sandbox.
var exeDir = Path.Combine(work, "Packages", "Fabrikam Notes");
Directory.CreateDirectory(exeDir);
var exe = Path.Combine(exeDir, "FabrikamNotes-5.2.0-setup.exe");
File.Copy(Path.Combine(fixtures, "Installers", "FabrikamNotes-5.2.0-setup.exe"), exe);
var exeProject = ProjectFactory.CreateFromInstaller(exe, settings.Author, settings.Company);
WingetCatalog.Apply(exeProject.Files[0].Analysis!, new WingetFinding
{
    CheckedUtc = DateTime.UtcNow,
    Found = true,
    Id = "Fabrikam.Notes",
    Version = "5.2.0",
    VersionMatched = true,
    InstallerType = "nullsoft",
    Scope = "machine",
    Silent = "/S",
    ManifestUrl = "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/f/Fabrikam/Notes/5.2.0/Fabrikam.Notes.installer.yaml",
});
var exePath = Path.Combine(exeDir, "Fabrikam Notes.pwproj");
ProjectSerializer.Save(exeProject, exePath);
var finder = Path.Combine(exeDir, "Output", "Switch finder");
SampleResults.WriteSwitches(finder, exeProject.Files[0].Analysis!);
SampleResults.WriteSwitchesRunning(Path.Combine(work, "Running finder"));
vm.OpenSession(ProjectSerializer.Load(exePath), exePath);
ShowPage<InstallerPageViewModel>();
vm.Toast = null;
Tall(2300, () => Shoot("installer-exe"));

// The same page while the switch finder is still running.
Directory.Move(Path.Combine(finder, "Results"), Path.Combine(work, "Finished results"));
Directory.Move(Path.Combine(work, "Running finder", "Results"), Path.Combine(finder, "Results"));
ShowPage<OverviewPageViewModel>();
ShowPage<InstallerPageViewModel>();
Tall(2300, () => Shoot("installer-exe-running"));
Directory.Delete(Path.Combine(finder, "Results"), true);

// The same page when Windows Sandbox itself couldn't install anything.
SampleResults.WriteSwitchesSandboxFailed(finder);
ShowPage<OverviewPageViewModel>();
ShowPage<InstallerPageViewModel>();
Tall(2100, () => Shoot("installer-exe-sandbox-failed"));
Directory.Delete(Path.Combine(finder, "Results"), true);
Directory.Move(Path.Combine(work, "Finished results"), Path.Combine(finder, "Results"));
ShowPage<OverviewPageViewModel>();
ShowPage<InstallerPageViewModel>();
ShowPage<OverviewPageViewModel>();
Shoot("overview-new");

// Detection for an EXE, then the same rule switched to MSI: Packwright looks inside for an MSI and says why there's none.
ShowPage<DetectionPageViewModel>();
Shoot("detection-exe");
if (vm.CurrentPage is DetectionPageViewModel exeDetection)
{
    exeDetection.SelectedMethod = exeDetection.Methods.First(m => m.Kind == DetectionKind.Msi);
    var lookUntil = DateTime.UtcNow.AddSeconds(30);
    do
    {
        Thread.Sleep(20);
        Pump();
    }
    while (exeDetection.IsLookingInside && DateTime.UtcNow < lookUntil);
    vm.Toast = null;
    Shoot("detection-exe-msi-none");
}

// An installer Packwright doesn't recognise, with its own help read.
var unknownDir = Path.Combine(work, "Packages", "Contoso Sync");
Directory.CreateDirectory(unknownDir);
var unknownExe = Path.Combine(unknownDir, "ContosoSyncSetup.exe");
File.WriteAllBytes(unknownExe, new byte[48 * 1024]);
var unknownProject = ProjectFactory.CreateEmpty(settings.Author, settings.Company);
var unknown = InstallerAnalyzer.Analyze(unknownExe);
unknown.ProductName = "Contoso Sync";
unknown.CompanyName = unknown.Manufacturer = "Contoso Ltd";
unknown.ProductVersion = "3.1.0";
unknown.FileSize = 48_211_456;
ProjectFactory.AddInstaller(unknownProject, unknownExe, unknown, populateMetadata: true);
WingetCatalog.Apply(unknown, new WingetFinding { CheckedUtc = DateTime.UtcNow, Problem = "The catalogue has no entry that matches Contoso Sync from Contoso Ltd." });
var help = InstallerHelp.FromText("/?", "Contoso Sync Setup\n\nUsage: ContosoSyncSetup.exe [options]\n  /quiet        Install without showing anything\n  /norestart    Don't restart the computer\n  /uninstall    Remove Contoso Sync\n  /log <file>   Write a setup log\nOK");
InstallerHelp.Apply(unknown, help);
InstallerSwitches.Use(unknownProject, unknownProject.Files[0], unknown.SwitchCandidates[0]);
var unknownPath = Path.Combine(unknownDir, "Contoso Sync.pwproj");
ProjectSerializer.Save(unknownProject, unknownPath);
vm.OpenSession(ProjectSerializer.Load(unknownPath), unknownPath);
ShowPage<InstallerPageViewModel>();
if (vm.CurrentPage is InstallerPageViewModel installerPage)
{
    Check(!installerPage.ShowsHowFound && installerPage.CanFoldHowFound, "Simple mode should start with the source list collapsed.");
    installerPage.ToggleHowFoundCommand.Execute(null);
    Check(installerPage.ShowsHowFound, "Show checks should reveal the sources and help.");
    installerPage.ShowsHelpText = true;
}

vm.Toast = null;
Tall(1380, () => Shoot("installer-exe-unknown"));

// An installer that carries other installers, with the options read from the files packed inside it.
var bundleDir = Path.Combine(work, "Packages", "Contoso Workspace");
Directory.CreateDirectory(bundleDir);
var bundleExe = Path.Combine(bundleDir, "ContosoWorkspace-4.2.0-setup.exe");
File.Copy(Path.Combine(fixtures, "Installers", "ContosoWorkspace-4.2.0-setup.exe"), bundleExe);
var bundleProject = ProjectFactory.CreateEmpty(settings.Author, settings.Company);
var bundle = InstallerAnalyzer.Analyze(bundleExe);
bundle.ProductName = "Contoso Workspace";
bundle.CompanyName = bundle.Manufacturer = "Contoso Ltd";
bundle.ProductVersion = "4.2.0";
ProjectFactory.AddInstaller(bundleProject, bundleExe, bundle, populateMetadata: true);
WingetCatalog.Apply(bundle, new WingetFinding { CheckedUtc = DateTime.UtcNow, Problem = "The catalogue has no entry that matches Contoso Workspace from Contoso Ltd." });
InstallerContents.Apply(bundle, InstallerContents.FindOptions(bundleExe, bundle));
InstallerSwitches.EnsureInstallStep(bundleProject, bundleProject.Files[0]);
InstallerSwitches.Use(bundleProject, bundleProject.Files[0], bundle.SwitchCandidates[0]);
InstallerSwitches.SetInstallArguments(bundleProject, bundleProject.Files[0], "/silent /noreboot /InstallChatPlugin=N /InstallMeetingsPlugin=Y /includeSSO");
var bundlePath = Path.Combine(bundleDir, "Contoso Workspace.pwproj");
ProjectSerializer.Save(bundleProject, bundlePath);
vm.OpenSession(ProjectSerializer.Load(bundlePath), bundlePath);
ShowPage<InstallerPageViewModel>();
vm.Toast = null;
Tall(1730, () => Shoot("installer-options"));
if (vm.CurrentPage is InstallerPageViewModel optionsPage)
{
    optionsPage.ShowsMsiOptions = true;
}

Tall(1930, () => Shoot("installer-options-msi"));

// Detection switched to MSI for an installer that carries an MSI: the product code is read from the packed MSI.
ShowPage<DetectionPageViewModel>();
if (vm.CurrentPage is DetectionPageViewModel bundleDetection)
{
    bundleDetection.SelectedMethod = bundleDetection.Methods.First(m => m.Kind == DetectionKind.Msi);
    vm.Toast = null;
    Shoot("detection-exe-msi-packed");
    bundleDetection.SelectedMethod = bundleDetection.Methods.First(m => m.Kind == DetectionKind.File);
    Shoot("detection-exe-file");
}

// Exercise the actual first-build commands using only local fixtures and a scripted save picker.
void Check(bool ok, string detail)
{
    if (!ok)
    {
        throw new InvalidOperationException(detail);
    }
}

vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
ShowPage<OverviewPageViewModel>();
var overview = (OverviewPageViewModel)vm.CurrentPage!;
vm.Toast = null;
Shoot("overview-first-build");
Check(vm.PackageItems.Count() == 4 && overview.Next.Key == "build", "Expected a clean first build in simple mode.");
Check(overview.Build.OutputPath is null, "A new project must wait for a save location.");
vm.Ui.ShowAdvanced = true;
Check(vm.PackageItems.Count() == 10 && vm.OutputItems.Count() == 2, "All editors should be accessible in advanced mode.");
vm.Ui.ShowAdvanced = false;
Pump();
var account = window.GetVisualDescendants().OfType<OverviewView>().Single().GetVisualDescendants().OfType<ComboBox>().Single();
account.SelectedIndex = 1;
Pump();
Check(overview.Session.Project.Intune.InstallExperience == "user" && !overview.App.RequireAdmin, "The Overview account must update the project.");
overview.OpenCommand.Execute("intune");
var intune = (IntunePageViewModel)vm.CurrentPage!;
Check(intune.SelectedInstallExperience.Value == "user", "Overview and Intune should show the same account.");
intune.SelectedInstallExperience = intune.InstallExperiences.Single(x => x.Value == "system");
Check(overview.App.RequireAdmin, "Switching back to System must restore the admin requirement.");
ShowPage<OverviewPageViewModel>();
overview.OpenCommand.Execute("experience");
var experience = (ExperiencePageViewModel)vm.CurrentPage!;
Check(experience.SelectedPreset?.Preset == ExperiencePresets.Recommended, "Expected the recommended preset.");
experience.Welcome.DeferralsEnabled = false;
Check(!experience.Welcome.CanDefer, "Both deferral flags must clear together.");
experience.Welcome.DeferralsEnabled = true;
Check(experience.SelectedPreset?.Preset == ExperiencePresets.Recommended, "Turning deferrals back on should restore the conditional preset.");
ShowPage<OverviewPageViewModel>();
Wait(overview.ContinueCommand.ExecuteAsync(null));
Check(vm.CurrentPage == overview && overview.Session.FilePath is null && overview.Build.Result is null, "Cancelling Save must leave Overview open without building.");
ShowPage<OverviewPageViewModel>();
var fullWidth = window.Width;
window.Width = window.MinWidth;
Tall((int)window.MinHeight, () => Shoot("overview-compact"));
window.Width = fullWidth;
Pump();
overview.App.Version = "";
overview.App.Version = "2.4.1";
Check(overview.Session.Project.Detection.Rules[0].ProductVersion == "2.4.1", "Retyping a version broke MSI detection.");
dialogs.SavePath = Path.Combine(work, "Projects", "Agent.pwproj");
Wait(overview.ContinueCommand.ExecuteAsync(null));
Check(overview.Build.Result is { } built && File.Exists(built.IntuneWinFile), overview.Build.BuildError ?? "No .intunewin generated.");
Check(overview.Session.IsSavedAndClean && ProjectSerializer.Load(dialogs.SavePath).Status.LastBuildId == overview.Build.Result!.BuildId,
    "Build status must be saved with the new project.");
Check(overview.Build.OutputPath == Path.Combine(work, "Projects", "Output", "Agent"), "Expected the project-specific output folder.");
Check(vm.CurrentPage == overview && overview.ShowArchive && overview.Build.CanPublish, "The finished archive should be available on Overview.");
vm.Toast = null;
Shoot("first-build-done");
Wait(overview.ContinueCommand.ExecuteAsync(null));
Check(vm.CurrentPage == overview.Build && overview.Build.HasSandboxFiles, "Expected build and test details.");
ShowPage<OverviewPageViewModel>();
var originalOutput = overview.Build.OutputPath;
var archive = overview.Build.Result!.IntuneWinFile;
var originalPath = dialogs.SavePath;
overview.Session.Project.Notes = "Keep this change when opening the same project.";
Wait(vm.OpenProjectAsync(originalPath));
overview = (OverviewPageViewModel)vm.CurrentPage!;
Check(overview.Session.Project.Notes == "Keep this change when opening the same project." && overview.Session.IsSavedAndClean,
    "Opening the current file should load the version just saved.");
Wait(vm.VerifySourcesAsync(overview.Session));
Check(overview.ShowArchive && overview.Build.IntuneWinName == Path.GetFileName(archive), "Reopening should restore the saved archive.");
var previousBuild = overview.Session.Project.Status.LastBuildId;
overview.App.Description = "Updated description";
vm.RefreshSession(force: true);
Check(overview.Next.Label == "Save and build" && !overview.ShowArchive, "Edits must hide the previous build and explain that they will be saved.");
var rebuilding = overview.ContinueCommand.ExecuteAsync(null);
Check(overview.Build.IsBuilding && overview.Next.Key == "progress", "Progress should be visible while rebuilding.");
overview.Build.CancelBuildCommand.Execute(null);
Wait(rebuilding);
Check(overview.Session.Project.Status.LastBuildId == previousBuild && File.Exists(archive), "Stopping must keep the previous archive.");
Wait(overview.ContinueCommand.ExecuteAsync(null));
Check(overview.ShowArchive && overview.Session.Project.Status.LastBuildId != previousBuild
    && ProjectSerializer.Load(originalPath).App.Description == "Updated description", "Rebuilding should save edits and replace the old build.");
File.Move(archive, archive + ".old");
ShowPage<BuildPageViewModel>();
Check(!overview.Build.CanPublish && overview.Build.ShowPublishCard && overview.Build.MissingPublishFiles, "Missing publish files should be visible after reopening.");
ShowPage<OverviewPageViewModel>();
Wait(vm.VerifySourcesAsync(overview.Session));
Check(!overview.ShowArchive && overview.Next is { Key: "build", Attention: true }, "An absent archive must lead back to rebuilding.");
File.Move(archive + ".old", archive);
var launcher = Path.Combine(originalOutput!, "Sandbox", SandboxConfig.FileName(TestScenario.Lifecycle));
File.Move(launcher, launcher + ".old");
ShowPage<BuildPageViewModel>();
Wait(vm.VerifySourcesAsync(overview.Session));
Check(!overview.Build.CanUseSandbox && overview.Build.ShowTestCard && overview.Build.MissingSandboxFiles, "Missing test files should be visible after reopening.");
File.Move(launcher + ".old", launcher);
ShowPage<OverviewPageViewModel>();
Wait(vm.VerifySourcesAsync(overview.Session));
dialogs.SavePath = Path.Combine(work, "Projects", "Agent copy.pwproj");
Wait(vm.SaveAsAsync());
Check(overview.Build.OutputPath != originalOutput, "Save as must give the copy a separate default output.");
var occupied = Directory.CreateDirectory(Path.Combine(overview.Build.OutputPath!, "Package")).FullName;
var keep = Path.Combine(occupied, "keep.txt");
File.WriteAllText(keep, "Keep");
var originalId = overview.Session.Project.Status.LastBuildId;
Wait(overview.Build.BuildCommand.ExecuteAsync(null));
Check(File.Exists(keep) && overview.Session.Project.Status.LastBuildId == originalId, "A foreign output folder was overwritten.");
ShowPage<OverviewPageViewModel>();
overview.App.Name = "";
vm.RefreshSession(force: true);
Check(overview.NeedsName && overview.Next.Attention, "The missing app name should be editable in place.");
Pump();
var nameAction = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsVisible && Equals(b.Content, "Enter name"));
nameAction.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
Check(window.GetVisualDescendants().OfType<OverviewView>().Single().FindControl<TextBox>("AppName")!.IsFocused, "Expected focus in App name.");
dialogs.SavePath = null;
vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
vm.Session!.Project.App.Vendor = "";
ShowPage<OverviewPageViewModel>();
Check(vm.CurrentPage is OverviewPageViewModel { Next.Key: "build", NeedsPublisher: true }, "Publisher guidance belongs beside the field.");
vm.Session.Project.Install.Main[0].Set("FilePath", "missing.msi");
vm.RefreshSession(force: true);
Check(vm.CurrentPage is OverviewPageViewModel { Next.Key: "warnings" }, "Technical warnings must still be reviewed.");
Wait(((OverviewPageViewModel)vm.CurrentPage!).ContinueCommand.ExecuteAsync(null));
Check(vm.CurrentPage is BuildPageViewModel { Result: null, HasWarnings: true }, "The warning action must open the checks before starting a build.");

// Skip a real offline scan before the dispatcher receives its result.
vm.OpenSession(ProjectFactory.CreateFromInstaller(exe), null);
ShowPage<OverviewPageViewModel>();
overview = (OverviewPageViewModel)vm.CurrentPage!;
var installer = overview.Build.Installer;
var scan = installer.ScanOptionsCommand.ExecuteAsync(null);
Check(overview.Next.Key == "checking" && !overview.Build.BuildCommand.CanExecute(null), "A running scan must be visible before the build.");
Wait(overview.ContinueCommand.ExecuteAsync(null));
Wait(scan);
Check(!installer.IsCheckingInstaller && installer.Analysis!.Options is null && overview.Build.BuildCommand.CanExecute(null),
    "Skip checks should ignore late results and allow a local build.");

vm.OpenSession(ProjectFactory.CreateFromInstaller(unknownExe), null);
ShowPage<OverviewPageViewModel>();
overview = (OverviewPageViewModel)vm.CurrentPage!;
Check(overview.ReviewSwitches && overview.Next.Attention, "An unverified EXE must offer switch review alongside the build.");
vm.Toast = null;
Shoot("overview-unverified");

// A first build with no toolkit yet: one button downloads it.
foreach (var toolkitFolder in Directory.GetDirectories(Path.Combine(work, "toolkits")))
{
    Directory.Delete(toolkitFolder, recursive: true);
}

vm.OpenSession(ProjectSerializer.Load(bundlePath), bundlePath);
ShowPage<BuildPageViewModel>();
vm.Toast = null;
Shoot("build-no-toolkit");
vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
ShowPage<OverviewPageViewModel>();
Check(vm.CurrentPage is OverviewPageViewModel { NeedsToolkit: true }, "Expected the first-run toolkit action.");
Shoot("overview-no-toolkit");

window.Close();
Pump();

internal sealed class NoDialogs : IDialogs
{
    public string? SavePath { get; set; }

    public Task<string?> OpenFileAsync(string title, params FilePickerFileType[] types) => Task.FromResult<string?>(null);

    public Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FilePickerFileType[] types) => Task.FromResult(SavePath);

    public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);

    public Task<int> AskAsync(string title, string message, params string[] buttons) => Task.FromResult(0);

    public Task CopyTextAsync(string text) => Task.CompletedTask;
}

internal static class SampleResults
{
    /// <summary>A finished full-lifecycle test, as the Sandbox runner writes it.</summary>
    public static void Write(string sandboxDir, Guid buildId)
    {
        var folder = Path.Combine(sandboxDir, "Results", "20261213-091402-Lifecycle");
        Directory.CreateDirectory(Path.Combine(folder, "Logs"));
        var started = DateTimeOffset.Now.AddMinutes(-9);
        var json = $$"""
        {
          "buildId": "{{buildId}}",
          "scenario": "Lifecycle",
          "appName": "Contoso Agent 2.4.1",
          "started": "{{started:o}}",
          "finished": "{{started.AddMinutes(8):o}}",
          "computer": "WDAGUtilityAccount",
          "windows": "Windows 11 Enterprise 24H2",
          "runs": [
            { "run": "Install", "deploymentType": "Install", "deployMode": "Silent", "exitCode": 0, "result": "Success", "seconds": 102 },
            { "run": "Reinstall", "deploymentType": "Install", "deployMode": "Silent", "exitCode": 0, "result": "Success", "seconds": 41 },
            { "run": "Repair", "deploymentType": "Repair", "deployMode": "Silent", "exitCode": 0, "result": "Success", "seconds": 37 },
            { "run": "Uninstall", "deploymentType": "Uninstall", "deployMode": "Silent", "exitCode": 0, "result": "Success", "seconds": 28 }
          ],
          "checks": [
            { "id": "Install-exit", "title": "Install finished", "status": "passed", "detail": "Exit code 0 (success) after 102 s.", "run": "Install" },
            { "id": "Install-time", "title": "Install fits Intune's time limit", "status": "passed", "detail": "Took 102 s of the 60-minute limit.", "run": "Install" },
            { "id": "Install-log", "title": "Toolkit log for install", "status": "warning", "detail": "1 error and 2 warnings in Contoso_Agent_2.4.1_PSAppDeployToolkit_Install.log.", "run": "Install" },
            { "id": "Install-detect", "title": "Intune detects the app after install", "status": "passed", "detail": "Found Contoso Agent 2.4.1 by its MSI product code.", "run": "Install" },
            { "id": "install-apps", "title": "Shows in Installed apps", "status": "passed", "detail": "Added: Contoso Agent.", "run": "Install" },
            { "id": "install-shortcuts", "title": "Shortcuts created", "status": "info", "detail": "Contoso Agent.lnk", "run": "Install" },
            { "id": "Reinstall-exit", "title": "Reinstall finished", "status": "passed", "detail": "Exit code 0 (success) after 41 s.", "run": "Reinstall" },
            { "id": "Repair-exit", "title": "Repair finished", "status": "passed", "detail": "Exit code 0 (success) after 37 s.", "run": "Repair" },
            { "id": "Uninstall-exit", "title": "Uninstall finished", "status": "passed", "detail": "Exit code 0 (success) after 28 s.", "run": "Uninstall" },
            { "id": "Uninstall-detect", "title": "Intune no longer detects the app", "status": "passed", "detail": "The MSI product code is gone.", "run": "Uninstall" },
            { "id": "uninstall-apps", "title": "Removed from Installed apps", "status": "failed", "detail": "Still listed: Fabrikam Meeting Plugin 3.1.0, Microsoft Windows Desktop Runtime 10.0.9 (x64) 10.0.9.50000.", "run": "Uninstall" },
            { "id": "uninstall-leftovers", "title": "Uninstall leaves nothing behind", "status": "warning", "detail": "19 items remain, for example C:\\Program Files\\Contoso\\.", "run": "Uninstall" }
          ],
          "leftovers": [
            "C:\\Program Files\\Contoso\\",
            "C:\\Program Files\\Contoso\\Agent\\",
            "C:\\Program Files\\Contoso\\settings.json",
            "C:\\Program Files\\dotnet\\",
            "C:\\Program Files\\dotnet\\dotnet.exe",
            "C:\\Program Files\\Fabrikam Meeting Plugin\\",
            "C:\\Program Files (x86)\\Microsoft\\EdgeCore\\",
            "C:\\ProgramData\\Package Cache\\{0B1257AA-9D34-46E7-B27B-07DF8CD5B92C}\\",
            "C:\\ProgramData\\Package Cache\\{0B1257AA-9D34-46E7-B27B-07DF8CD5B92C}\\windowsdesktop-runtime-10.0.9-win-x64.exe",
            "C:\\ProgramData\\Contoso\\",
            "C:\\ProgramData\\Contoso\\Agent\\",
            "C:\\ProgramData\\Logs\\",
            "C:\\Users\\WDAGUtilityAccount\\AppData\\Roaming\\Contoso\\",
            "HKEY_LOCAL_MACHINE\\SOFTWARE\\Contoso",
            "HKEY_LOCAL_MACHINE\\SOFTWARE\\Contoso\\Agent",
            "HKEY_LOCAL_MACHINE\\SOFTWARE\\dotnet",
            "HKEY_CURRENT_USER\\Software\\Contoso",
            "Service: FabrikamMeetingHelper",
            "Service: CDPUserSvc_5c1e2"
          ],
          "apps": [
            { "key": "{3A1F8A5E-7C34-4C3B-9E0A-2D6F1B7C8A90}", "name": "Contoso Agent", "version": "2.4.1", "publisher": "Contoso Ltd", "installLocation": "", "msi": true, "hidden": false, "removed": true },
            { "key": "{6C0E9B12-4D7A-4F0E-8B3C-91A2D5E7F304}", "name": "Fabrikam Meeting Plugin", "version": "3.1.0", "publisher": "Fabrikam", "installLocation": "C:\\Program Files\\Fabrikam Meeting Plugin\\", "msi": true, "hidden": false, "removed": false },
            { "key": "{0B1257AA-9D34-46E7-B27B-07DF8CD5B92C}", "name": "Microsoft Windows Desktop Runtime 10.0.9 (x64)", "version": "10.0.9.50000", "publisher": "Microsoft Corporation", "installLocation": "", "msi": false, "hidden": false, "removed": false }
          ],
          "logs": []
        }
        """;
        File.WriteAllText(Path.Combine(folder, "results.json"), json);
    }

    /// <summary>A switch finder run that found the right switches on the second try.</summary>
    public static void WriteSwitches(string finderDir, InstallerAnalysis analysis)
    {
        var folder = Path.Combine(finderDir, "Results", "20261213-101500");
        Directory.CreateDirectory(folder);
        var first = analysis.SwitchCandidates.FirstOrDefault()?.Install ?? "/S";
        var json = $$"""
        {
          "installer": "{{analysis.FileName}}",
          "started": "{{DateTime.Now.AddMinutes(-6):o}}",
          "finished": true,
          "stopReason": "",
          "current": null,
          "sandbox": { "windows": "24H2, build 26100.4652", "host": "26H2, build 26300.4652", "user": "WDAGUtilityAccount", "isSandbox": true, "isAdmin": true, "smartAppControl": "TurnedOff",
                       "msiLogging": true, "internet": "Reachable", "webView2": "",
                       "selfTest": { "outcome": "Passed", "installSeconds": 7.4, "uninstallSeconds": 4.1, "exitCode": 0, "detail": "" } },
          "attempts": [
            { "label": "Without switches", "install": "", "uninstall": "", "outcome": "WaitingForInput", "exitCode": null, "seconds": 32, "window": "Fabrikam Notes Setup", "screenshot": "", "newApps": [], "uninstallOutcome": "NotTried" },
            { "label": "NSIS", "install": "{{first}}", "uninstall": "/S", "outcome": "Installed", "exitCode": 0, "seconds": 74, "window": "", "screenshot": "",
              "newApps": [
                { "key": "Fabrikam Notes", "displayName": "Fabrikam Notes 5.2.0", "displayVersion": "5.2.0", "publisher": "Fabrikam", "uninstallString": "\"C:\\Program Files\\Fabrikam Notes\\uninstall.exe\"", "quietUninstallString": "", "installLocation": "C:\\Program Files\\Fabrikam Notes", "windowsInstaller": false, "productCode": "", "prerequisite": false },
                { "key": "VC", "displayName": "Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.51.36231", "displayVersion": "14.51.36231.0", "publisher": "Microsoft Corporation", "uninstallString": "", "quietUninstallString": "", "installLocation": "", "windowsInstaller": false, "productCode": "", "prerequisite": true }
              ],
              "uninstallCommand": "\"C:\\Program Files\\Fabrikam Notes\\uninstall.exe\" /S", "uninstallOutcome": "Removed", "uninstallExitCode": 0 }
          ]
        }
        """;
        File.WriteAllText(Path.Combine(folder, "switches.json"), json);
        Directory.CreateDirectory(Path.Combine(folder, "Logs"));
    }

    /// <summary>A switch finder run that is still going.</summary>
    public static void WriteSwitchesRunning(string finderDir)
    {
        var folder = Path.Combine(finderDir, "Results", "20261213-131718");
        Directory.CreateDirectory(folder);
        var json = $$"""
        {
          "installer": "FabrikamNotes-5.2.0-setup.exe",
          "started": "{{DateTime.Now.AddMinutes(-9):o}}",
          "finished": false,
          "stopReason": "",
          "sandbox": { "windows": "24H2, build 26100.4652", "user": "WDAGUtilityAccount", "isSandbox": true, "isAdmin": true, "smartAppControl": "TurnedOff",
                       "msiLogging": true, "internet": "Reachable", "webView2": "",
                       "selfTest": { "outcome": "Passed", "installSeconds": 7.4, "uninstallSeconds": 4.1, "exitCode": 0, "detail": "" } },
          "current": { "label": "NSIS", "install": "/S", "phase": "Installing", "seconds": 372, "busy": true, "busyWith": "msiexec.exe, writing MSI3f2a1.LOG",
                       "quietSeconds": 0, "windowsInstaller": true,
                       "running": [ { "name": "VC_redist.x64.exe", "commandLine": "\"C:\\Users\\WDAGUtilityAccount\\AppData\\Local\\Temp\\{3B1C}\\.be\\VC_redist.x64.exe\" /install /quiet /norestart", "quietSeconds": 2 } ],
                       "lastLog": { "file": "MSI3f2a1.LOG", "line": "MSI (s) (8C:44) [13:23:51:027]: Executing op: FileCopy(SourceName=vcruntime140.dll,DestName=vcruntime140.dll)", "at": "{{DateTime.Now:o}}" } },
          "attempts": [
            { "label": "Without switches", "install": "", "uninstall": "", "outcome": "WaitingForInput", "exitCode": null, "seconds": 32, "window": "Fabrikam Notes Setup", "screenshot": "", "newApps": [], "uninstallOutcome": "NotTried" }
          ]
        }
        """;
        File.WriteAllText(Path.Combine(folder, "switches.json"), json);
        Directory.CreateDirectory(Path.Combine(folder, "Logs"));
    }

    /// <summary>A switch finder run in a sandbox that couldn't install its small test package.</summary>
    public static void WriteSwitchesSandboxFailed(string finderDir)
    {
        var folder = Path.Combine(finderDir, "Results", "20261213-150006");
        Directory.CreateDirectory(Path.Combine(folder, "Logs"));
        var json = $$"""
        {
          "installer": "FabrikamNotes-5.2.0-setup.exe",
          "started": "{{DateTime.Now.AddMinutes(-12):o}}",
          "finished": true,
          "stopReason": "Windows Sandbox couldn't install a small test package, so the installer wasn't tried.",
          "current": null,
          "sandbox": { "windows": "24H2, build 26100.4652", "user": "WDAGUtilityAccount", "isSandbox": true, "isAdmin": true, "smartAppControl": "Failed: Requested registry access is not allowed.",
                       "msiLogging": true, "internet": "NotReachable: The remote name could not be resolved: 'www.msftconnecttest.com'", "webView2": "",
                       "selfTest": { "outcome": "TimedOut", "installSeconds": 600, "uninstallSeconds": null, "exitCode": null, "detail": "" } },
          "attempts": []
        }
        """;
        File.WriteAllText(Path.Combine(folder, "switches.json"), json);
    }
}
