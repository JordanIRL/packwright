using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

/// <summary>The app's view models over a folder of their own, with toolkits 4.1.8 and 4.2.0 and dialogs a test answers.</summary>
internal sealed class AppHarness : IDisposable
{
    public AppHarness()
    {
        UiPlatform.Current = new QuietPlatform();
        var toolkits = new ToolkitLibrary(Path.Combine(Work, "Toolkits"));
        AddToolkit(toolkits, "4.1.8");
        AddToolkit(toolkits, "4.2.0");
        Settings = new AppSettings { StorageFolder = Work, DefaultToolkitVersion = "4.1.8", Author = "Packaging team", Company = "Contoso IT" };
        Vm = new MainWindowViewModel(Dialogs, Settings, toolkits)
        {
            // The app's own opens a PowerShell window that signs in to Intune.
            PublishRunner = (_, _) => throw new InvalidOperationException("The test doesn't say what publishing does."),
        };
    }

    public TestPaths.TempDirectory Work { get; } = TestPaths.Temp();

    public FakeDialogs Dialogs { get; } = new();

    public AppSettings Settings { get; }

    public MainWindowViewModel Vm { get; }

    public void Dispose()
    {
        Vm.Dispose();
        Work.Dispose();
    }

    public void UseToolkit(string version) => Vm.SettingsPage.Toolkits.Single(t => t.Version == version).MakeDefaultCommand.Execute(null);

    /// <summary>Creates a package the way Start does.</summary>
    /// <param name="finishChecks">True to let the checks that start with it finish. Otherwise they're stopped.</param>
    public async Task<PackageProject> CreateAsync(string installer, bool finishChecks = false)
    {
        // The checks that start with the installer change it when they finish. The app does that on the window's thread, so
        // here they have to wait for their turn too, until they're stopped.
        SynchronizationContext.SetSynchronizationContext(new OneAtATime());
        await Task.Yield();
        await Vm.Home.OpenDroppedAsync(installer);
        Vm.GoToSection("installer");
        var page = Assert.IsType<InstallerHubViewModel>(Vm.CurrentPage).Installer;
        for (var i = 0; finishChecks && page.IsCheckingInstaller; i++)
        {
            Assert.True(i < 3000, "The checks didn't finish.");
            await Task.Delay(10);
        }

        page.StopChecks();
        return Vm.Session!.Project;
    }

    public FlowPageViewModel OpenFlow(DeploymentType type)
    {
        Vm.GoToSection(type.ToString().ToLowerInvariant());
        return Vm.CurrentPage switch
        {
            DeploymentHubViewModel hub => type switch { DeploymentType.Install => hub.Install, DeploymentType.Uninstall => hub.Uninstall, _ => hub.Repair },
            FlowPageViewModel flow => flow,
            var other => throw new InvalidOperationException($"{other?.GetType().Name} has no steps."),
        };
    }

    /// <summary>The project as text without the values that differ each time one is made.</summary>
    public static string Comparable(PackageProject project)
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

    private void AddToolkit(ToolkitLibrary library, string version)
    {
        var folder = Path.Combine(Work, "src-" + version);
        Directory.CreateDirectory(Path.Combine(folder, "PSAppDeployToolkit"));
        File.WriteAllBytes(Path.Combine(folder, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
        File.WriteAllText(Path.Combine(folder, "PSAppDeployToolkit", "PSAppDeployToolkit.psd1"), $"@{{ ModuleVersion = '{version}' }}");
        library.Import(folder);
    }

    /// <summary>Runs what's posted to it in order and never two at once, as a window's thread does.</summary>
    private sealed class OneAtATime : SynchronizationContext
    {
        private readonly TaskScheduler _turns = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;

        public override void Post(SendOrPostCallback d, object? state) => Task.Factory.StartNew(
            () =>
            {
                SetSynchronizationContext(this);
                try
                {
                    d(state);
                }
                finally
                {
                    SetSynchronizationContext(null);
                }
            },
            CancellationToken.None, TaskCreationOptions.HideScheduler, _turns);
    }
}

/// <summary>A window's platform without a window: posts run at once, and timers never fire.</summary>
internal sealed class QuietPlatform : UiPlatform
{
    public override IUiTimer CreateTimer(TimeSpan interval, Action tick) => new NoTimer();

    public override void Post(Action action) => action();

    public override void ApplyTheme(string theme)
    {
    }

    private sealed class NoTimer : IUiTimer
    {
        public void Start()
        {
        }

        public void Stop()
        {
        }
    }
}

/// <summary>Answers the app's dialogs the way a test says a person would.</summary>
internal sealed class FakeDialogs : IDialogs
{
    private Func<DialogViewModel, bool> _show = _ => false;

    public string? OpenPath { get; set; }

    public IReadOnlyList<string> OpenPaths { get; set; } = [];

    public string? SavePath { get; set; }

    public string? FolderPath { get; set; }

    /// <summary>The button chosen in questions, counted from the left.</summary>
    public int Answer { get; set; }

    public List<(string Title, string Message)> Asked { get; } = [];

    /// <summary>How many dialogs with their own content were shown.</summary>
    public int Shown { get; private set; }

    /// <summary>Works the next dialogs of one kind. True confirms them. Another kind of dialog fails the test.</summary>
    public void On<T>(Func<T, bool> work)
        where T : DialogViewModel => _show = dialog => work(Assert.IsType<T>(dialog));

    /// <summary>Works dialogs of any kind.</summary>
    public void OnAny(Func<DialogViewModel, bool> work) => _show = work;

    public void Ignore() => _show = _ => false;

    public int OpenFilesCalls { get; private set; }

    public int SaveCalls { get; private set; }

    public int FolderCalls { get; private set; }

    public Task<string?> OpenFileAsync(string title, params FileType[] types) => Task.FromResult(OpenPath);

    public Task<IReadOnlyList<string>> OpenFilesAsync(string title, params FileType[] types)
    {
        OpenFilesCalls++;
        return Task.FromResult(OpenPaths);
    }

    public Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FileType[] types)
    {
        SaveCalls++;
        return Task.FromResult(SavePath);
    }

    public Task<string?> PickFolderAsync(string title)
    {
        FolderCalls++;
        return Task.FromResult(FolderPath);
    }

    public Task<int> AskAsync(string title, string message, params string[] buttons)
    {
        Asked.Add((title, message));
        return Task.FromResult(Answer);
    }

    /// <summary>The answer to an installer update.</summary>
    public InstallerUpdateChoice UpdateChoice { get; set; } = InstallerUpdateChoice.Apply;

    /// <summary>The offer to keep the previous version that came with the last installer update.</summary>
    public KeepPreviousOffer? KeepOffer { get; private set; }

    public Task<InstallerUpdateChoice> ConfirmInstallerUpdateAsync(InstallerUpdate update, KeepPreviousOffer? keep)
    {
        KeepOffer = keep;
        return Task.FromResult(UpdateChoice);
    }

    public Task<bool> ShowAsync(DialogViewModel dialog)
    {
        Shown++;
        var closed = false;
        void OnCloseRequested() => closed = true;
        dialog.CloseRequested += OnCloseRequested;
        var confirmed = _show(dialog) && !closed;
        dialog.CloseRequested -= OnCloseRequested;
        Assert.True(!confirmed || dialog.CanConfirm, "The dialog was confirmed while its button was off.");
        return Task.FromResult(confirmed);
    }

    public Task CopyTextAsync(string text) => Task.CompletedTask;
}
