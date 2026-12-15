# Packwright

A desktop app (Avalonia, .NET 10) that turns a Windows installer into a PSAppDeployToolkit 4.1 package and an `.intunewin` file. `README.md` describes the features as people see them.

## Build and test

```shell
dotnet build
dotnet test
```

Packwright is for Windows only. Every project targets `net10.0-windows`, so build and test on Windows. One test runs generated PowerShell in Windows PowerShell.

`.github/workflows/build.yml` runs the tests on Windows and builds `Packwright-win-x64.zip` and `Packwright-win-arm64.zip` for every pull request and every push to `main`. A push to `main` also replaces the `latest` release with the new build.

To check a UI change, render every screen headlessly into `screenshots/` (ignored by git):

```shell
dotnet build tools/Packwright.Screenshots
dotnet tools/Packwright.Screenshots/bin/Debug/net10.0-windows/Packwright.Screenshots.dll tests/Packwright.Core.Tests/Fixtures screenshots Light
```

The WinUI app builds for this machine's architecture and runs from `src/Packwright.WinUI/bin/Debug/net10.0-windows10.0.26100.0/win-x64/Packwright.WinUI.exe`. It has no headless renderer, so check it by running it.

## Layout

| Path | Contents |
| --- | --- |
| `src/Packwright.Core` | Everything without UI: `Models`, `Analysis` (reading installers, silent switches, detection suggestions), `Generation` (deployment, detection, Intune and remediation scripts), `Import`, `Validation`, `Packaging` (builds, `.intunewin`, Windows Sandbox tests and their reports), `Serialization` |
| `src/Packwright.Presentation` | View models (`ViewModels/*PageViewModel.cs`) and services shared by both UIs. No UI framework: what they need from one goes through `UiPlatform` and `IDialogs` |
| `src/Packwright.App` | The Avalonia UI: a `Views/*View.axaml` for each page |
| `src/Packwright.WinUI` | A WinUI 3 proof of concept on the same view models: the start page and the script page, with a placeholder for the others |
| `tests/Packwright.Core.Tests` | xUnit tests of Core. The App has no tests |
| `tools/Packwright.Screenshots` | Headless renderer for the README screenshots |
| `tools/SandboxCheck` | Source of `src/Packwright.Core/Resources/sandbox-check.msi` |

## Files not to read whole

- `src/Packwright.Core/Resources/psadt-commands-4.1.8.json` (140 KB) lists every toolkit command and parameter for `PsadtCommandCatalog`. Search it for the command name.
- `tests/Packwright.Core.Tests/Fixtures` holds test installers, unmodified toolkit 4.1.8 and 3.10.2 files, winget manifests and a recorded Sandbox result. `Fixtures/README.md` says what each is and how it was made.
- `docs/images` and `src/Packwright.App/Assets` hold screenshots, fonts and icons.
- `Import/Importer.cs`, `Catalog/StepCatalog.cs`, `Packaging/LeftoverAnalysis.cs`, `Generation/RemovalRemediation.cs` and `Analysis/InstallerOptions.cs` in Core are 40 to 77 KB each. Search for the member you need and read around it.

## Conventions

- The PowerShell Packwright writes lives in C# raw string literals, such as `SandboxPrep.Script`, `SandboxConfig.RunnerScript` and the methods of `RemovalRemediation`. Tests parse generated scripts with `ScriptAnalyzer.SyntaxErrors`.
- Project files (`.pwproj`) are JSON with enums saved by name. Keep enum values and saved properties that existing projects may hold. `ProjectsSavedWithRemovedSettingsStillOpen` checks that older projects still open.
- Text people read in the app, in generated files and in the README is plain and short, with British spelling (recognise, catalogue, licence).
- Test names are sentences that state the behaviour, such as `MissingSourceStopsTheBuildBeforeReplacingAnExistingPackage`.
- A change people can see updates the README, and its screenshot in `docs/images` when a screen changed.
