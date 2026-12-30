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
    private readonly Dictionary<PageViewModel, UserControl> _pageCache = new(ReferenceEqualityComparer.Instance);
    private int _syncingNav;
    private bool _navRebuildQueued;
    private bool _closing;
    private bool _closeConfirmed;
    private bool _closed;

    public MainWindow(MainWindowViewModel vm)
    {
        Vm = vm;
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        // As high as AppTitleBar without content. Tall buttons would hang over the page below it.
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        SystemBackdrop = new MicaBackdrop();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "packwright.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        PlaceWindow(width: 1380, height: 880, minWidth: 1080, minHeight: 680);

        Root.ActualThemeChanged += OnActualThemeChanged;
        UpdateCaptionButtons();
        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
        Vm.PropertyChanged += OnViewModelChanged;
        RebuildNavigation();
        ShowPage();
        UpdateProjectPillLayout();
    }

    public MainWindowViewModel Vm { get; }

    /// <summary>The element that carries the theme.</summary>
    public FrameworkElement RootElement => Root;

    public string TitleBarSubtitle(string? name, bool dirty) =>
        string.IsNullOrEmpty(name) ? string.Empty : dirty ? name + " •" : name;

    public string SaveLabel(bool dirty) => dirty ? "Save" : "Saved";

    public string SaveIconTone(bool dirty) => dirty ? "Accent" : "Muted";

    private void OnActualThemeChanged(FrameworkElement sender, object args) => UpdateCaptionButtons();

    private void OnPaneToggleRequested(TitleBar sender, object args)
    {
        Nav.IsPaneOpen = !Nav.IsPaneOpen;
        UpdateProjectPillLayout();
    }

    private void OnPaneOpening(NavigationView sender, object args) => SetProjectPillExpanded(true);

    private void OnPaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args) => SetProjectPillExpanded(false);

    private void OnDisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args) => UpdateProjectPillLayout();

    private void UpdateProjectPillLayout() => SetProjectPillExpanded(Nav.IsPaneOpen);

    private void SetProjectPillExpanded(bool expanded)
    {
        ExpandedProjectPill.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        CompactProjectPill.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed)
        {
            return;
        }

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
        if (_closed || _navRebuildQueued)
        {
            return;
        }

        _navRebuildQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _navRebuildQueued = false;
            if (!_closed)
            {
                RebuildNavigation();
            }
        });
    }

    private void RebuildNavigation()
    {
        if (_closed)
        {
            return;
        }

        PruneStalePageCache();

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
                Nav.MenuItems.Add(new NavigationViewItemHeader { Content = Vm.PackageSectionHeader });
                AddItems(Nav.MenuItems, Vm.PackageItems);
                if (Vm.HasOutputItems)
                {
                    Nav.MenuItems.Add(new NavigationViewItemHeader { Content = "Deliver" });
                    AddItems(Nav.MenuItems, Vm.OutputItems);
                }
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
            ToolTipService.SetToolTip(container, item.Title);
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

    /// <summary>Evicts cached views for pages no longer in NavItems and stops their x:Bind trackers.</summary>
    private void PruneStalePageCache()
    {
        var active = new HashSet<PageViewModel>(Vm.NavItems.Select(n => n.Page), ReferenceEqualityComparer.Instance);
        var stale = _pageCache.Keys.Where(k => !active.Contains(k)).ToList();
        foreach (var key in stale)
        {
            if (_pageCache.Remove(key, out var view))
            {
                if (ReferenceEquals(PageHost.Content, view))
                {
                    PageHost.Content = null;
                }

                (view as IStoppableView)?.StopTracking();
            }
        }
    }

    private void ShowPage()
    {
        if (_closed)
        {
            return;
        }

        var page = Vm.CurrentPage;
        if (page is null)
        {
            PageHost.Content = null;
            SelectCurrentItem();
            return;
        }

        if (!_pageCache.TryGetValue(page, out var view))
        {
            view = CreatePageView(page);
            if (view is not null)
            {
                _pageCache[page] = view;
            }
        }

        PageHost.Content = view;
        SelectCurrentItem();
    }

    private static UserControl? CreatePageView(PageViewModel page) => page switch
    {
        HomeViewModel home => new HomePage(home),
        OverviewPageViewModel overview => new OverviewPage(overview),
        InstallerHubViewModel installerHub => new InstallerHubPage(installerHub),
        DeploymentHubViewModel deploymentHub => new DeploymentHubPage(deploymentHub),
        ExperiencePageViewModel experience => new ExperiencePage(experience),
        IntuneHubViewModel intuneHub => new IntuneHubPage(intuneHub),
        IntunePageViewModel intune => new IntunePage(intune, IntuneSection.Remediation),
        FlowPageViewModel flow => new FlowPage(flow),
        BuildPageViewModel build => new BuildPage(build),
        SettingsPageViewModel settings => new SettingsPage(settings),
        PackagesPageViewModel packages => new PackagesPage(packages),
        RemediationsPageViewModel remediations => new RemediationsPage(remediations),
        _ => null,
    };

    // ------------------------------------------------------------------ commands and closing

    private void OnSave(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => Run(Vm.SaveCommand, args);

    private void OnSaveAs(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => Run(Vm.SaveAsCommand, args);

    private void OnOpen(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => Run(Vm.OpenProjectCommand, args);

    private void OnNew(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => Run(Vm.NewFromInstallerCommand, args);

    private async void Run(System.Windows.Input.ICommand command, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (WinUIDialogs.IsModalActive)
        {
            return;
        }

        try
        {
            await FinishTypingAsync();
            if (!_closed && !WinUIDialogs.IsModalActive && command.CanExecute(null))
            {
                command.Execute(null);
            }
        }
        catch (Exception)
        {
            // Guard async void against unexpected focus or command failures.
        }
    }

    /// <summary>
    /// Some boxes hand over their text when they lose the keyboard, such as those for a colour or an address. A click on a
    /// button does that. A key or the window's close button doesn't, so the last thing typed would be lost.
    /// </summary>
    private bool IsTyping => Root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is TextBox { IsEnabled: true };

    private async Task FinishTypingAsync()
    {
        if (Root.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not TextBox { IsEnabled: true } box)
        {
            return;
        }

        var (start, length) = (box.SelectionStart, box.SelectionLength);
        var left = new TaskCompletionSource();
        void OnLeft(object sender, RoutedEventArgs e) => left.TrySetResult();
        box.LostFocus += OnLeft;
        box.IsEnabled = false;
        box.IsEnabled = true;
        await Task.WhenAny(left.Task, Task.Delay(200));
        box.LostFocus -= OnLeft;
        if (box.IsLoaded)
        {
            box.Focus(FocusState.Programmatic);
            var clampedStart = Math.Clamp(start, 0, box.Text.Length);
            var clampedLength = Math.Clamp(length, 0, box.Text.Length - clampedStart);
            box.Select(clampedStart, clampedLength);
        }
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed || _closed)
        {
            return;
        }

        // Do not close the window underneath an active modal dialog or picker, which can hold unsaved edits.
        if (WinUIDialogs.IsModalActive)
        {
            args.Cancel = true;
            return;
        }

        // Settings can hold something just typed too, without a package open.
        if (Vm.Session is null && !IsTyping && !Vm.HasActiveBulkRemediation)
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
            await FinishTypingAsync();
            if (Vm.HasActiveBuild)
            {
                var answer = await Vm.Dialogs.AskAsync("Stop the build?", "A package build is still running. Stop it and exit Packwright?", "Stop and exit", "Keep building");
                if (answer != 0)
                {
                    return;
                }

                Vm.CancelActiveBuild();
            }

            if (Vm.HasActiveBulkRemediation)
            {
                var answer = await Vm.Dialogs.AskAsync("Stop generating remediations?", "Bulk removal remediation generation is still running. Stop it and exit Packwright?", "Stop and exit", "Keep running");
                if (answer != 0)
                {
                    return;
                }

                Vm.CancelActiveBulkRemediation();
            }

            if (await Vm.ConfirmDiscardAsync())
            {
                _closeConfirmed = true;
                Close();
            }
        }
        catch (Exception)
        {
            // Guard async void against unexpected dialog/close failures.
        }
        finally
        {
            _closing = false;
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        AppWindow.Closing -= OnClosing;
        Root.ActualThemeChanged -= OnActualThemeChanged;
        Vm.PropertyChanged -= OnViewModelChanged;
        foreach (var (item, _, handler) in _navItems)
        {
            item.PropertyChanged -= handler;
        }

        _navItems.Clear();

        PageHost.Content = null;
        foreach (var view in _pageCache.Values)
        {
            (view as IStoppableView)?.StopTracking();
        }

        _pageCache.Clear();
        Bindings.StopTracking();
        Vm.Dispose();
    }

    // ------------------------------------------------------------------ window

    /// <summary>Sizes the window in view pixels, centred on the screen it opens on.</summary>
    private void PlaceWindow(int width, int height, int minWidth, int minHeight)
    {
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary)?.WorkArea;
        if (workArea is { } area)
        {
            var w = Math.Min((int)(width * scale), area.Width);
            var h = Math.Min((int)(height * scale), area.Height);
            AppWindow.MoveAndResize(new RectInt32(area.X + ((area.Width - w) / 2), area.Y + ((area.Height - h) / 2), w, h));
        }

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            var minW = (int)(minWidth * scale);
            var minH = (int)(minHeight * scale);
            presenter.PreferredMinimumWidth = workArea is { } a ? Math.Min(minW, a.Width) : minW;
            presenter.PreferredMinimumHeight = workArea is { } b ? Math.Min(minH, b.Height) : minH;
        }
    }

    /// <summary>The minimise, maximise and close buttons follow the app's theme, which can differ from Windows'.</summary>
    private void UpdateCaptionButtons() =>
        AppWindow.TitleBar.PreferredTheme = Root.ActualTheme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
