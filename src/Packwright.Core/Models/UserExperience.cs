using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Packwright.Core.Models;

/// <summary>Everything the end user sees: the welcome dialog, progress, completion and restart prompts.</summary>
public partial class UserExperience : ObservableObject
{
    /// <summary>Applications that must be closed before the deployment runs. Becomes <c>AppProcessesToClose</c>.</summary>
    [ObservableProperty] public partial ObservableCollection<ProcessToClose> ProcessesToClose { get; set; } = [];

    /// <summary>Names never stopped by the removal script, even when running from the app folder.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    [ObservableProperty] public partial string? RemovalExclusions { get; set; }

    [ObservableProperty] public partial WelcomeOptions InstallWelcome { get; set; } = WelcomeOptions.InstallDefaults();
    [ObservableProperty] public partial WelcomeOptions UninstallWelcome { get; set; } = WelcomeOptions.MaintenanceDefaults();
    [ObservableProperty] public partial WelcomeOptions RepairWelcome { get; set; } = WelcomeOptions.MaintenanceDefaults();

    [ObservableProperty] public partial ProgressOptions InstallProgress { get; set; } = new();
    [ObservableProperty] public partial ProgressOptions UninstallProgress { get; set; } = new();
    [ObservableProperty] public partial ProgressOptions RepairProgress { get; set; } = new();

    [ObservableProperty] public partial CompletionPromptOptions CompletionPrompt { get; set; } = new();
    [ObservableProperty] public partial RestartPromptOptions RestartPrompt { get; set; } = new();

    /// <summary>Optional extra text shown under the welcome message (written to strings.psd1).</summary>
    [ObservableProperty] public partial string WelcomeCustomMessage { get; set; } = string.Empty;

    /// <summary>Optional custom dialog messages written to Strings\strings.psd1. Empty keeps Packwright's defaults.</summary>
    [ObservableProperty] public partial DialogWordingOptions Wording { get; set; } = new();

    public WelcomeOptions GetWelcome(DeploymentType type) => type switch
    {
        DeploymentType.Install => InstallWelcome,
        DeploymentType.Uninstall => UninstallWelcome,
        _ => RepairWelcome,
    };

    public ProgressOptions GetProgress(DeploymentType type) => type switch
    {
        DeploymentType.Install => InstallProgress,
        DeploymentType.Uninstall => UninstallProgress,
        _ => RepairProgress,
    };
}

public partial class ProcessToClose : ObservableObject
{
    /// <summary>Process name without the .exe extension.</summary>
    [ObservableProperty] public partial string Name { get; set; } = string.Empty;

    /// <summary>Friendly name shown to the user. Optional.</summary>
    [ObservableProperty] public partial string Description { get; set; } = string.Empty;
}

public enum WelcomeMode
{
    /// <summary>Always show the welcome dialog (needed for deferrals).</summary>
    Always,

    /// <summary>Only show the dialog when there are processes to close.</summary>
    WhenAppsToClose,

    /// <summary>Never call the welcome dialog, so listed apps aren't closed either. Imported packages without one use this.</summary>
    Never,
}

public partial class WelcomeOptions : ObservableObject
{
    [ObservableProperty] public partial WelcomeMode Mode { get; set; } = WelcomeMode.Always;

    // Deferral
    [ObservableProperty] public partial bool AllowDefer { get; set; }
    [ObservableProperty] public partial bool AllowDeferOnlyWhenAppsOpen { get; set; }
    [ObservableProperty] public partial int? DeferTimes { get; set; }
    [ObservableProperty] public partial double? DeferDays { get; set; }
    [ObservableProperty] public partial DateTime? DeferDeadline { get; set; }
    [ObservableProperty] public partial int? DeferRunIntervalMinutes { get; set; }

    // Countdowns (seconds)
    [ObservableProperty] public partial int? CloseProcessesCountdown { get; set; }
    [ObservableProperty] public partial int? ForceCloseProcessesCountdown { get; set; }
    [ObservableProperty] public partial int? ForceCountdown { get; set; }

    // Behaviour
    [ObservableProperty] public partial bool Silent { get; set; }
    [ObservableProperty] public partial bool BlockExecution { get; set; }
    [ObservableProperty] public partial bool PromptToSave { get; set; }
    [ObservableProperty] public partial bool PersistPrompt { get; set; }
    [ObservableProperty] public partial bool ContinueOnProcessClosure { get; set; }
    [ObservableProperty] public partial bool MinimizeWindows { get; set; }
    [ObservableProperty] public partial bool AllowMinimize { get; set; }
    [ObservableProperty] public partial bool HideCloseButton { get; set; }
    [ObservableProperty] public partial bool NotTopMost { get; set; }
    [ObservableProperty] public partial bool AllowMove { get; set; }
    [ObservableProperty] public partial string WindowLocation { get; set; } = string.Empty;

    // Disk space
    [ObservableProperty] public partial bool CheckDiskSpace { get; set; }
    [ObservableProperty] public partial int? RequiredDiskSpaceMB { get; set; }

    /// <summary>
    /// The welcome dialog never appears: listed apps are closed without asking, and with no apps to close the install
    /// runs straight away.
    /// </summary>
    public static WelcomeOptions InstallDefaults()
    {
        var options = new WelcomeOptions { CheckDiskSpace = true, PersistPrompt = true };
        ExperiencePresets.Apply(options, ExperiencePresets.Default);
        return options;
    }

    /// <summary>Like the install: no dialog, and listed apps are closed without asking.</summary>
    public static WelcomeOptions MaintenanceDefaults()
    {
        var options = new WelcomeOptions();
        ExperiencePresets.Apply(options, ExperiencePresets.Default);
        return options;
    }
}

public partial class ProgressOptions : ObservableObject
{
    /// <summary>Off until someone turns it on. A saved project or template keeps its own choice.</summary>
    [ObservableProperty] public partial bool Enabled { get; set; }
    [ObservableProperty] public partial bool LiveProgress { get; set; }
    [ObservableProperty] public partial string StatusMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial string StatusMessageDetail { get; set; } = string.Empty;
    [ObservableProperty] public partial string WindowLocation { get; set; } = string.Empty;
    [ObservableProperty] public partial bool NotTopMost { get; set; }
    [ObservableProperty] public partial bool AllowMove { get; set; }
}

public partial class CompletionPromptOptions : ObservableObject
{
    [ObservableProperty] public partial bool Enabled { get; set; }
    [ObservableProperty] public partial string Message { get; set; } = "The installation completed successfully.";
    [ObservableProperty] public partial string ButtonText { get; set; } = "OK";
    [ObservableProperty] public partial bool NoWait { get; set; } = true;
}

public partial class RestartPromptOptions : ObservableObject
{
    [ObservableProperty] public partial bool Enabled { get; set; }
    // Blank uses the toolkit's own time. Saved even when blank, because leaving it out would bring these defaults back.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    [ObservableProperty] public partial int? CountdownSeconds { get; set; } = 600;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    [ObservableProperty] public partial int? CountdownNoHideSeconds { get; set; } = 60;
    [ObservableProperty] public partial bool NoCountdown { get; set; }
    [ObservableProperty] public partial bool SilentRestart { get; set; }
    [ObservableProperty] public partial int? SilentCountdownSeconds { get; set; }
    [ObservableProperty] public partial bool AllowCancel { get; set; }
    [ObservableProperty] public partial bool NoForceCloseApps { get; set; }
    [ObservableProperty] public partial bool PersistPrompt { get; set; }
    [ObservableProperty] public partial string ShutdownReasonText { get; set; } = string.Empty;
}

/// <summary>Optional overrides for standard dialog text in Strings\strings.psd1.</summary>
public partial class DialogWordingOptions : ObservableObject
{
    [ObservableProperty] public partial string WelcomeCloseMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial string WelcomeNoProcessesMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial string RestartMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial string BlockExecutionMessage { get; set; } = string.Empty;

    public bool HasAnyOverride =>
        !string.IsNullOrWhiteSpace(WelcomeCloseMessage)
        || !string.IsNullOrWhiteSpace(WelcomeNoProcessesMessage)
        || !string.IsNullOrWhiteSpace(RestartMessage)
        || !string.IsNullOrWhiteSpace(BlockExecutionMessage);
}
