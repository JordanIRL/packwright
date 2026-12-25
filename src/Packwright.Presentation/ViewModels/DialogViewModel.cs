using CommunityToolkit.Mvvm.ComponentModel;

namespace Packwright.App.ViewModels;

/// <summary>What a dialog with its own content shows, apart from the content itself.</summary>
public abstract partial class DialogViewModel : ObservableObject
{
    public abstract string Title { get; }

    /// <summary>The button that accepts the dialog. Empty when there is nothing to accept.</summary>
    [ObservableProperty] public partial string ConfirmLabel { get; protected set; } = string.Empty;

    [ObservableProperty] public partial bool CanConfirm { get; protected set; } = true;

    public string CloseLabel => ConfirmLabel.Length == 0 ? "Close" : "Cancel";
}
