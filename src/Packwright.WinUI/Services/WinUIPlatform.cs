using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Packwright.App.Services;

namespace Packwright.WinUI.Services;

/// <summary>The UI thread, timers and theme for the shared view models, from WinUI.</summary>
public sealed class WinUIPlatform(DispatcherQueue queue) : UiPlatform
{
    private FrameworkElement? _root;
    private string _theme = "System";

    /// <summary>The window's root element, which carries the theme. Settings may apply a theme before it exists.</summary>
    public void Attach(FrameworkElement root)
    {
        _root = root;
        UpdateTheme();
    }

    public override IUiTimer CreateTimer(TimeSpan interval, Action tick)
    {
        var timer = queue.CreateTimer();
        timer.Interval = interval;
        timer.IsRepeating = true;
        timer.Tick += (_, _) => tick();
        return new Timer(timer);
    }

    public override void Post(Action action) => queue.TryEnqueue(DispatcherQueuePriority.Low, () => action());

    public override void ApplyTheme(string theme)
    {
        _theme = theme;
        UpdateTheme();
    }

    private void UpdateTheme()
    {
        if (_root is not null)
        {
            _root.RequestedTheme = string.Equals(_theme, "Light", StringComparison.OrdinalIgnoreCase) ? ElementTheme.Light
                : string.Equals(_theme, "Dark", StringComparison.OrdinalIgnoreCase) ? ElementTheme.Dark
                : ElementTheme.Default;
        }
    }

    private sealed class Timer(DispatcherQueueTimer timer) : IUiTimer
    {
        public void Start() => timer.Start();

        public void Stop() => timer.Stop();
    }
}
