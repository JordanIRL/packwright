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

    public App() => InitializeComponent();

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
            _window.RootElement.Loaded += async (_, _) => await vm.Home.OpenDroppedAsync(path);
        }

        _window.Activate();
    }
}
