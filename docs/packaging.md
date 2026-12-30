[Packwright](../README.md) / Configure a package

# Configure a package

## Start with an installer or script

On **Start**, choose an installer, open a `.pwproj` or select **Import PSADT**. For an import, choose `Deploy-Application.ps1` (toolkit 3) or `Invoke-AppDeployToolkit.ps1` (toolkit 4). Review converted commands and any code Packwright kept as custom PowerShell.

![Start offers an installer, a saved project, a PSADT import or a standalone removal remediation](images/start.png)

Under **Settings → Toolkits**, download a release or import a `.zip`, `.7z` or extracted template folder. Choose **Make default** to change the toolkit for subsequent builds. Some steps and branding options require 4.2 or later.

## Check the installer

- **Overview** shows the app details used in Company Portal. Review the description and links suggested from the winget catalogue. Drop a PNG or JPG on the icon to replace it. **App details** lets you restore the installer’s icon or look up missing details.
- **Install as** defaults to System for most installers. Check per-user apps carefully. A signed-in user installation can conflict with an MSI step that specifies `ALLUSERS=1`.
- **Installer & files → Installer & switches** shows the evidence for EXE switches. Review any extra installer options. **Skip checks** keeps the current settings. **Read its help** runs the installer under your account, so use it only with a trusted file.
- **Package files** lists `Files` and `SupportFiles`. If a source moves, select it and choose **Locate file** or **Locate folder**. Pick the same name to preserve existing steps. Packwright then reconnects every other missing item that moved with it, such as when a folder, drive or share was renamed. A file with different installer details stays missing.

When opening an older project, **Read again** refreshes installer details you haven’t customised. Keep the installer and supporting files beside the project when sharing it. **Save as…** still references the original files.

### Check for a newer version

On **Overview**, select **Check for a newer version** to compare the package with the winget catalogue. If there is a later release, get its installer from the vendor and choose **Update installer…**. Packwright downloads nothing and never checks on its own. Pre-releases are left out, unless your installer is one. When the numbers don't settle which version is newer, as with `2.5.0-windows.1`, it says so.

Packwright only compares when it is sure which entry is the app: the catalogue has to list your installer's version, with the same file, product code, or publisher and name. Otherwise it says that it can't tell. The project remembers the entry for the next check, which doesn't make a build out of date.

## Edit the deployment

Open **Deployment** and select **Install**, **Uninstall** or **Repair**. Choose **Add step** in the phase where it should run. Select a step to edit it, set **When to run** or adjust **Failure handling & retries**. Use **Script** to review the generated PowerShell.

![The Install tab runs the Contoso MSI, then sets the Channel registry value to Stable](images/install-route.png)

- **Registry imports** — Choose **Add step → Import .reg…** and review each value. For HKCU in a System package, choose SYSTEM or every user. Imports overwrite values. Optional uninstall cleanup deletes the named values even if someone changes them later.
- **Firewall rules** — In a System package, search for `firewall`. Use a unique rule name and check the executable, profiles, ports and remote addresses. Use the same name on the uninstall route to remove the rule.
- **Custom PowerShell** — Use **Suggestions** for toolkit commands and parameters. Check warnings for Windows PowerShell 5.1 compatibility. An `exit` or `return` can end the whole deployment.

## Choose what users see

Under **User experience → Welcome & apps**, select **Review suggestions** and add only the processes that must close. Check **Install**, **Uninstall** and **Repair** separately. The default **Close without asking** can discard unsaved work. Choose **Allow deferrals** to give users time to save.

![Allow deferrals selected for Contoso Agent, with a preview of the welcome dialog](images/user-experience.png)

The progress window is off in a new package. Turn it on under **Progress & finish**, separately for **Install**, **Uninstall** and **Repair**. To start new packages with it on, save a template from a package that has it and choose that template on **Start**. Restart prompts are on the same tab. Use **Branding** for icons, colours and language, and **Messages** for dialog text.

## Set detection and requirements

Open **Intune & detection → Detection & requirements**. Choose the target architecture: x64, ARM64 or both. Choose both if the x64 app also works on ARM devices. Drivers and some security or VPN apps don't. Published packages require Windows 11 24H2 or later.

| Detection method | What to verify |
| --- | --- |
| MSI product code | **Also check the version** compares versions of that product code. A release with a different code needs another way to match. |
| Installed apps entry | Confirm the installed name, publisher and minimum version on a test device. |
| File or folder, registry | Check the actual path and 32-bit or 64-bit location. Installer-based suggestions can be guesses. |
| Custom script | For a positive match, write output and exit with `0`. |

![Detection requires the MSI product code and version 2.4.1 or later on x64 Windows 11 24H2 or later](images/detection.png)

After a full lifecycle test of an EXE installer, the results can offer the app's own registry entry for detection. They show its name in Installed apps, because the key can look like a component's. Citrix Workspace uses `CitrixOnlinePluginPackWeb`, for example. Entries of other components aren't offered.

Use **+** to combine MSI, file and registry rules. Every rule must match. Installed apps and custom script detection each work alone.

For a package-owned registry marker, choose **Registry**, enter a dedicated key such as `HKLM\Software\Contoso\Agent` and a value such as `InstalledVersion`, then select **Create this entry after installation**. Use HKCU for a per-user package. Keep the same rule across updates so uninstall can recognise and remove its own unchanged entry.

## Find a package again

Open **Packages** from **Start** or the side menu. It lists the projects directly inside your Projects folder, and any of the last 12 projects you opened or saved that are kept elsewhere. Each shows its latest build, test and publish as the project recorded them. Removal remediation projects are labelled.

![Five sample projects on Packages, showing which are published, tested, built, failed their test or not built](images/packages.png)

- Search by app, publisher or file name, and sort by date or name.
- **Not tested** shows packages whose latest build hasn't passed a Sandbox test, including failed ones. **Not published** shows projects whose latest build or remediation isn't in Intune.
- The list doesn't check whether settings or source files changed after the build. Open the project to see that.
- A project that can't be read is listed with the reason. Listing projects never changes them.

## Reuse your work

| Save | Reuse |
| --- | --- |
| **Package actions → Save as template…** (`.pwtemplate`) | Choose the template on **Start** before picking an installer. Its selected settings override your defaults for new packages. Manage templates in **Settings → Templates**. |
| **Save steps** beside a phase (`.pwsteps`) | Choose **Add step → Saved groups**. Review the commands and resolve missing files before adding the group. |
| **Save as snippet** in a PowerShell step (`.pwsnippet`) | Choose **Insert snippet** in the editor or **Add step → Snippets…** for a new step. |

Check exported steps and snippets for passwords and licence keys before sharing them.

[Next — update, test and publish](deployment.md)
