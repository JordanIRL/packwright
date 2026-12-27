# Privacy policy

Packwright doesn't collect, store or share personal data, telemetry or usage analytics.

## Data stored on your PC

Packwright saves your preferences, recent project paths, downloaded PSAppDeployToolkit templates and crash logs locally on your computer. When installed as an MSIX package, these files are kept inside the app's local storage folder and removed if you uninstall the app.

## Network requests

Packwright makes outbound HTTPS requests only when you use features that read public repositories on GitHub:

- **PSAppDeployToolkit releases** (`api.github.com` and `github.com`), when you check for or download toolkit templates.
- **The winget community repository** (`github.com` / `raw.githubusercontent.com` for `microsoft/winget-pkgs`), when you start or import a package with an EXE, MSI or MSIX installer, or ask for a look-up yourself. Packwright looks for the app there to fill in its description and links and, for an EXE, its silent switches. It asks GitHub for the lists of publishers and apps that match the installer's publisher and app name, and searches with the `winget` command if it's on your PC. The installer itself is never sent. You can skip these checks and build offline.

The generated `Publish-IntuneApp.ps1` and `Publish-Remediation.ps1` scripts connect directly to Microsoft Graph using your own Microsoft Intune administrator sign-in. They run in a PowerShell window, either when you start them or when you select **Publish to Intune** in Packwright. Packwright itself doesn't sign in to Microsoft Graph or receive your credentials. It saves the tenant ID and the IDs of the apps and remediations it published in your project file, so the next build can supersede or update them.

## Contact

Questions or issues can be reported at https://github.com/JordanIRL/packwright/issues.
