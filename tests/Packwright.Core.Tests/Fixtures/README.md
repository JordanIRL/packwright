# Test fixtures

| Folder | Contents |
| --- | --- |
| `Installers` | `ContosoAgent-2.4.1-x64.msi` built with `wixl` from `agent.wxs`, and `FabrikamNotes-5.2.0-setup.exe` built with `makensis` from `tool.nsi`. |
| `Options` | Files packed into `Installers/ContosoWorkspace-4.2.0-setup.exe`: usage text in `Localized_en.xml` and `Localized_de.xml`, `ContosoSetupHelper.dll` (built from `ContosoSetupHelper.cs.txt` as a netstandard2.0 class library in Release), `ContosoPlugins.msi` (built with `wixl` from `plugins.wxs`) and `eula.txt`. The installer is a 4 KB stub followed by an MSZIP cabinet of these files, written with the tests' `CabWriter`. |
| `Toolkit-4.1.8` | Files from the PSAppDeployToolkit 4.1.8 template (config, strings, assets, module manifest and `Invoke-AppDeployToolkit.ps1`). |
| `Scripts` | Unmodified PSAppDeployToolkit templates: `Invoke-AppDeployToolkit.ps1` from 4.1.8 and `Deploy-Application.ps1` from 3.10.2. |
| `Results` | `citrix-workspace-lifecycle.json`: the results.json a full lifecycle test of Citrix Workspace 26.10.0 wrote in Windows Sandbox, unchanged. |
| `Signed` | `Write-Output 'Contoso'` signed by Windows PowerShell 5.1 in Windows Sandbox with self-signed certificates that only existed there: `signed-1.ps1` and `signed-2.ps1` with one certificate, `signed-timestamped.ps1` with the same one and a DigiCert timestamp, and `signed-other.ps1` with another. |
| `Winget` | Two unmodified installer manifests from the winget community repository (microsoft/winget-pkgs): Citrix.Workspace 26.10.0.31 and Notepad++.Notepad++ 8.9.9.1. |

PSAppDeployToolkit files are © PSAppDeployToolkit Team and licensed under the GNU LGPL 3.0.

The winget manifests are © Microsoft Corporation and contributors and licensed under the MIT License.
