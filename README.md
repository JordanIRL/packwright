# Packwright

Packwright is a desktop app for building PSAppDeployToolkit packages. Drop in an installer, shape what happens before, during and after the install, and build a package that is checked, ready for Intune and easy to test. You don't need to have packaged an app before: each package has a guide to what's left to do, and settings start with recommended defaults.

![Every package on one board, by whether it's being set up, built, tested or published](docs/images/apps.png)

## What it does

**Guides you through each package.** The Apps board shows every package in the folders you keep them in, sorted by whether it's being set up, ready to build, built, tested or published. Each package's overview lists the steps from installer to Intune, marks what's done and what needs attention, and opens the page where the next step is done. Pages show the settings most packages need; turn on **Advanced settings** to see every toolkit option and the **Files** and **Repair** pages.

![A package's overview, with its stage and the next step](docs/images/overview.png)

**Starts from your installer.** Drop an MSI, EXE, MSIX or MSP. Packwright reads the product name, version and product code, recognises how the installer was built (Windows Installer, Inno Setup, NSIS, InstallShield, WiX bundles, Advanced Installer, Squirrel, InstallAware, Setup Factory, Wise, Qt Installer Framework, install4j, InstallAnywhere, InstallBuilder, Smart Install Maker, Actual Installer, Clickteam, Citrix's setup engine, IExpress and self-extracting archives) and fills in the silent switches, the uninstall steps and detection.

**Finds silent switches without installing anything.** The Installer page reads the switches from the installer and from what is already known about it, and shows where it looked and what each place said:

- **Installer type.** The marks the tool that built the installer leaves in the file, mapped to the switches that tool always accepts.
- **Packwright's list of known apps.** The switches of more than 35 widely deployed apps, such as Chrome, Teams, Microsoft 365 Apps, Adobe Acrobat Reader, Citrix Workspace, Git, Java and VLC.
- **Text inside the installer.** Usage messages many installers carry, such as `/silent` or `/quiet` with their explanation.
- **The winget community catalogue.** The switches winget uses for the app, read from its manifest in the microsoft/winget-pkgs repository, for the installer's own version when it's listed and matched by SHA-256 when it's the exact same file. Checked automatically when the page opens.
- **The installer's own help.** On Windows, one click starts the installer with `/?` for a few seconds, without administrator rights, reads the switches it lists and closes it.
- **Files packed inside the installer.** Bootstrappers that carry their payload in cabinets, as Citrix Workspace's does, are unpacked offline (MSZIP and LZX), and the usage text inside them is read for the silent switches.

Suggestions are ordered by how much their source can be trusted, and switches several sources agree on are shown once with each source. Windows Sandbox is an optional extra check: it installs the app in a throwaway copy of Windows with each set of switches until one works, then checks the uninstall and fills in the detection rule.

![Where Packwright looked for an installer's silent switches, with the help text the installer listed](docs/images/installer.png)

**Lists the options an installer takes, in plain words.** Besides its silent switches, an installer often takes choices such as which plug-ins to install. Packwright reads them from the files packed inside it, without running it: the usage text its setup program shows, the options its setup code checks (for example `/InstallMSTeamsPlugin=Y` and `InstallZoomPlugin=N` in Citrix Workspace's setup, which its help leaves out), and the settings of the MSI packages it carries, with their defaults. Each option is a list to pick from, such as "Microsoft Teams plug-in: Install (Y) or Don't install (N)", and whatever you pick is added to the install switches.

![Options read from the files packed inside an installer, each with a list to pick from](docs/images/installer-options.png)

**Imports the packages you already have.** Open an `Invoke-AppDeployToolkit.ps1` from toolkit 4 or a `Deploy-Application.ps1` from toolkit 3. Toolkit 3 functions are mapped to their 4.1 equivalents. Anything that can't be turned into a step is kept as PowerShell and marked for you to check.

**Shows the whole route.** Install, uninstall and repair each run in three phases: before, during and after. The toolkit's own dialogs sit on the route where they appear. Add steps from 45 kinds of action, including MSI and EXE installs, patches, MSIX, files, folders, permissions, registry values for the machine and for every user, shortcuts, services, environment variables, Active Setup, INI files, Edge extensions, dialogs and restarts. Reorder steps, run them only when an app, file, folder, registry key or process is present, or write your own PowerShell.

![The install route, with the steps that run before, during and after the install](docs/images/install-route.png)

**Draws the deployment as a flowchart.** Switch any install, uninstall or repair to its flowchart to see what happens on a device from start to finish: the questions the toolkit asks, the dialogs people see, every step in order, and each way it can end, such as being put off for later or stopping with an error, with its exit code.

![The install as a flowchart, with the defer and error branches](docs/images/flowchart.png)

**Designs what people see.** Pick how much people see: install quietly, ask people to close the app, let people put it off, or always ask first. With advanced settings, choose exactly when the welcome dialog appears, how many times and until when people can defer, countdowns, the progress message, the completion message and restart prompts. A preview shows the dialog as people will see it.

![Apps to close, deferrals and a preview of the welcome dialog](docs/images/user-experience.png)

**Detects the app properly.** Pick how Intune finds the app: by its MSI product code, by its name in Installed apps, or by a file or folder. Packwright fills in the details from the installer, an MSI packed inside it, the winget catalogue or what the Sandbox check saw, and shows where they came from. Pick another way and the rule is replaced and filled in again. When you change the app's name, version or publisher, the details filled in from them follow. With advanced settings, combine rules, use registry rules or write a detection script. Each rule is checked before you build. Set the architecture and minimum Windows release the app needs.

![Detection by the app's name in Installed apps, filled in from the installer](docs/images/detection.png)

**Create a custom registry entry.** Registry rules are read-only by default. If the installer already writes the value you want to check, leave the rule that way. To have the package create its own entry, open **Detection**, turn on **Advanced settings** and choose **Registry**.

1. Use a dedicated key such as `HKLM\Software\Contoso\Agent` for a System installation. For a signed-in user installation, use `HKCU\Software\Contoso\Agent`.
2. For example, enter `InstalledVersion` as the value name, select **Version comparison**, choose **Greater than or equal to** and enter `2.4.1`. For a key-only check, choose **Key or value exists** and leave the name blank.
3. Select **Create this entry after installation**, then rebuild and install the package. The entry appears on the device where the package runs. Use **Registry Editor path** to copy the location, including the 32-bit view when selected. In Windows Sandbox, check inside the sandbox before uninstalling.

The package records ownership in a separate `Packwright.<id>` value. It refuses to overwrite an existing entry it doesn't own. Uninstall removes its own unchanged entry and deletes a key it created only if the key is empty. Keep the same rule when updating the package version so upgrades retain that ownership.

**Gets Intune settings right.** Set the install experience, restart behaviour, return codes, maximum run time and icon. Each build writes an `.intunewin` file, an app definition and a publish script.

**Checks before it builds.** Every toolkit call is checked against the real commands and parameters of the toolkit version you build with, and the generated script is parsed as PowerShell. Problems link straight to the step or setting that needs fixing.

**Builds and tests.** Builds the package from the toolkit template, writes the `.intunewin` file, and creates Windows Sandbox tests. The full lifecycle test installs, installs again over itself, repairs and uninstalls, and checks each exit code, the run time against Intune's limit, errors in the toolkit log, whether Intune's detection rule finds the app, the app's entry in Installed apps, shortcuts, pending restarts and anything the uninstall leaves behind. Results appear on **Build & test** as the test runs, and each package remembers when it was built, tested and published.

![Results of a full lifecycle test in Windows Sandbox](docs/images/test-results.png)

**Knows when to rebuild.** Packwright records SHA-256 hashes of the installer, package folders and branding images as it builds. It watches for changes in file names, sizes and write times, then checks the contents again before you run a test, copy the publish command or mark the package as published. Replacing an installer at the same path triggers a rebuild warning even if its size and timestamp are unchanged. Rebuild older projects once to enable these checks.

Each build has its own ID. You can still read previous Sandbox reports on **Build & test**, but only a report for the current build moves the package to **Tested**. Packwright also checks the Intune app definition and archive metadata before offering the publish command. If you skip creating the `.intunewin` file, any older archive stays in the folder and the publish controls stay disabled.

**Sorts what the uninstall leaves behind.** The test lists what is still there after the uninstall, on the PC and in the user's profile, and Packwright sorts it by cause: what the app itself left behind, other apps its installer added that its uninstall doesn't remove, shared runtimes such as .NET or Visual C++ that stay on purpose, and changes Windows, Microsoft Edge, the toolkit or the test made, which are set aside. One click adds the fix to Post-Uninstall: a **Clean up leftovers** step that deletes the app's folders, files, registry keys, services and scheduled tasks, on the PC and in every user's profile, and an uninstall step for each app left installed. A vendor folder or key other apps may share, such as `Program Files\Citrix`, is only deleted once it's empty, and anything already gone is skipped.

![What a full lifecycle test found after the uninstall, sorted by cause, with the fixes](docs/images/leftovers.png)

**Gets Windows Sandbox ready before each test.** On current Windows 11 builds, Smart App Control's check makes every Windows Installer package wait several minutes in Windows Sandbox while nothing happens ([microsoft/Windows-Sandbox#68](https://github.com/microsoft/Windows-Sandbox/issues/68)). Each Sandbox run turns that check off inside the sandbox, turns on Windows Installer logging, and installs and removes a small test package first. If the test package doesn't install, the run stops and says the problem is the sandbox rather than the package. While a run goes, Packwright shows what's running and the last line written to the installer's log; afterwards the logs every installer wrote, Windows Installer's events and a transcript of the run are in the results' `Logs` folder. Nothing outside the sandbox is changed.

![The Sandbox check while it runs: the test package installed, what's running now and the last line of the installer's log](docs/images/sandbox-check.png)

**Reads the logs.** Opens toolkit logs in CMTrace or legacy format and Intune Management Extension logs. Filter by severity, source or text, jump between problems, follow a log as it's written, and see the exit code and what it means.

![A toolkit log with errors and warnings highlighted](docs/images/logs-dark.png)

## Requirements

| To | You need |
| --- | --- |
| Create and build packages | Windows 10 or 11, or macOS |
| Test in Windows Sandbox | Windows 10 or 11 Pro, Enterprise or Education with Windows Sandbox turned on |
| Run a package on this computer | Windows. The package starts with administrator rights after you approve the prompt. |
| Publish to Intune | The [IntuneWin32App](https://github.com/MSEndpointMgr/IntuneWin32App) PowerShell module and an Entra ID app registration with the `DeviceManagementApps.ReadWrite.All` delegated permission |
| Build from source | The [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) |

Packwright builds with PSAppDeployToolkit 4.1. The first build downloads the latest release from the toolkit's GitHub releases when you select **Download the toolkit** on **Build & test**. To add other versions, open **Settings**: download one, or add the `PSAppDeployToolkit_Template_v4.zip` release file or an extracted template folder.

## Getting started

1. On **Start**, choose or drop your installer. The package opens on its **Overview**. Select **Save project** to create a `.pwproj` file.
2. Follow the checklist on **Overview**. Problems that block a build come first. Open a problem to jump to the affected file, step or detection rule. Use **Next** at the bottom of each page to move to the following one.
3. Before your first build, open **Settings** and add PSAppDeployToolkit from GitHub, a ZIP file or a folder. You can also use the **Open Settings** shortcut on **Start**.
4. On **Build & test**, select **Download the toolkit** the first time, then **Build package**, and run the full lifecycle test in Windows Sandbox.
5. Publish to Intune with the publish script, then select **Mark as published**.

Packwright stores paths to files, folders and branding images inside the project folder as relative paths. Move the whole folder to share those files with the project. **Save as…** on **Overview** creates a project that still points to the original files. It doesn't copy them.

If a source moves, open **Files**, select the missing item and choose **Locate file** or **Locate folder**. Pick the original item under the same name to keep its destination and deployment steps. If you already moved it back, use the refresh button to check again.

## What a build contains

| Folder | Contents |
| --- | --- |
| `Package` | The toolkit with your `Invoke-AppDeployToolkit.ps1`, your files in `Files` and `SupportFiles`, and your toolkit settings. Run `Invoke-AppDeployToolkit.exe` to deploy. |
| `Intune` | The `.intunewin` file, the detection script, `IntuneApp.json`, `Publish-IntuneApp.ps1` and a summary of the app's Intune settings. |
| `Sandbox` | `Test-Lifecycle.wsb`, `Test-InstallUninstall.wsb`, `Test-Install.wsb`, `Test-Interactive.wsb`, the scripts they run, the detection test and the small package that checks the sandbox can install apps. Each test writes its results and logs to `Sandbox\Results`. |

To publish, run the script from the `Intune` folder:

```powershell
.\Publish-IntuneApp.ps1 -TenantId contoso.onmicrosoft.com -ClientId <app registration id>
```

## Building from source

```shell
git clone https://github.com/JordanIRL/packwright.git
cd packwright
dotnet build
dotnet test
dotnet run --project src/Packwright.App
```

To create a build that runs without .NET installed:

```shell
dotnet publish src/Packwright.App -c Release -r win-x64 -o publish/win-x64
dotnet publish src/Packwright.App -c Release -r osx-arm64 -o publish/osx-arm64
```

Use `win-arm64` or `osx-x64` for those platforms. Each build is the single Packwright program with its licences beside it.

## Project layout

| Folder | Contents |
| --- | --- |
| `src/Packwright.Core` | Project model, installer analysis, script generation, import, validation, packaging and log reading |
| `src/Packwright.App` | The desktop app, built with Avalonia |
| `tests/Packwright.Core.Tests` | Tests that run against real toolkit files and test installers |
| `tools/Packwright.Screenshots` | Renders every screen in the light and dark themes |
| `tools/SandboxCheck` | Source of the small package that checks Windows Sandbox can install apps |

To render the screens:

```shell
dotnet build tools/Packwright.Screenshots
dotnet tools/Packwright.Screenshots/bin/Debug/net10.0/Packwright.Screenshots.dll tests/Packwright.Core.Tests/Fixtures screenshots Light
```

## Third-party software

Packwright uses IBM Plex, Lucide icons, Avalonia and other open-source components. Packages it builds contain PSAppDeployToolkit, licensed under the GNU Lesser General Public License 3.0. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Packwright isn't made by, or affiliated with, the PSAppDeployToolkit team.
