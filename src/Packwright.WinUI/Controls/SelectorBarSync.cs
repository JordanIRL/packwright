using Microsoft.UI.Xaml.Controls;

namespace Packwright.WinUI.Controls;

/// <summary>Keeps a SelectorBar's selection in sync with a view model tag without firing re-entrant SelectionChanged writes.</summary>
public static class SelectorBarSync
{
    public static void SelectTag(SelectorBar bar, string tag, ref bool syncing)
    {
        syncing = true;
        try
        {
            var target = bar.Items.FirstOrDefault(item =>
                item.Tag is string itemTag && string.Equals(itemTag, tag, StringComparison.OrdinalIgnoreCase));
            if (target is not null && !ReferenceEquals(bar.SelectedItem, target))
            {
                bar.SelectedItem = target;
            }
        }
        finally
        {
            syncing = false;
        }
    }
}
