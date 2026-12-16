# Privacy policy

Packwright doesn't collect, store or share personal data, telemetry or usage analytics.

## Data stored on your PC

Packwright saves your preferences, recent project paths, downloaded PSAppDeployToolkit templates and crash logs locally on your computer. When installed as an MSIX package, these files are kept inside the app's local storage folder and removed if you uninstall the app.

## Network requests

Packwright makes outbound HTTPS requests only when you use features that read public repositories on GitHub:

- **PSAppDeployToolkit releases** (`api.github.com` and `github.com`), when you check for or download toolkit templates.
- **The winget community repository** (`github.com` / `raw.githubusercontent.com` for `microsoft/winget-pkgs`), when looking up silent switches and installer details for an EXE installer. You can skip these checks and build offline.

If you run the generated `Publish-IntuneApp.ps1` or `Publish-Remediation.ps1` scripts in PowerShell, those scripts connect directly to Microsoft Graph using your own Microsoft Intune administrator sign-in. Packwright itself doesn't sign in to Microsoft Graph or receive your credentials.

## Contact

Questions or issues can be reported at https://github.com/JordanIRL/packwright/issues.
