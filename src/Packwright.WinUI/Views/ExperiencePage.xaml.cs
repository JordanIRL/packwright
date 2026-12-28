using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Packwright.App.ViewModels;
using Packwright.Core.Models;
using Packwright.WinUI.Controls;
using Packwright.WinUI.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;

namespace Packwright.WinUI.Views;

/// <summary>Closing apps, welcome dialog, progress, completion/restart prompts, branding and messages.</summary>
public sealed partial class ExperiencePage : UserControl, IStoppableView
{
    private bool _syncingSection;
    private bool _syncingType;
    private bool _syncingPreviewTheme;
    private bool _zoomDialogOpen;

    public ExperiencePage(ExperiencePageViewModel vm)
    {
        Vm = vm;
        _syncingSection = _syncingType = _syncingPreviewTheme = true;
        InitializeComponent();
        _syncingSection = _syncingType = _syncingPreviewTheme = false;

        SyncSectionBar();
        SyncTypeBars();
        SyncPreviewTheme();

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            SyncSectionBar();
            SyncTypeBars();
            SyncPreviewTheme();
        };
        Unloaded += (_, _) => Vm.PropertyChanged -= OnViewModelChanged;
    }

    public ExperiencePageViewModel Vm { get; }

    public string WelcomeModeGroup { get; } = $"WelcomeMode-{Guid.NewGuid():N}";

    public void StopTracking()
    {
        Vm.PropertyChanged -= OnViewModelChanged;
        Bindings.StopTracking();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExperiencePageViewModel.SelectedTab))
        {
            SyncSectionBar();
        }
        else if (e.PropertyName == nameof(ExperiencePageViewModel.SelectedType))
        {
            SyncTypeBars();
        }
        else if (e.PropertyName == nameof(ExperiencePageViewModel.PreviewDarkMode))
        {
            SyncPreviewTheme();
        }
    }

    private void SyncSectionBar() =>
        SelectorBarSync.SelectTag(SectionBar, Vm.SelectedTab.ToString(), ref _syncingSection);

    private void SyncTypeBars()
    {
        var tag = Vm.SelectedType.ToString();
        SelectorBarSync.SelectTag(TypeBar, tag, ref _syncingType);
        SelectorBarSync.SelectTag(ProgressTypeBar, tag, ref _syncingType);
    }

    private void SyncPreviewTheme()
    {
        var target = Vm.PreviewDarkMode ? "Dark" : "Light";
        SelectorBarSync.SelectTag(PreviewThemeBar, target, ref _syncingPreviewTheme);
        PreviewSurface.RequestedTheme = Vm.PreviewDarkMode ? ElementTheme.Dark : ElementTheme.Light;
    }

    private void OnSectionSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingSection && sender.SelectedItem?.Tag is string tag && Enum.TryParse<ExperienceTab>(tag, out var tab))
        {
            Vm.SelectedTab = tab;
        }
    }

    private void OnTypeSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingType && sender.SelectedItem?.Tag is string tag && Enum.TryParse<DeploymentType>(tag, out var type))
        {
            Vm.SelectedType = type;
        }
    }

    private void OnPreviewThemeSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingPreviewTheme && sender.SelectedItem?.Tag is string tag)
        {
            Vm.PreviewDarkMode = string.Equals(tag, "Dark", StringComparison.OrdinalIgnoreCase);
        }
    }

    private void OnAccentColorKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is TextBox box)
        {
            Vm.AccentColor = box.Text;
            e.Handled = true;
        }
    }

    private void OnDarkAccentColorKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is TextBox box)
        {
            Vm.DarkAccentColor = box.Text;
            e.Handled = true;
        }
    }

    private void OnNewProcessKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            Vm.AddProcessCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async void OnSuggestProcesses(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        try
        {
            var items = Packwright.Core.Analysis.ProcessSuggestions.For(Vm.Project);
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(new TextBlock
            {
                Text = items.Count == 0
                    ? "No more candidates found. Add names manually or run a full Sandbox test to identify the installed program."
                    : "Tick only the apps that need to close. Removal scripts also use these names. Check exclusions under Removal remediation.",
                TextWrapping = TextWrapping.Wrap,
            });
            var boxes = items.Select(p => new CheckBox { Content = $"{p.Name}   ·   {p.Source}", Tag = p.Name }).ToList();
            foreach (var box in boxes)
            {
                panel.Children.Add(box);
            }

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme,
                Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
                Title = "Suggested processes",
                CloseButtonText = "Close",
                PrimaryButtonText = items.Count > 0 ? "Add selected" : "",
                Content = new ScrollViewer { MaxHeight = 360, Content = panel },
            };
            dialog.IsPrimaryButtonEnabled = false;
            foreach (var option in boxes)
            {
                option.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
                option.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = boxes.Any(b => b.IsChecked == true);
            }

            if (await WinUIDialogs.TryShowDialogAsync(dialog) == ContentDialogResult.Primary)
            {
                foreach (var box in boxes.Where(b => b.IsChecked == true))
                {
                    Vm.Processes.Add(new ProcessToClose { Name = (string)box.Tag });
                }
            }
        }
        catch (Exception)
        {
            // Guard async void against unexpected dialog or suggestion failures.
        }
    }

    private void OnRemoveProcess(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProcessToClose process })
        {
            Vm.RemoveProcessCommand.Execute(process);
        }
    }

    private void OnSelectPreset(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PresetOptionViewModel preset })
        {
            Vm.SelectedPreset = preset;
        }
    }

    private void OnUseSwatch(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string hex })
        {
            Vm.UseSwatchCommand.Execute(hex);
        }
    }

    private async void OnZoomPreview(object sender, RoutedEventArgs e)
    {
        if (_zoomDialogOpen || WinUIDialogs.IsModalActive || XamlRoot is null || sender is not FrameworkElement { Tag: string kind })
        {
            return;
        }

        var (title, bytes) = kind switch
        {
            "Welcome" => (Vm.Preview.WelcomeHeading, Vm.RealWelcomePng),
            "Progress" => (Vm.Preview.ProgressHeading, Vm.RealProgressPng),
            "Completion" => ("Completion message", Vm.RealCompletionPng),
            "Restart" => (Vm.Preview.RestartHeading, Vm.RealRestartPng),
            _ => (string.Empty, null),
        };
        if (bytes is not { Length: > 0 })
        {
            return;
        }

        _zoomDialogOpen = true;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }

            // Rendered at 144 DPI (1.5x); divide by 1.5 so the lightbox displays exact 1:1 DIP size.
            double naturalWidth = 600;
            stream.Seek(0);
            try
            {
                var decoder = await BitmapDecoder.CreateAsync(stream);
                naturalWidth = Math.Round(decoder.PixelWidth / 1.5);
            }
            catch (Exception)
            {
            }

            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);

            var themeLabel = Vm.RealPreviewDarkMode ? "Dark mode" : "Light mode";
            var toolkitLabel = Vm.RealPreviewToolkitVersion.Length > 0
                ? $"PSAppDeployToolkit {Vm.RealPreviewToolkitVersion} · {themeLabel} · Actual size"
                : $"{themeLabel} · Actual size";

            var body = new StackPanel { Spacing = 12 };
            body.Children.Add(new TextBlock
            {
                Text = toolkitLabel,
                Style = (Style)Application.Current.Resources["CaptionStyle"],
            });

            var imageFrame = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = PreviewSurface.BorderBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new Image
                {
                    Source = bitmap,
                    MaxWidth = naturalWidth,
                    Stretch = Stretch.Uniform,
                },
            };
            body.Children.Add(new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = 560,
                Content = imageFrame,
            });

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme,
                Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
                Title = title,
                Content = body,
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close,
            };
            dialog.Resources["ContentDialogMaxWidth"] = Math.Max(680.0, naturalWidth + 80.0);
            await WinUIDialogs.TryShowDialogAsync(dialog);
        }
        catch (Exception)
        {
            // Ignore transient WinUI dialog/decode failures.
        }
        finally
        {
            _zoomDialogOpen = false;
        }
    }
}
