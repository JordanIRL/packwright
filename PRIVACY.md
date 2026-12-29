# Privacy

Packwright sends no telemetry or usage analytics to its developers.

## Files on your PC

- The portable app stores settings, recent project paths, toolkits, saved templates, step groups, snippets, extensions and crash logs under `%LOCALAPPDATA%\Packwright`. The MSIX version uses the app’s local storage.
- Projects and builds default to `Documents\Packwright\Projects` and `Documents\Packwright\Outputs`, or go where you choose. They can contain source paths, scripts, app details and publishing records, including tenant and Intune object IDs. Review these files before sharing them.
- Packwright keeps the latest removal scripts and publication record for each app and scope under `Documents\Packwright\Remediations` by default. Change or clear these locations in **Settings → General**.

## Network access

- **Toolkit downloads** use GitHub to list and fetch PSAppDeployToolkit releases. You can import a local copy instead.
- **Installer checks** can use publisher and app names to query the winget community repository on GitHub and search through the local `winget` command. These checks can start automatically to find descriptions, links and silent switches. They do not upload the installer. **Skip checks** stops waiting for results.
- **Script signing** can contact the timestamp service you specify. The project saves the certificate thumbprint. The private key stays in Windows.
- **Publishing** runs `Publish-IntuneApp.ps1` or `Publish-Remediation.ps1` in PowerShell. If `Microsoft.Graph.Authentication` 2.34.0 or later is not installed, the first publish installs it for your user account from the PowerShell Gallery. These scripts use your Microsoft sign-in to upload the app or scripts to Intune through Microsoft Graph. Packwright does not receive your credentials. The scripts run only when you select a publish button, unless you turn on [automatic updates](docs/removal.md#automatic-updates) for remediations you've already published.

[Report a privacy issue](https://github.com/JordanIRL/packwright/issues) without including credentials, tenant IDs or private logs.
