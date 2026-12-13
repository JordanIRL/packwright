using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Packwright.App;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.App.Views;
using Packwright.Core;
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

var settings = new AppSettings { Author = "Packaging team", Company = "Contoso IT", Theme = theme };
var projectDir = Path.Combine(work, "Contoso Agent");
Directory.CreateDirectory(projectDir);
var msi = Path.Combine(projectDir, "ContosoAgent-2.4.1-x64.msi");
File.Copy(Path.Combine(fixtures, "Installers", "ContosoAgent-2.4.1-x64.msi"), msi);
File.WriteAllText(Path.Combine(projectDir, "settings.json"), "{ \"updates\": false }");
var projectPath = Path.Combine(projectDir, "Contoso Agent.pwproj");
settings.RecentProjects.Add(projectPath);

var window = new MainWindow { Width = 1440, Height = 900 };
var vm = new MainWindowViewModel(new NoDialogs(), settings, library);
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
var project = ProjectFactory.CreateFromInstaller(msi, settings.Author, settings.Company);
project.Toolkit.CompanyName = "Contoso IT";
project.App.Description = "Endpoint agent that reports device health to the Contoso service desk.";
project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "contosoagent", Description = "Contoso Agent" });
project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "contosotray", Description = "Contoso tray helper" });
project.Experience.InstallWelcome.CloseProcessesCountdown = 600;
project.Experience.InstallWelcome.DeferDeadline = DateTime.Today.AddDays(14).AddHours(18);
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

vm.OpenSession(project, projectPath, [project.Install.Post[^1].Id]);
vm.Home.RefreshRecent();
Pump();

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
                    Wait(PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = build.SelectedToolkit!.Path, OutputPath = Path.Combine(work, "debug-out") }));
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex);
                }
            }

            vm.Toast = null;
            Shoot("build-done");
            break;
        case LogsPageViewModel logs:
            Shoot("logs-empty");
            var log = Path.Combine(work, "Contoso_Agent_2.4.1_PSAppDeployToolkit_Install.log");
            File.WriteAllText(log, SampleLog.Text);
            Wait(logs.OpenAsync(log));
            Shoot("logs");
            break;
        case HomeViewModel:
            Shoot("start");
            break;
        default:
            Shoot(item.Page.Title.ToLowerInvariant().Replace(' ', '-').Replace("&", "and"));
            break;
    }
}

window.Close();
Pump();

internal sealed class NoDialogs : IDialogs
{
    public Task<string?> OpenFileAsync(string title, params FilePickerFileType[] types) => Task.FromResult<string?>(null);

    public Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FilePickerFileType[] types) => Task.FromResult<string?>(null);

    public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);

    public Task<int> AskAsync(string title, string message, params string[] buttons) => Task.FromResult(0);

    public Task CopyTextAsync(string text) => Task.CompletedTask;
}

internal static class SampleLog
{
    private static string Line(string time, string component, string message, int type) =>
        $"<![LOG[{message}]LOG]!><time=\"{time}.000+60\" date=\"12-13-2026\" component=\"{component}\" context=\"NT AUTHORITY\\SYSTEM\" type=\"{type}\" thread=\"7\" file=\"Invoke-AppDeployToolkit.ps1\">";

    public static string Text => string.Join("\r\n", new[]
    {
        Line("09:14:02", "Open-ADTSession", "[Initialization] :: *******************************************************************************", 1),
        Line("09:14:02", "Open-ADTSession", "[Initialization] :: [Contoso_Agent_2.4.1_x64_EN_01] install started.", 1),
        Line("09:14:02", "Open-ADTSession", "[Initialization] :: [Contoso_Agent_2.4.1_x64_EN_01] script version is [1.0.0].", 1),
        Line("09:14:03", "Open-ADTSession", "[Initialization] :: The following parameters were passed to [Invoke-AppDeployToolkit.ps1]: [-DeploymentType:'Install' -DeployMode:'Auto'].", 1),
        Line("09:14:03", "Open-ADTSession", "[Initialization] :: [PSAppDeployToolkit] module version is [4.1.8].", 1),
        Line("09:14:04", "Open-ADTSession", "[Initialization] :: Session 0 detected, no users logged on; deployment mode set to [Silent].", 1),
        Line("09:14:05", "Show-ADTInstallationWelcome", "[Pre-Install] :: Bypassing Close Programs dialog because running in silent mode.", 1),
        Line("09:14:05", "Show-ADTInstallationWelcome", "[Pre-Install] :: Stopping process [contosoagent].", 1),
        Line("09:14:06", "Uninstall-ADTApplication", "[Pre-Install] :: Found no application(s) that matched the specified criteria.", 2),
        Line("09:14:07", "Start-ADTMsiProcess", "[Install] :: Executing MSI action [Install].", 1),
        Line("09:14:07", "Start-ADTProcess", "[Install] :: Preparing to execute process [C:\\Windows\\System32\\msiexec.exe]...", 1),
        Line("09:15:41", "Start-ADTProcess", "[Install] :: Execution completed successfully with exit code [0].", 0),
        Line("09:15:42", "Set-ADTRegistryKey", "[Post-Install] :: Setting registry key value: [HKLM\\SOFTWARE\\Contoso\\Agent] [DisableUpdates = 1].", 1),
        Line("09:15:42", "Copy-ADTFile", "[Post-Install] :: Copying file(s) recursively in path [C:\\Windows\\IMECache\\settings.json] to destination [C:\\ProgramData\\Contoso\\Agent].", 1),
        Line("09:15:43", "Remove-ADTFile", "[Post-Install] :: Skipping [C:\\Users\\Public\\Desktop\\Contoso Agent.lnk] because it does not exist.", 2),
        Line("09:15:43", "Set-ADTServiceStartMode", "[Post-Install] :: Service [ContosoUpdater] could not be found.", 3),
        Line("09:15:44", "Write-ADTLogEntry", "[Post-Install] :: Config length: 22", 1),
        Line("09:15:44", "Close-ADTSession", "[Finalization] :: [Contoso_Agent_2.4.1_x64_EN_01] install completed in [101.95] seconds with exit code [0].", 0),
        Line("09:15:44", "Close-ADTSession", "[Finalization] :: -------------------------------------------------------------------------------", 1),
    });
}
