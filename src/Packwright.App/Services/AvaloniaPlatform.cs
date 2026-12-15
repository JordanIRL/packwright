using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Packwright.App.Services;

/// <summary>The UI thread, timers and theme for the shared view models, from Avalonia.</summary>
public sealed class AvaloniaPlatform : UiPlatform
{
    public override IUiTimer CreateTimer(TimeSpan interval, Action tick)
    {
        var timer = new DispatcherTimer { Interval = interval };
        timer.Tick += (_, _) => tick();
        return new Timer(timer);
    }

    public override void Post(Action action) => Dispatcher.UIThread.Post(action, DispatcherPriority.Background);

    public override void ApplyTheme(string theme)
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = theme switch
            {
                "Light" => ThemeVariant.Light,
                "Dark" => ThemeVariant.Dark,
                _ => ThemeVariant.Default,
            };
        }
    }

    private sealed class Timer(DispatcherTimer timer) : IUiTimer
    {
        public void Start() => timer.Start();

        public void Stop() => timer.Stop();
    }
}
