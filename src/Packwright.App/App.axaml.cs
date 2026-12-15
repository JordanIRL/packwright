using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.App.Views;
using Packwright.Core.Packaging;

namespace Packwright.App;

public sealed partial class App : Application
{
    public override void Initialize()
    {
        UiPlatform.Current = new AvaloniaPlatform();
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settings = AppSettings.Load();
            SettingsPageViewModel.ApplyTheme(settings.Theme);
            var window = new MainWindow();
            var vm = new MainWindowViewModel(new Dialogs(() => window), settings, new ToolkitLibrary());
            window.DataContext = vm;
            desktop.MainWindow = window;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;

            var path = desktop.Args?.FirstOrDefault(a => File.Exists(a) || Directory.Exists(a));
            if (path is not null)
            {
                window.Opened += async (_, _) => await vm.Home.OpenDroppedAsync(path);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
