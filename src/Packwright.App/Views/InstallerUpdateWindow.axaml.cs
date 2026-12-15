using Avalonia.Controls;
using Avalonia.Interactivity;
using Packwright.Core;
using Packwright.Core.Workflow;

namespace Packwright.App.Views;

public sealed partial class InstallerUpdateWindow : Window
{
    public InstallerUpdateWindow() => InitializeComponent();

    public InstallerUpdateWindow(InstallerUpdate update)
        : this()
    {
        DataContext = update;
        var changes = new List<string>();
        if (update.StepsChanged > 0)
        {
            changes.Add(PackageWorkflow.Plural(update.StepsChanged, "deployment step"));
        }

        if (update.RulesChanged > 0)
        {
            changes.Add(PackageWorkflow.Plural(update.RulesChanged, "detection rule"));
        }

        Summary.Text = changes.Count == 0 ? "Deployment steps and detection stay the same."
            : $"Packwright will update {string.Join(" and ", changes)}.";
    }

    private void Apply(object? sender, RoutedEventArgs e) => Close(true);

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
}
