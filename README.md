<h1 align="center">
  <img src="docs/images/packwright.svg" alt="Packwright — Windows app packaging for Intune" width="100%">
</h1>

<p align="center">
  <a href="https://github.com/JordanIRL/packwright/actions/workflows/build.yml"><img src="https://github.com/JordanIRL/packwright/actions/workflows/build.yml/badge.svg?branch=main" alt="Build status on main"></a>
  <a href="https://github.com/JordanIRL/packwright/releases/latest"><img src="https://badgen.net/github/release/JordanIRL/packwright?label=&amp;icon=github&amp;color=187563&amp;labelColor=143D38" alt="Latest GitHub release"></a>
  <a href="#download"><img src="https://badgen.net/badge/Windows/10%2F11%20x64/1467B8?labelColor=143D38" alt="Windows 10 and 11, x64"></a>
  <a href="https://psappdeploytoolkit.com/"><img src="https://badgen.net/badge/PSADT/4/187563?labelColor=143D38" alt="PSAppDeployToolkit 4"></a>
  <a href="LICENSE"><img src="https://badgen.net/badge/Licence/MIT%20%2B%20Commons%20Clause/946010?labelColor=143D38" alt="MIT with the Commons Clause"></a>
</p>

<p align="center">
  Build <strong>PSAppDeployToolkit packages</strong> from MSI, EXE, MSIX or MSP installers.<br>
  Test in Windows Sandbox, export an <code>.intunewin</code> file or publish to <strong>Microsoft Intune</strong>.
</p>

<p align="center">
  <a href="https://packwright.msft.tools">Website</a> ·
  <a href="#build-your-first-package">Quick start</a> ·
  <a href="docs/packaging.md">Packaging</a> ·
  <a href="docs/deployment.md">Testing &amp; publishing</a> ·
  <a href="docs/removal.md">Remediations</a> ·
  <a href="https://github.com/JordanIRL/packwright/issues">Issues</a>
</p>

## Download

<table>
  <tr>
    <td align="center" valign="top" width="500">
      <a href="https://apps.microsoft.com/detail/9nw5hvz2jh7k"><img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200" alt="Get Packwright from the Microsoft Store"></a><br>
      <strong>Stable · Signed by Microsoft</strong><br>
      GitHub may have a newer version.
    </td>
    <td align="center" valign="top" width="500">
      <a href="https://github.com/JordanIRL/packwright/releases/latest/download/Packwright-win-x64.zip"><img src="docs/images/portable-download.svg" width="200" alt="Download Packwright-win-x64.zip"></a><br>
      <strong>Latest · Unsigned portable build</strong><br>
      Extract the ZIP and run <code>Packwright.exe</code>.
    </td>
  </tr>
</table>

Packwright runs on x64 Windows 10 or 11 and includes the .NET runtime. Packages published to Intune target Windows 11 24H2 or later on x64 or ARM64 devices.

<details>
<summary>Verify the GitHub download</summary>

The [latest release](https://github.com/JordanIRL/packwright/releases/latest) tracks successful builds of `main`. To verify the ZIP’s build provenance, run this command with the GitHub CLI in the download folder.

```powershell
gh attestation verify Packwright-win-x64.zip -R JordanIRL/packwright
```

</details>

![Contoso Agent ready to build on Overview, with editable app details and the Save and build button](docs/images/overview.png)

## Build your first package

1. On **Start**, select **Download toolkit** if prompted, or **Use a local copy** to import a PSAppDeployToolkit 4 template.
2. Drop an installer onto **Start**. On **Overview**, check the publisher, app name, version and **Install as** account.
3. Review silent switches under **Installer & files**, the install and uninstall steps under **Deployment**, and the detection rule under **Intune & detection**.
4. Resolve any errors, then select **Save and build**. New projects save to `Documents\Packwright\Projects` and write their build outputs to `Documents\Packwright\Outputs` by default without asking each time. Change or clear either folder under **Settings → General**, or use **Save as…** to pick a location.
5. With Windows Sandbox enabled, open **Build & test → Sandbox test**, choose **Full lifecycle** and select **Run the test**. Review detection and uninstall results before [publishing to Intune](docs/deployment.md#publish-the-win32-app). Nothing is uploaded until you select a publish button.

## Guides

| Task | Where to start |
| --- | --- |
| [Configure a package](docs/packaging.md) | Import toolkit 3 or 4 scripts, add files and steps, set prompts, choose detection and reuse templates. |
| [Find a package again](docs/packaging.md#find-a-package-again) | **Packages** lists every project in your Projects folder. Search it, or show only what isn't tested or published yet. |
| [Update, test and publish](docs/deployment.md) | Check for a newer version, replace an installer, test upgrades, sign scripts and publish a Win32 app to Intune. |
| [Remove an app](docs/removal.md) | Create standalone or bulk removal scripts from installers, choose which copies to remove and interpret the results. |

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

The app links to these and the guides under **Settings → About**.

Packwright is independent of the PSAppDeployToolkit team.
