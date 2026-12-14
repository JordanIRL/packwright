using Packwright.Core.Catalog;
using Packwright.Core.Models;

namespace Packwright.Core.Workflow;

public enum FlowNodeKind
{
    /// <summary>What starts the deployment.</summary>
    Start,

    /// <summary>A question the toolkit answers on the device.</summary>
    Decision,

    /// <summary>A window people see.</summary>
    Dialog,

    /// <summary>Something the toolkit does by itself.</summary>
    Toolkit,

    /// <summary>The start of a phase: before, during or after.</summary>
    Phase,

    /// <summary>One of the package's steps.</summary>
    Step,

    /// <summary>How the deployment ends.</summary>
    End,
}

/// <summary>A node of the deployment flowchart. A node can have a branch that leaves the main path.</summary>
public sealed class FlowNode
{
    public FlowNodeKind Kind { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public Phase? Phase { get; init; }

    /// <summary>The step only runs when its condition is true.</summary>
    public string Condition { get; init; } = string.Empty;

    public bool Disabled { get; init; }

    /// <summary>Label on the branch, for example "Defer".</summary>
    public string BranchLabel { get; init; } = string.Empty;

    /// <summary>Where the branch goes. Null when the branch rejoins the main path.</summary>
    public FlowNode? Branch { get; init; }

    /// <summary>success, warning or error, for end nodes.</summary>
    public string Tone { get; init; } = string.Empty;

    public bool HasBranch => BranchLabel.Length > 0;
}

/// <summary>Builds a flowchart of what a deployment does on a device, from start to exit code.</summary>
public static class DeploymentFlowchart
{
    public static IReadOnlyList<FlowNode> Build(PackageProject project, DeploymentType type)
    {
        var nodes = new List<FlowNode>();
        var ux = project.Experience;
        var verb = type switch { DeploymentType.Install => "install", DeploymentType.Uninstall => "uninstall", _ => "repair" };
        var asUser = string.Equals(project.Intune.InstallExperience, "user", StringComparison.OrdinalIgnoreCase);

        nodes.Add(new FlowNode
        {
            Kind = FlowNodeKind.Start,
            Title = type switch
            {
                DeploymentType.Install => "Intune starts the install",
                DeploymentType.Uninstall => "Intune starts the uninstall",
                _ => "The repair is started",
            },
            Detail = type == DeploymentType.Repair
                ? "Run Invoke-AppDeployToolkit.exe -DeploymentType Repair, for example from a remediation or by support staff."
                : $"Runs Invoke-AppDeployToolkit.exe -DeploymentType {type} as {(asUser ? "the signed-in user" : "System")}.",
        });

        var apps = ux.ProcessesToClose.Select(p => string.IsNullOrWhiteSpace(p.Description) ? p.Name : p.Description).ToList();
        var appList = apps.Count == 0 ? string.Empty : Join(apps);
        var welcome = ux.GetWelcome(type);

        if (apps.Count > 0 && (welcome.Silent || welcome.Mode == WelcomeMode.Never))
        {
            nodes.Add(new FlowNode
            {
                Kind = FlowNodeKind.Toolkit,
                Title = welcome.Mode == WelcomeMode.Never ? "Apps aren't checked" : $"Closes {appList}",
                Detail = welcome.Mode == WelcomeMode.Never ? $"The welcome dialog is off, so {appList} may still be open during the {verb}." : "Without asking. Unsaved work in those apps is lost.",
            });
        }
        else if (welcome.Mode != WelcomeMode.Never)
        {
            if (welcome.Mode == WelcomeMode.WhenAppsToClose)
            {
                if (apps.Count == 0)
                {
                    nodes.Add(new FlowNode
                    {
                        Kind = FlowNodeKind.Toolkit,
                        Title = "No welcome dialog",
                        Detail = "The dialog only appears when an app needs closing, and none are listed.",
                    });
                }
                else
                {
                    nodes.Add(new FlowNode
                    {
                        Kind = FlowNodeKind.Decision,
                        Title = $"Is {Join(apps, "or")} open?",
                        BranchLabel = "No",
                        Detail = "If not, the dialog is skipped and the " + verb + " starts straight away.",
                    });
                }
            }

            if (welcome.Mode == WelcomeMode.Always || apps.Count > 0)
            {
                var parts = new List<string>();
                parts.Add(apps.Count > 0 ? $"Asks people to save their work and close {appList}." : $"Asks people to start the {verb}.");
                if (welcome.CloseProcessesCountdown is > 0)
                {
                    parts.Add(welcome.AllowDefer
                        ? $"Once deferrals run out, apps close after a {Duration(welcome.CloseProcessesCountdown.Value)} countdown."
                        : $"Apps close after a {Duration(welcome.CloseProcessesCountdown.Value)} countdown.");
                }

                if (welcome.CheckDiskSpace)
                {
                    parts.Add("Checks there's enough free disk space.");
                }

                var deferrals = welcome.AllowDefer
                    ? welcome.DeferTimes is > 0 ? $"Defer, up to {welcome.DeferTimes} times" : "Defer"
                    : string.Empty;
                if (welcome.AllowDefer && welcome.DeferDeadline is { } deadline)
                {
                    deferrals += $", until {deadline:d MMM yyyy}";
                }

                nodes.Add(new FlowNode
                {
                    Kind = FlowNodeKind.Dialog,
                    Title = "Welcome dialog",
                    Detail = string.Join(' ', parts),
                    BranchLabel = deferrals,
                    Branch = welcome.AllowDefer
                        ? new FlowNode
                        {
                            Kind = FlowNodeKind.End,
                            Title = "Put off for later",
                            Detail = "Exit code 1602. Intune tries again at its next check.",
                            Tone = "warning",
                        }
                        : null,
                });
            }
        }

        var progress = ux.GetProgress(type);
        if (progress.Enabled)
        {
            nodes.Add(new FlowNode
            {
                Kind = FlowNodeKind.Dialog,
                Title = "Progress window",
                Detail = string.IsNullOrWhiteSpace(progress.StatusMessage) ? "Shows the toolkit's standard message while the steps run." : progress.StatusMessage,
            });
        }

        var flow = project.GetFlow(type);
        var markers = RegistryTarget.Markers(project, type).ToList();
        var anyStep = false;
        foreach (var phase in Enum.GetValues<Phase>())
        {
            var steps = flow.Get(phase);
            var hasMarkers = phase == Phase.Post && markers.Count > 0;
            if (steps.Count == 0 && phase != Phase.Main && !hasMarkers)
            {
                continue;
            }

            nodes.Add(new FlowNode
            {
                Kind = FlowNodeKind.Phase,
                Phase = phase,
                Title = phase switch
                {
                    Phase.Pre => $"Before {verb}",
                    Phase.Main => type switch { DeploymentType.Install => "Install", DeploymentType.Uninstall => "Uninstall", _ => "Repair" },
                    _ => $"After {verb}",
                },
                Detail = steps.Count == 0 && !hasMarkers ? "No steps yet." : string.Empty,
            });

            foreach (var step in steps)
            {
                anyStep = true;
                var definition = StepCatalog.Find(step.Type);
                nodes.Add(new FlowNode
                {
                    Kind = FlowNodeKind.Step,
                    Phase = phase,
                    Title = definition?.GetSummary(step) ?? step.Type,
                    Detail = step.ContinueOnError ? "Carries on if this step fails." : definition?.Title ?? string.Empty,
                    Condition = step.Condition.Describe(),
                    Disabled = !step.Enabled,
                });
            }

            if (hasMarkers)
            {
                foreach (var rule in markers)
                {
                    anyStep = true;
                    nodes.Add(new FlowNode
                    {
                        Kind = FlowNodeKind.Toolkit,
                        Phase = phase,
                        Title = type == DeploymentType.Install ? "Create detection entry" : "Remove detection entry",
                        Detail = RegistryTarget.Describe(rule),
                    });
                }
            }
        }

        if (anyStep)
        {
            nodes.Add(new FlowNode
            {
                Kind = FlowNodeKind.Decision,
                Title = "Did every step succeed?",
                Detail = "Steps marked to carry on don't stop the deployment.",
                BranchLabel = "No",
                Branch = new FlowNode
                {
                    Kind = FlowNodeKind.End,
                    Title = "Stops with an error",
                    Detail = "Exit code from the failed step, or 60001 for a script error. Intune reports the " + verb + " as failed.",
                    Tone = "error",
                },
            });
        }

        if (type == DeploymentType.Install && ux.CompletionPrompt.Enabled && !string.IsNullOrWhiteSpace(ux.CompletionPrompt.Message))
        {
            nodes.Add(new FlowNode
            {
                Kind = FlowNodeKind.Dialog,
                Title = "Completion message",
                Detail = ux.CompletionPrompt.Message,
            });
        }

        var restart = type == DeploymentType.Install && ux.RestartPrompt.Enabled;
        if (restart)
        {
            var r = ux.RestartPrompt;
            nodes.Add(new FlowNode
            {
                Kind = FlowNodeKind.Dialog,
                Title = r.SilentRestart ? "Restarts the device" : "Restart prompt",
                Detail = r.SilentRestart
                    ? "Restarts without asking."
                    : r.NoCountdown || r.CountdownSeconds is null or 0
                        ? "Asks people to restart now or later."
                        : $"Asks people to restart, and restarts after {Duration(r.CountdownSeconds.Value)}.",
            });
        }

        nodes.Add(new FlowNode
        {
            Kind = FlowNodeKind.End,
            Title = type switch
            {
                DeploymentType.Install => "Installed",
                DeploymentType.Uninstall => "Uninstalled",
                _ => "Repaired",
            },
            Detail = type == DeploymentType.Repair
                ? "Exit code 0."
                : $"Exit code 0{(restart ? ", or 3010 when a restart is needed" : string.Empty)}. Intune then runs detection to confirm the app is {(type == DeploymentType.Install ? "there" : "gone")}.",
            Tone = "success",
        });

        return nodes;
    }

    private static string Join(IReadOnlyList<string> items, string conjunction = "and") => items.Count switch
    {
        1 => items[0],
        2 => $"{items[0]} {conjunction} {items[1]}",
        _ => string.Join(", ", items.Take(items.Count - 1)) + $" {conjunction} " + items[^1],
    };

    private static string Duration(int seconds) => seconds switch
    {
        < 60 => $"{seconds}-second",
        _ when seconds % 3600 == 0 => $"{seconds / 3600}-hour",
        _ => $"{seconds / 60}-minute",
    };
}
