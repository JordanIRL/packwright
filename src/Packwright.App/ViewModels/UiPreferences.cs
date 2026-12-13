using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.App.Services;

namespace Packwright.App.ViewModels;

/// <summary>App-wide display preferences that views bind to directly.</summary>
public sealed partial class UiPreferences : ObservableObject
{
    private AppSettings? _settings;

    public static UiPreferences Current { get; } = new();

    /// <summary>Shows every setting. When off, pages show the essentials with recommended defaults.</summary>
    [ObservableProperty] public partial bool ShowAdvanced { get; set; }

    public bool IsSimple => !ShowAdvanced;

    public void Attach(AppSettings settings)
    {
        _settings = settings;
        ShowAdvanced = settings.ShowAdvanced;
    }

    partial void OnShowAdvancedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSimple));
        if (_settings is not null && _settings.ShowAdvanced != value)
        {
            _settings.ShowAdvanced = value;
            _settings.Save();
        }
    }
}
