# Privacy policy

Packwright doesn't collect, store or share personal data, telemetry or usage analytics.

## Data stored on your PC

Packwright saves your preferences, recent project paths, downloaded PSAppDeployToolkit templates and crash logs locally on your computer. When installed as an MSIX package, these files are kept inside the app's local storage folder and removed if you uninstall the app.

## Network requests

Packwright makes outbound HTTPS requests only when you use features that read public repositories on GitHub:

- **PSAppDeployToolkit releases** (`api.github.com` and `github.com`), when you check for or download toolkit templates.
- **The winget community repository** (`github.com` / `raw.githubusercontent.com` for `microsoft/winget-pkgs`), when looking up silent switches and installer details for an EXE installer. You can skip these checks and build offline.

The generated `Publish-IntuneApp.ps1` and `Publish-Remediation.ps1` scripts connect directly to Microsoft Graph using your own Microsoft Intune administrator sign-in. They run in a PowerShell window, either when you start them or when you select **Publish to Intune** in Packwright. Packwright itself doesn't sign in to Microsoft Graph or receive your credentials. It saves the tenant ID and the IDs of the apps and remediations it published in your project file, so the next build can supersede or update them.

## Contact

Questions or issues can be reported at https://github.com/JordanIRL/packwright/issues.
