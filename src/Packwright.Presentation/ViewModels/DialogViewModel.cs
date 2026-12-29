using CommunityToolkit.Mvvm.ComponentModel;

namespace Packwright.App.ViewModels;

/// <summary>What a dialog with its own content shows, apart from the content itself.</summary>
public abstract partial class DialogViewModel : ObservableObject
{
    public abstract string Title { get; }

    /// <summary>The button that accepts the dialog. Empty when there is nothing to accept.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CloseLabel))]
    public partial string ConfirmLabel { get; protected set; } = string.Empty;

    [ObservableProperty] public partial bool CanConfirm { get; protected set; } = true;

    /// <summary>Raised when the dialog has to close for something else, such as a file picker, before it's shown again.</summary>
    public event Action? CloseRequested;

    protected void RequestClose() => CloseRequested?.Invoke();

    public string CloseLabel => ConfirmLabel.Length == 0 ? "Close" : "Cancel";
}
