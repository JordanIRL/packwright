using CommunityToolkit.Mvvm.ComponentModel;

namespace Packwright.App.ViewModels;

/// <summary>A page shown in the main area.</summary>
public abstract partial class PageViewModel : ObservableObject, IDisposable
{
    public UiPreferences Ui => UiPreferences.Current;

    public abstract string Title { get; }

    public abstract string Subtitle { get; }

    public abstract string Icon { get; }

    /// <summary>Called each time the page is shown.</summary>
    public virtual void OnShown()
    {
    }

    /// <summary>Called when another page replaces this one.</summary>
    public virtual void OnHidden()
    {
    }

    /// <summary>Called when advanced settings are shown or hidden.</summary>
    public virtual void OnAdvancedChanged()
    {
    }

    /// <summary>Called when the project changed in the background (debounced).</summary>
    public virtual void OnProjectChanged()
    {
    }

    /// <summary>Releases timers and model event subscriptions when the page is discarded.</summary>
    public virtual void Dispose()
    {
    }
}
