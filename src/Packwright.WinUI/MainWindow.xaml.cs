using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Packwright.App.ViewModels;
using Packwright.WinUI.Services;
using Packwright.WinUI.Views;
using Windows.Graphics;

namespace Packwright.WinUI;

public sealed partial class MainWindow : Window
{
    private readonly List<(NavItem Item, NavigationViewItem Container, PropertyChangedEventHandler Handler)> _navItems = [];
    private int _syncingNav;
    private bool _navRebuildQueued;
    private bool _closing;
    private bool _closeConfirmed;

    public MainWindow(MainWindowViewModel vm)
    {
        Vm = vm;
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "packwright.ico"));
        PlaceWindow(width: 1380, height: 880, minWidth: 1080, minHeight: 680);

        Root.ActualThemeChanged += (_, _) => UpdateCaptionButtons();
        UpdateCaptionButtons();
        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
        Vm.PropertyChanged += OnViewModelChanged;
        RebuildNavigation();
        ShowPage();
    }

    public MainWindowViewModel Vm { get; }

    /// <summary>The element that carries the theme.</summary>
    public FrameworkElement RootElement => Root;

    public string TitleBarSubtitle(string? name, bool dirty) =>
        string.IsNullOrEmpty(name) ? string.Empty : dirty ? name + " •" : name;

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainWindowViewModel.StartItems):
            case nameof(MainWindowViewModel.PackageItems):
            case nameof(MainWindowViewModel.OutputItems):
            case nameof(MainWindowViewModel.ToolItems):
                QueueNavigationRebuild();
                break;
            case nameof(MainWindowViewModel.CurrentPage):
                ShowPage();
                break;
            case nameof(MainWindowViewModel.WindowTitle):
                AppWindow.Title = Vm.WindowTitle;
                if (Vm.IsOverview)
                {
                    PageTitle.Text = Vm.Session?.DisplayName ?? string.Empty;
                }
                break;
            case nameof(MainWindowViewModel.Toast):
                Toast.Message = Vm.Toast ?? string.Empty;
                Toast.IsOpen = Vm.Toast is not null;
                break;
        }
    }

    // ------------------------------------------------------------------ navigation

    /// <summary>The view model raises one change per group, so the pane is rebuilt once after all of them.</summary>
    private void QueueNavigationRebuild()
    {
        if (!_navRebuildQueued)
        {
            _navRebuildQueued = true;
            DispatcherQueue.TryEnqueue(() =>
            {
                _navRebuildQueued = false;
                RebuildNavigation();
            });
        }
    }

    private void RebuildNavigation()
    {
        _syncingNav++;
        try
        {
            foreach (var (item, _, handler) in _navItems)
            {
                item.PropertyChanged -= handler;
            }

            _navItems.Clear();
            Nav.MenuItems.Clear();
            Nav.FooterMenuItems.Clear();
            AddItems(Nav.MenuItems, Vm.StartItems);
            if (Vm.HasPackageItems)
            {
                Nav.MenuItems.Add(new NavigationViewItemHeader { Content = "Package" });
                AddItems(Nav.MenuItems, Vm.PackageItems);
                Nav.MenuItems.Add(new NavigationViewItemHeader { Content = "Output" });
                AddItems(Nav.MenuItems, Vm.OutputItems);
            }

            AddItems(Nav.FooterMenuItems, Vm.ToolItems);
            SelectCurrentItem();
        }
        finally
        {
            _syncingNav--;
        }
    }

    private void AddItems(IList<object> target, IEnumerable<NavItem> items)
    {
        foreach (var item in items)
        {
            var container = new NavigationViewItem { Content = item.Title, Tag = item, Icon = Icons.Create(item.Icon) };
            UpdateBadge(container, item);
            PropertyChangedEventHandler handler = (_, e) =>
            {
                if (e.PropertyName is nameof(NavItem.ErrorCount) or nameof(NavItem.WarningCount))
                {
                    UpdateBadge(container, item);
                }
            };
            item.PropertyChanged += handler;
            _navItems.Add((item, container, handler));
            target.Add(container);
        }
    }

    private static void UpdateBadge(NavigationViewItem container, NavItem item)
    {
        container.InfoBadge = item.HasErrors ? Badge(item.ErrorCount, "CriticalValueInfoBadgeStyle")
            : item.HasWarningsOnly ? Badge(item.WarningCount, "CautionValueInfoBadgeStyle")
            : null;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(container,
            item.HasErrors ? $"{item.Title}, {item.ErrorCount} to fix"
            : item.HasWarningsOnly ? $"{item.Title}, {item.WarningCount} to check"
            : item.Title);
    }

    private static InfoBadge Badge(int value, string style) =>
        new() { Value = value, Style = (Style)Application.Current.Resources[style] };

    private void SelectCurrentItem()
    {
        var container = _navItems.FirstOrDefault(n => n.Item == Vm.SelectedNav).Container;
        if (!ReferenceEquals(Nav.SelectedItem, container))
        {
            _syncingNav++;
            try
            {
                Nav.SelectedItem = container;
            }
            finally
            {
                _syncingNav--;
            }
        }
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingNav == 0 && args.SelectedItemContainer?.Tag is NavItem item && item != Vm.SelectedNav)
        {
            Vm.SelectCommand.Execute(item);
        }
    }

    private void ShowPage()
    {
        var page = Vm.CurrentPage;
        PageTitle.Text = Vm.IsOverview ? Vm.Session?.DisplayName ?? string.Empty : page?.Title ?? string.Empty;
        PageSubtitle.Text = page?.Subtitle ?? string.Empty;
        PageSubtitle.Visibility = Vm.IsOverview ? Visibility.Collapsed : Visibility.Visible;
        PageHost.Content = page switch
        {
            null => null,
            HomeViewModel home => new HomePage(home),
            OverviewPageViewModel overview => new OverviewPage(overview),
            InstallerPageViewModel installer => new InstallerPage(installer),
            ApplicationPageViewModel application => new ApplicationPage(application),
            FilesPageViewModel files => new FilesPage(files),
            ExperiencePageViewModel experience => new ExperiencePage(experience),
            FlowPageViewModel flow => new FlowPage(flow),
            DetectionPageViewModel detection => new DetectionPage(detection),
            IntunePageViewModel intune => new IntunePage(intune),
            BuildPageViewModel build => new BuildPage(build),
            ScriptPageViewModel script => new ScriptPage(script),
            SettingsPageViewModel settings => new SettingsPage(settings),
            _ => null,
        };
        SelectCurrentItem();
    }

    // ------------------------------------------------------------------ commands and closing

    private void OnSave(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => Run(Vm.SaveCommand, args);

    private void OnSaveAs(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => Run(Vm.SaveAsCommand, args);

    private void OnOpen(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => Run(Vm.OpenProjectCommand, args);

    private void OnNew(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => Run(Vm.NewFromInstallerCommand, args);

    private static void Run(System.Windows.Input.ICommand command, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }

        args.Handled = true;
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed || Vm.Session is null)
        {
            return;
        }

        args.Cancel = true;
        if (_closing)
        {
            return;
        }

        _closing = true;
        try
        {
            if (await Vm.ConfirmDiscardAsync())
            {
                _closeConfirmed = true;
                Close();
            }
        }
        finally
        {
            _closing = false;
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        Vm.PropertyChanged -= OnViewModelChanged;
        foreach (var (item, _, handler) in _navItems)
        {
            item.PropertyChanged -= handler;
        }

        _navItems.Clear();
        ((object)Vm as IDisposable)?.Dispose();
    }

    // ------------------------------------------------------------------ window

    /// <summary>Sizes the window in view pixels, centred on the screen it opens on.</summary>
    private void PlaceWindow(int width, int height, int minWidth, int minHeight)
    {
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var w = Math.Min((int)(width * scale), area.Width);
        var h = Math.Min((int)(height * scale), area.Height);
        AppWindow.MoveAndResize(new RectInt32(area.X + ((area.Width - w) / 2), area.Y + ((area.Height - h) / 2), w, h));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(minWidth * scale);
            presenter.PreferredMinimumHeight = (int)(minHeight * scale);
        }
    }

    /// <summary>The minimise, maximise and close buttons follow the app's theme, which can differ from Windows'.</summary>
    private void UpdateCaptionButtons() =>
        AppWindow.TitleBar.PreferredTheme = Root.ActualTheme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
