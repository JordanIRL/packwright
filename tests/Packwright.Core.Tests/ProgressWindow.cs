using Packwright.Core.Models;

namespace Packwright.Core.Tests;

internal static class ProgressWindow
{
    /// <summary>Turns on the progress window for install, uninstall and repair. A new package leaves it off.</summary>
    public static PackageProject WithProgressWindow(this PackageProject project)
    {
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            project.Experience.GetProgress(type).Enabled = true;
        }

        return project;
    }
}
