# Test fixtures

| Folder | Contents |
| --- | --- |
| `Installers` | `ContosoAgent-2.4.1-x64.msi` built with `wixl` from `agent.wxs`, and `FabrikamNotes-5.2.0-setup.exe` built with `makensis` from `tool.nsi`. |
| `Toolkit-4.1.8` | Files from the PSAppDeployToolkit 4.1.8 template (config, strings, assets, module manifest and `Invoke-AppDeployToolkit.ps1`). |
| `Scripts` | Unmodified PSAppDeployToolkit templates: `Invoke-AppDeployToolkit.ps1` from 4.1.8 and `Deploy-Application.ps1` from 3.10.2. |
| `Winget` | Two unmodified installer manifests from the winget community repository (microsoft/winget-pkgs): Citrix.Workspace 26.10.0.31 and Notepad++.Notepad++ 8.9.9.1. |

PSAppDeployToolkit files are © PSAppDeployToolkit Team and licensed under the GNU LGPL 3.0.

The winget manifests are © Microsoft Corporation and contributors and licensed under the MIT License.
