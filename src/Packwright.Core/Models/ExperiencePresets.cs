namespace Packwright.Core.Models;

/// <summary>Ready-made choices for how much people see when an app installs.</summary>
public enum ExperiencePreset
{
    /// <summary>Open apps are closed without a welcome prompt.</summary>
    Quiet,

    /// <summary>People are asked to save their work and close the apps.</summary>
    AskToClose,

    /// <summary>People can put the install off a few times when apps are open.</summary>
    AllowDefer,

    /// <summary>The welcome dialog always appears and people can put the install off.</summary>
    AlwaysAsk,
}

public static class ExperiencePresets
{
    public const int DeferTimes = 3;
    public const int CloseCountdownSeconds = 600;

    public static readonly IReadOnlyList<ExperiencePreset> All =
        [Default, ExperiencePreset.AskToClose, ExperiencePreset.AllowDefer, ExperiencePreset.AlwaysAsk];

    /// <summary>The preset new packages start with: no dialog, and listed apps are closed without asking.</summary>
    public const ExperiencePreset Default = ExperiencePreset.Quiet;

    public static string Title(ExperiencePreset preset) => preset switch
    {
        ExperiencePreset.Quiet => "Close without asking",
        ExperiencePreset.AskToClose => "Ask to close apps",
        ExperiencePreset.AllowDefer => "Allow deferrals",
        _ => "Always ask first",
    };

    public static string Description(ExperiencePreset preset) => preset switch
    {
        ExperiencePreset.Quiet => "Close listed apps immediately. People may lose unsaved work.",
        ExperiencePreset.AskToClose => "Give people 10 minutes to save their work before closing open apps.",
        ExperiencePreset.AllowDefer => $"If a listed app is open, give people 10 minutes to save or defer up to {DeferTimes} times.",
        _ => $"Offer up to {DeferTimes} deferrals even when no apps are open.",
    };

    /// <summary>Sets the welcome options for a preset, leaving settings the presets don't cover alone.</summary>
    public static void Apply(WelcomeOptions options, ExperiencePreset preset)
    {
        options.Mode = preset == ExperiencePreset.AlwaysAsk ? WelcomeMode.Always : WelcomeMode.WhenAppsToClose;
        options.Silent = preset == ExperiencePreset.Quiet;
        options.AllowDefer = preset is ExperiencePreset.AllowDefer or ExperiencePreset.AlwaysAsk;
        options.AllowDeferOnlyWhenAppsOpen = preset == ExperiencePreset.AllowDefer;
        options.DeferTimes = options.AllowDefer ? DeferTimes : null;
        options.DeferDays = null;
        options.DeferDeadline = null;
        options.ForceCountdown = null;
        options.ForceCloseProcessesCountdown = null;
        options.CloseProcessesCountdown = preset == ExperiencePreset.Quiet ? null : CloseCountdownSeconds;
    }

    /// <summary>The preset the options match, or null when they've been set up some other way.</summary>
    public static ExperiencePreset? Match(WelcomeOptions options)
    {
        // Closing apps without asking ignores the deferral and countdown settings, which stay for when the dialog
        // is turned back on.
        if (options.Silent)
        {
            return options.Mode == WelcomeMode.WhenAppsToClose ? ExperiencePreset.Quiet : null;
        }

        foreach (var preset in All)
        {
            var expected = new WelcomeOptions();
            Apply(expected, preset);
            if (options.Mode == expected.Mode
                && options.Silent == expected.Silent
                && options.AllowDefer == expected.AllowDefer
                && options.AllowDeferOnlyWhenAppsOpen == expected.AllowDeferOnlyWhenAppsOpen
                && options.DeferTimes == expected.DeferTimes
                && options.DeferDays is null
                && options.DeferDeadline is null
                && options.ForceCountdown is null
                && options.ForceCloseProcessesCountdown is null
                && options.CloseProcessesCountdown == expected.CloseProcessesCountdown)
            {
                return preset;
            }
        }

        return null;
    }
}
