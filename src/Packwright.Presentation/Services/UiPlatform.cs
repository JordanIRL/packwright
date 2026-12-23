namespace Packwright.App.Services;

/// <summary>What the view models need from the UI framework: the UI thread, timers on it, and the theme.</summary>
/// <remarks>Each app sets <see cref="Current"/> once at startup, before it creates any view model.</remarks>
public abstract class UiPlatform
{
    private static UiPlatform? _current;

    public static UiPlatform Current
    {
        get => _current ?? throw new InvalidOperationException("The app must set UiPlatform.Current before it creates view models.");
        set => _current = value;
    }

    /// <summary>A stopped timer that calls <paramref name="tick"/> on the UI thread.</summary>
    public abstract IUiTimer CreateTimer(TimeSpan interval, Action tick);

    /// <summary>Runs <paramref name="action"/> on the UI thread after the work already queued.</summary>
    public abstract void Post(Action action);

    /// <summary>Applies the theme setting: Light, Dark or System.</summary>
    public abstract void ApplyTheme(string theme);
}

public interface IUiTimer
{
    void Start();

    void Stop();
}

/// <summary>Dispatches background <see cref="IProgress{T}"/> updates onto <see cref="UiPlatform.Current"/>.</summary>
internal sealed class UiProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => UiPlatform.Current.Post(() => handler(value));
}
