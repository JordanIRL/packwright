using Avalonia.Controls;
using Packwright.App.ViewModels;

namespace Packwright.App.Views;

public sealed partial class MainWindow : Window
{
    private bool _closeConfirmed;

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closeConfirmed || DataContext is not MainWindowViewModel vm || vm.Session is null)
        {
            return;
        }

        e.Cancel = true;
        if (await vm.ConfirmDiscardAsync())
        {
            _closeConfirmed = true;
            Close();
        }
    }
}
