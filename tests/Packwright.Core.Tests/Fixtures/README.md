# Test fixtures

Run `dotnet test -c Release` from the repository root on Windows. The fixtures are checked in, so you only need the build tools below when replacing them.

| Folder | Contents and origin |
| --- | --- |
| [Installers](Installers/) | Contoso Agent 2.4.1 MSI (`wixl`, `agent.wxs`), Fabrikam Notes 5.2.0 EXE (`makensis`, `tool.nsi`) and the Contoso Workspace 4.2.0 sample below. |
| [Options](Options/) | The tests’ `CabWriter` packs the localised XML, EULA, helper DLL and plug-in MSI into an MSZIP cabinet after a 4 KB stub. Build the helper from `ContosoSetupHelper.cs.txt` as a Release `netstandard2.0` class library and the MSI from `plugins.wxs` with `wixl`. |
| [Toolkit-4.1.8](Toolkit-4.1.8/) | Template assets, config, strings, module manifest and deployment script. |
| [Scripts](Scripts/) | Unmodified `Invoke-AppDeployToolkit-4.1.8.ps1` and `Deploy-Application-3.10.2.ps1`. |
| [Results](Results/) | Unmodified Windows Sandbox lifecycle report for Citrix Workspace 26.10.0. |
| [Signed](Signed/) | Windows PowerShell 5.1 signed `Write-Output 'Contoso'` in Sandbox. The numbered files and DigiCert-timestamped file share a self-signed certificate. `signed-other.ps1` uses a different one. |
| [Winget](Winget/) | Original Citrix.Workspace 26.10.0.31 and Notepad++.Notepad++ 8.9.9.1 installer manifests. |

PSAppDeployToolkit files © PSAppDeployToolkit Team (LGPL 3.0). Winget manifests © Microsoft Corporation and contributors (MIT). See [third-party notices](../../../THIRD-PARTY-NOTICES.md).
