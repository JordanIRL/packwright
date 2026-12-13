namespace Packwright.Core.Models;

/// <summary>Ready-made choices for how much people see when an app installs.</summary>
public enum ExperiencePreset
{
    /// <summary>Nothing appears; open apps are closed without warning.</summary>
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

    public static readonly IReadOnlyList<ExperiencePreset> All = Enum.GetValues<ExperiencePreset>();

    /// <summary>The preset new packages start with.</summary>
    public const ExperiencePreset Recommended = ExperiencePreset.AllowDefer;

    public static string Title(ExperiencePreset preset) => preset switch
    {
        ExperiencePreset.Quiet => "Install quietly",
        ExperiencePreset.AskToClose => "Ask people to close the app",
        ExperiencePreset.AllowDefer => "Let people put it off",
        _ => "Always ask first",
    };

    public static string Description(ExperiencePreset preset) => preset switch
    {
        ExperiencePreset.Quiet => "Nothing appears on screen. If the app is open, it's closed without warning, so unsaved work can be lost.",
        ExperiencePreset.AskToClose => "Nothing appears unless the app is open. Then people get 10 minutes to save their work before it closes.",
        ExperiencePreset.AllowDefer => $"Nothing appears unless the app is open. Then people can put the install off up to {DeferTimes} times, or save their work and let it close within 10 minutes.",
        _ => $"A dialog always asks before installing, even when the app isn't open. People can put it off up to {DeferTimes} times.",
    };

    /// <summary>Sets the welcome options for a preset, leaving settings the presets don't cover alone.</summary>
    public static void Apply(WelcomeOptions options, ExperiencePreset preset)
    {
        options.Mode = preset == ExperiencePreset.AlwaysAsk ? WelcomeMode.Always : WelcomeMode.WhenAppsToClose;
        options.Silent = preset == ExperiencePreset.Quiet;
        options.AllowDefer = preset is ExperiencePreset.AllowDefer or ExperiencePreset.AlwaysAsk;
        options.AllowDeferOnlyWhenAppsOpen = false;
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
        foreach (var preset in All)
        {
            var expected = new WelcomeOptions();
            Apply(expected, preset);
            if (options.Mode == expected.Mode
                && options.Silent == expected.Silent
                && options.AllowDefer == expected.AllowDefer
                && !options.AllowDeferOnlyWhenAppsOpen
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
