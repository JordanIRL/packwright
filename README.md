# Packwright

Packwright is a desktop app for building PSAppDeployToolkit packages. Drop in an installer, shape what happens before, during and after the install, and build a package that is checked, ready for Intune and easy to test.

![The install route, with the steps that run before, during and after the install](docs/images/install-route.png)

## What it does

**Starts from your installer.** Drop an MSI, EXE, MSIX or MSP. Packwright reads the product name, version and product code, recognises how the installer was built (Windows Installer, Inno Setup, NSIS, InstallShield, WiX bundles, Advanced Installer, Squirrel, InstallAware, Setup Factory, Wise and self-extracting archives) and fills in the silent switches, the uninstall steps and detection.

**Imports the packages you already have.** Open an `Invoke-AppDeployToolkit.ps1` from toolkit 4 or a `Deploy-Application.ps1` from toolkit 3. Toolkit 3 functions are mapped to their 4.1 equivalents. Anything that can't be turned into a step is kept as PowerShell and marked for you to check.

**Shows the whole route.** Install, uninstall and repair each run in three phases: before, during and after. The toolkit's own dialogs sit on the route where they appear. Add steps from 45 kinds of action, including MSI and EXE installs, patches, MSIX, files, folders, permissions, registry values for the machine and for every user, shortcuts, services, environment variables, Active Setup, INI files, Edge extensions, dialogs and restarts. Reorder steps, run them only when an app, file, folder, registry key or process is present, or write your own PowerShell.

**Designs what people see.** Choose the apps to close, when the welcome dialog appears, how many times and until when people can defer, countdowns, the progress message, the completion message and restart prompts. A preview shows the dialog as people will see it.

![Apps to close, deferrals and a preview of the welcome dialog](docs/images/user-experience.png)

**Detects the app properly.** Use MSI product code, file, folder or registry rules, look the app up by its name in Installed apps, or write a detection script. Rules from your installer are filled in for you, and each rule is checked before you build. Set the architecture and minimum Windows release the app needs.

**Gets Intune settings right.** Set the install experience, restart behaviour, return codes, maximum run time and icon. Each build writes an `.intunewin` file, an app definition and a publish script.

**Checks before it builds.** Every toolkit call is checked against the real commands and parameters of the toolkit version you build with, and the generated script is parsed as PowerShell. Problems link straight to the step or setting that needs fixing.

**Builds and tests.** Builds the package from the toolkit template, writes the `.intunewin` file, and creates Windows Sandbox configurations to test an install, an install followed by an uninstall, or an interactive session.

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

Packwright builds with PSAppDeployToolkit 4.1. Add a toolkit version from **Settings**: download it from the toolkit's GitHub releases, or add the `PSAppDeployToolkit_Template_v4.zip` release file or an extracted template folder.

## Getting started

1. Open **Settings** and select **Download from GitHub** to add the latest toolkit.
2. On **Start**, choose or drop your installer.
3. Check **Install**, **Uninstall** and **Repair**. Select a step to change it, or select **Add step**.
4. Set the apps to close, deferrals and messages on **User experience**.
5. Check the rules on **Detection** and the settings on **Intune**.
6. On **Build & test**, select **Build package**.
7. Test the package in Windows Sandbox, then open its log from **Logs**.

Save your work as a `.pwproj` project file. Files inside the project's folder are saved with relative paths, so the folder can be moved or shared.

## What a build contains

| Folder | Contents |
| --- | --- |
| `Package` | The toolkit with your `Invoke-AppDeployToolkit.ps1`, your files in `Files` and `SupportFiles`, and your toolkit settings. Run `Invoke-AppDeployToolkit.exe` to deploy. |
| `Intune` | The `.intunewin` file, the detection script, `IntuneApp.json`, `Publish-IntuneApp.ps1` and a summary of the app's Intune settings. |
| `Sandbox` | `Test-Install.wsb`, `Test-InstallUninstall.wsb`, `Test-Interactive.wsb` and the script they run. Logs are written back to `Sandbox\Logs`. |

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

To create a self-contained build:

```shell
dotnet publish src/Packwright.App -c Release -r win-x64 --self-contained -o publish/win-x64
dotnet publish src/Packwright.App -c Release -r osx-arm64 --self-contained -o publish/osx-arm64
```

Use `win-arm64` or `osx-x64` for those platforms.

## Project layout

| Folder | Contents |
| --- | --- |
| `src/Packwright.Core` | Project model, installer analysis, script generation, import, validation, packaging and log reading |
| `src/Packwright.App` | The desktop app, built with Avalonia |
| `tests/Packwright.Core.Tests` | Tests that run against real toolkit files and test installers |
| `tools/Packwright.Screenshots` | Renders every screen in the light and dark themes |

To render the screens:

```shell
dotnet build tools/Packwright.Screenshots
dotnet tools/Packwright.Screenshots/bin/Debug/net10.0/Packwright.Screenshots.dll tests/Packwright.Core.Tests/Fixtures screenshots Light
```

## Third-party software

Packwright uses IBM Plex, Lucide icons, Avalonia and other open-source components. Packages it builds contain PSAppDeployToolkit, licensed under the GNU Lesser General Public License 3.0. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Packwright isn't made by, or affiliated with, the PSAppDeployToolkit team.
