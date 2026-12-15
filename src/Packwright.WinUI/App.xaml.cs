using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Packaging;
using Packwright.WinUI.Services;

namespace Packwright.WinUI;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var platform = new WinUIPlatform(DispatcherQueue.GetForCurrentThread());
        UiPlatform.Current = platform;

        var settings = AppSettings.Load();
        SettingsPageViewModel.ApplyTheme(settings.Theme);
        var vm = new MainWindowViewModel(new WinUIDialogs(() => _window), settings, new ToolkitLibrary());
        _window = new MainWindow(vm);
        platform.Attach(_window.RootElement);

        var path = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(a => File.Exists(a) || Directory.Exists(a));
        if (path is not null)
        {
            RoutedEventHandler? onLoaded = null;
            onLoaded = async (_, _) =>
            {
                _window.RootElement.Loaded -= onLoaded;
                try
                {
                    await vm.Home.OpenDroppedAsync(path);
                }
                catch (Exception)
                {
                    // OpenDroppedAsync shows its own error dialogs; guard async void against unexpected failures.
                }
            };
            _window.RootElement.Loaded += onLoaded;
        }

        _window.Activate();
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        var details = $"[{DateTimeOffset.Now:o}] Unhandled UI exception: {e.Message}{Environment.NewLine}{e.Exception}{Environment.NewLine}";
        Trace.WriteLine(details);
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packwright");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.log"), details + Environment.NewLine);
        }
        catch (Exception)
        {
            // Never throw from the crash logger itself.
        }
    }
}
