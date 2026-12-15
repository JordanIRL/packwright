# Third-party notices

Packwright uses the following software, fonts and icons. Full licence texts are in the [licenses](licenses) folder or at the linked project.

## Bundled with the app

| Component | Licence | Copyright | Project |
| --- | --- | --- | --- |
| IBM Plex Sans and IBM Plex Mono | SIL Open Font License 1.1 ([text](licenses/IBM-Plex-OFL-1.1.txt)) | © 2017 IBM Corp., Reserved Font Name "Plex" | https://github.com/IBM/plex |
| Lucide icons | ISC; icons derived from Feather are MIT ([text](licenses/Lucide-ISC.txt)) | © Lucide Icons and Contributors; © 2013-present Cole Bemis | https://lucide.dev |
| Avalonia, Avalonia.Win32, Avalonia.Skia, Avalonia.HarfBuzz, Avalonia.Themes.Fluent | MIT | © The AvaloniaUI Project | https://github.com/AvaloniaUI/Avalonia |
| AvaloniaEdit, AvaloniaEdit.TextMate | MIT | © The AvaloniaUI Project | https://github.com/AvaloniaUI/AvaloniaEdit |
| TextMateSharp, TextMateSharp.Grammars | MIT | © Daniel Peñalba | https://github.com/danipen/TextMateSharp |
| SkiaSharp, HarfBuzzSharp | MIT | © Microsoft Corporation | https://github.com/mono/SkiaSharp |
| CommunityToolkit.Mvvm | MIT | © .NET Foundation and Contributors | https://github.com/CommunityToolkit/dotnet |
| System.Management.Automation (PowerShell SDK) | MIT | © Microsoft Corporation | https://github.com/PowerShell/PowerShell |
| OpenMcdf | MPL 2.0 | © Federico Blaseotto, Jeremy Powell | https://github.com/openmcdf/openmcdf |
| YamlDotNet | MIT | © Antoine Aubry and contributors | https://github.com/aaubry/YamlDotNet |
| .NET runtime and libraries | MIT | © .NET Foundation and Contributors | https://github.com/dotnet/runtime |

OpenMcdf is used unmodified as a library. Its source is available from the project link above under the Mozilla Public License 2.0.

## PSAppDeployToolkit

Packages built with Packwright contain PSAppDeployToolkit, © PSAppDeployToolkit Team, licensed under the GNU Lesser General Public License 3.0 (https://github.com/PSAppDeployToolkit/PSAppDeployToolkit). Packwright downloads the toolkit from the project's GitHub releases, or uses a copy you provide, and does not modify the toolkit module.

The command list in `src/Packwright.Core/Resources/psadt-commands-4.1.8.json` describes the functions and parameters of PSAppDeployToolkit 4.1.8.

The test fixtures in `tests/Packwright.Core.Tests/Fixtures` include unmodified files from the PSAppDeployToolkit 4.1.8 template and the 3.10.2 `Deploy-Application.ps1` template, under the same licence.

Packwright isn't made by, or affiliated with, the PSAppDeployToolkit team.

## winget community repository

Packwright reads manifests from the winget community repository (https://github.com/microsoft/winget-pkgs), © Microsoft Corporation and contributors, MIT licence, when it looks up an app's switches. It doesn't ship them. The test fixtures in `tests/Packwright.Core.Tests/Fixtures/Winget` are two unmodified manifests from that repository.

## Used only for development

| Component | Licence | Project |
| --- | --- | --- |
| xUnit, xunit.runner.visualstudio | Apache 2.0 | https://github.com/xunit/xunit |
| Microsoft.NET.Test.Sdk | MIT | https://github.com/microsoft/vstest |
| coverlet.collector | MIT | https://github.com/coverlet-coverage/coverlet |
| Avalonia.Headless, Avalonia.Skia | MIT | https://github.com/AvaloniaUI/Avalonia |
