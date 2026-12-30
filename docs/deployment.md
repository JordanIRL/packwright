[Packwright](../README.md) / Update, test and publish

# Update, test and publish

For a new package, [check the build settings](#check-the-build-settings) first. For an update, keep the previous build so you can test the upgrade.

## Replace an installer

1. Open the saved `.pwproj`. [**Check for a newer version**](packaging.md#check-for-a-newer-version) says whether the winget catalogue has one. On **Overview**, select **Update installer…** and choose the same installer type. The original file can be missing.
2. Compare paths, versions and MSI product codes. Review any warnings about old references, especially in custom scripts. Existing switches and prompts carry over.
3. Leave **Keep 2.3.0 and save 2.4.1 as a new project** ticked to keep both versions. **Apply update** then saves the new version as its own project, in your Projects folder or beside the earlier one. It builds to the default output folder, and the earlier project and package stay as they are. The upgrade test already has the earlier package selected. Clear the box to change the open project instead. Saving then replaces the earlier version, and the next build replaces its package.
4. Under **Deployment → Upgrade**, decide what happens on the device. By default the installer handles older and newer versions.

Use **Uninstall older versions first** only when needed. A failed install can leave the device without the app. **Apps this one replaces** targets other products. If you choose **Leave it and finish** for newer versions, make sure detection accepts them. An MSI product code can change across releases.

![Upgrade warns that keeping a newer version may conflict with MSI product code detection](images/upgrade.png)

## Check the build settings

- On **Intune & detection → [Company Portal & runtime](images/company-portal.png)**, review the listing, install account, time limit, restart behaviour, return codes and scope tags.
- For optional signing, open **Build & test → Script signing**, enable **Sign the scripts** and select a code-signing certificate with its private key. Review the file list and timestamp service. The project saves the thumbprint. Sandbox does not verify publisher trust on your devices.
- Select **Save and build**. New projects save to `Documents\Packwright\Projects` and build into `Documents\Packwright\Outputs\<Project>` by default; change or clear those folders under **Settings → General** to choose a location each time or keep `Output\<Project>` beside each `.pwproj`. For a saved project the button can say **Build package** or **Rebuild package**. Rebuild after changing source files or signing settings.

| Output folder | What to use |
| --- | --- |
| `Package` | `Invoke-AppDeployToolkit.exe`, deployment script, toolkit and source files |
| `Intune` | `.intunewin`, `IntuneApp.json`, publishing script, `README.txt` and any detection script or icon |
| `Sandbox` | Test launchers, scripts, reports and logs |
| `Remediation` | [Removal scripts](removal.md), separate publishing script and `README.txt` |

## Test in Windows Sandbox

[Enable Windows Sandbox](https://learn.microsoft.com/en-us/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-install). In **Build & test → Sandbox test**, choose a scenario and select **Run the test**.

| Scenario | What it checks |
| --- | --- |
| **Full lifecycle** | Install, reinstall, repair if configured, uninstall, detection and leftovers |
| **Install as people see it** | Welcome, progress and restart prompts during an interactive install |
| **[Upgrade from a previous version](images/upgrade-test.png)** | Use **Choose previous package…** to select the earlier build’s output folder. The test installs both versions in sequence and reports the upgrade separately. |

![A built package with Full lifecycle selected and Run the test available](images/sandbox-test.png)

The test runs the installer with networking enabled. Inside Sandbox, preparation attempts to disable Smart App Control checks and Defender real-time monitoring, then installs and removes a small [check MSI](../tools/SandboxCheck/README.md). Use trusted installers.

Read the report and logs in `Sandbox\Results`. A full lifecycle test can add leftovers to **Clean up leftovers** in the uninstall steps. If the install added a plug-in that keeps files in those folders, the uninstall removes the plug-in first. Sandbox closes by itself once the results are saved. After **Install as people see it**, answer the restart prompt first if there is one. If Packwright rebuilds with new cleanup steps, test that build again. An upgrade test alone does not mark a build **Tested**.

## Publish the Win32 app

Publishing requires an Intune administrator sign-in. Packwright signs in with the **Microsoft.Graph.Authentication** module, 2.34.0 or later. It uses the copy you have for Windows PowerShell or PowerShell 7. Without one, the first publish installs it for your account from the PowerShell Gallery, with no administrator rights. The app script requests `DeviceManagementApps.ReadWrite.All`. With scope tags it also requests `DeviceManagementRBAC.Read.All`.

1. Open **Build & test → Publish**. Use **Publish Win32 app** on the left. The other panel publishes a removal remediation.
2. If this project published an earlier build, **Supersede it** is on by default. Avoid **Uninstall it first** if the package already removes older versions. **Copy its assignments** can start deployment to the previous groups immediately.
3. Select **Publish to Intune** and sign in through the PowerShell window. Each upload creates a **new app**, unassigned unless you copied assignments. Check the tenant, app ID, warnings, detection and assignments in Intune.

![Separate publishing controls for the Win32 app on the left and removal scripts on the right](images/publish.png)

If your tenant protects apps or scripts with [Multi Admin Approval](https://learn.microsoft.com/intune/fundamentals/role-based-access-control/multi-admin-approval), publishing stops and says so, because Packwright can't request the approval. Add the app or the scripts in the Intune admin center with the files in the `Intune` or `Remediation` folder, where you can enter a reason for the approver.

To publish manually, run `Install-Module Microsoft.Graph.Authentication -Scope CurrentUser` once in the PowerShell you use, then `.\Publish-IntuneApp.ps1` in the `Intune` folder. For supersedence, copy the command from **Publish** to include the selected options. Reopen the tab before rebuilding so Packwright can record the result.
