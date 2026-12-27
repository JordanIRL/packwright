# Packwright

Turn an MSI, EXE, MSIX or MSP into a [PSAppDeployToolkit](https://psappdeploytoolkit.com/) package and a Microsoft Intune `.intunewin` file. You can also import a toolkit 3 or 4 deployment, update an existing package or [create removal scripts](docs/removal.md) on their own.

## Download

Packwright runs on x64 Windows 10 or 11 and includes the .NET runtime. Packages published to Intune target Windows 11 24H2 or later on x64 or ARM64 devices.

### Microsoft Store

<a href="https://apps.microsoft.com/detail/9nw5hvz2jh7k"><img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200" alt="Get Packwright from the Microsoft Store"></a>

The Store offers a **stable release signed by Microsoft**. It may be older than the latest GitHub build.

### GitHub

[Download **Packwright-win-x64.zip**](https://github.com/JordanIRL/packwright/releases/latest/download/Packwright-win-x64.zip) for the **latest portable build**. Extract the ZIP and run `Packwright.exe`. The GitHub executable is unsigned.

The [latest release](https://github.com/JordanIRL/packwright/releases/latest) tracks successful builds of `main`. Verify the ZIP’s build provenance with `gh attestation verify Packwright-win-x64.zip -R JordanIRL/packwright`.

## Build your first package

1. On **Start**, select **Download toolkit** if prompted, or **Use a local copy** to import a PSAppDeployToolkit 4 template.
2. Drop an installer onto **Start**. On **Overview**, check the publisher, app name, version and **Install as** account.
3. Review silent switches under **Installer & files**, the install and uninstall steps under **Deployment**, and the detection rule under **Intune & detection**.
4. Resolve any errors, then select **Save and build**. Saving `Agent.pwproj` puts the archive in `Output\Agent\Intune\` beside the project by default.
5. With Windows Sandbox enabled, open **Build & test → Sandbox test**, choose **Full lifecycle** and select **Run the test**. Review detection and uninstall results before [publishing to Intune](docs/deployment.md#publish-the-win32-app).

![Contoso Agent ready to build on Overview, with editable app details and the Save and build button](docs/images/overview.png)

## Guides

| Task | Where to start |
| --- | --- |
| [Configure a package](docs/packaging.md) | Import scripts, add files and steps, set prompts, choose detection and reuse templates. |
| [Update, test and publish](docs/deployment.md) | Replace an installer, test upgrades, sign scripts and publish a Win32 app to Intune. |
| [Remove an app](docs/removal.md) | Choose which copies to remove, export a remediation and interpret the results. |

## Build from source

On x64 Windows with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), run these commands from the repository root.

```powershell
dotnet build
dotnet test -c Release
dotnet run --project src/Packwright.WinUI
```

For a portable build, run `dotnet publish src/Packwright.WinUI -c Release -p:Platform=x64 -r win-x64 -o publish/win-x64`.

## Licence and privacy

[MIT with the Commons Clause](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md) · [Privacy](PRIVACY.md)

Packwright is independent of the PSAppDeployToolkit team.
