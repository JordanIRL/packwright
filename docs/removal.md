[Packwright](../README.md) / Remove an app

# Remove an app with Intune Remediations

A removal remediation looks for **all matching versions** in the selected scope. The version in your package, upgrade rules and Sandbox test do not limit removal.

## Create the scripts

- **Without a package**, select **Start → Removal remediation** and choose **Choose installers…** (or drop an installer onto the tile). You can also choose **Create without an installer** and enter the matching details yourself. No toolkit is required.
- **In bulk from installers or a folder**, select **Start → Removal remediation** and choose **Choose a folder…** or **Choose installers…** (picking two or more), or open **Remediations** (from **Start** or the sidebar) and use **From folder…**, **Select installers…**, or drag and drop onto either page. Choose the removal scope, whether to include subfolders, and optional script signing. Packwright creates new remediations and updates existing ones in your Remediations folder while keeping their Intune publish history. Remediations built or exported from a project stay as they are, because the project has its own cleanup, processes and scope tags. Turn on **Replace remediations made from a project** to replace those too.
- **In a package**, open **Intune & detection → Removal remediation**. Every build writes the files to `Remediation`. Choose **Export scripts** to write them straight to your Remediations folder, or **Export to another folder…** to pick a destination.

Installers of the same app are combined into one remediation. Apps count as the same when they share a name and a publisher, or a name and an MSI product or upgrade code. A company's earlier name counts when Packwright knows it, as with Zoom and Citrix. Another company's app with the same name gets its own remediation and folder, such as `Notes (2)`, and never replaces the first one. A plug-in from another company that a package removes along with its app keeps its own publisher and doesn't make it a different app. Citrix Workspace can carry plug-ins from Zoom and Microsoft, for example.

## Check what will be removed

| Scope | Effect |
| --- | --- |
| **Every copy** (default for new projects) | Removes matching user and PC-wide installs, including Intune-managed copies. Avoid devices that still need the app. |
| **User profiles only** | Preserves PC-wide installs and provisioned MSIX package families. An Intune app installed as the signed-in user can still match. |

![Removal remediation showing the scope, process exclusions, matching rules and Export scripts button](images/intune-removal.png)

Review **What it looks for and removes**. Verify Installed apps names and publishers, MSI product or upgrade codes and MSIX identities. A single MSI product code can miss other releases. If Packwright cannot identify the app, add a matching rule and rebuild or export again.

Check **Processes during removal**. Enter comma-separated names in **Never close during removal** to exclude them from the script’s name and folder checks. The vendor’s uninstaller can still close them.

Leave **Trigger Intune check-in after verified removal** off unless a required assignment should reinstall the app. It can reset the app’s re-evaluation timers and restart the Intune Management Extension after checking for active work.

## Publish or upload manually

Check [Microsoft’s prerequisites and licensing](https://learn.microsoft.com/en-us/intune/device-management/tools/deploy-remediations#prerequisites). Test the matching rules on a pilot group before wider assignment.

1. Select **Publish to Intune** beside the exported scripts or under **Build & test → Publish → Publish removal remediation**. For a previous publication, the button can say **Update in Intune**. To create a new remediation manually, run `.\Publish-Remediation.ps1` in the scripts folder.
2. Sign in as an Intune administrator. The script uses `Microsoft.Graph.Authentication` 2.34.0 or later, which [Packwright finds or installs](deployment.md#publish-the-win32-app) when you publish from the app. It requests `DeviceManagementScripts.ReadWrite.All`, plus `DeviceManagementRBAC.Read.All` for scope tags.
3. Check the remediation ID and assignments. New remediations start unassigned. For manual upload, use `Detect.ps1` and `Remediate.ps1` as System in 64-bit PowerShell. The generated `README.txt` lists the settings and log paths.

**Updates keep existing assignments.** Packwright tracks the two scopes separately. Clear **Update the remediation published before** to publish a separate copy.

### Automatic updates

Packwright sends nothing to Intune until you select a publish button. When a build or export changes the scripts of a remediation you've published, the publish panel says that Intune still has the earlier ones.

To update published remediations without selecting the button each time, turn on **Automatic Intune updates** under **Settings → General** and accept the warning. It applies to every project, and assigned devices run the new scripts at their next check. To keep one project out, clear **Include it in automatic updates** on its publish panel. Win32 apps and first publishes always wait for you.

## Read the results

| `Detect.ps1` exit code | Meaning |
| --- | --- |
| `0` | Scan complete. No matches. |
| `1` | At least one match. Intune runs `Remediate.ps1`. |
| `2` | Scan incomplete with no confirmed match. Investigate the scan error. |

A per-user uninstaller needs the profile owner signed in. If the script reports it is waiting, run it again while that user is signed in. Windows can accept MSIX removal immediately and finish it at the next sign-in.

Open **Remediations** from **Start** or the sidebar for the latest scripts, bulk generation and publication status. You can't start a bulk run while a remediation is being published, or publish and delete while a bulk run is working. Packwright keeps a copy per app and scope in `Documents\Packwright\Remediations` by default. Change the folder under **Settings → General**.
