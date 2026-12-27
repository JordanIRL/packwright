# Packwright

A desktop app (WinUI 3, .NET 10) that turns a Windows installer into a PSAppDeployToolkit 4 package and an `.intunewin` file. `README.md` describes the features as people see them.

## Build and test

```shell
dotnet build
dotnet test
```

Packwright is for 64-bit Windows (x64) only. Core, Presentation and Tests target `net10.0-windows`, and the WinUI app targets `net10.0-windows10.0.26100.0`, so build and test on Windows. Several tests run generated PowerShell in Windows PowerShell.

`.github/workflows/build.yml` runs the tests on Windows and builds `Packwright-win-x64.zip` for every pull request and every push to `main`. A push to `main` also replaces the `latest` release with the new build.

The WinUI app targets `win-x64` and runs from `src/Packwright.WinUI/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/Packwright.exe` (or `dotnet run --project src/Packwright.WinUI`). Check UI changes by running the app.

## Committing

Commit every change to `main` and push it there. Don't work on other branches or open pull requests unless asked.

## Layout

| Path | Contents |
| --- | --- |
| `src/Packwright.Core` | Everything without UI: `Models`, `Analysis` (reading installers, silent switches, detection suggestions), `Generation` (deployment, detection, Intune and remediation scripts), `Import`, `Validation`, `Editing` (suggestions in the script editor), `Packaging` (builds, script signing, `.intunewin`, Windows Sandbox tests and their reports), `Library` (saved templates, step groups and snippets), `Serialization` |
| `src/Packwright.Presentation` | View models (`ViewModels/*PageViewModel.cs`) and services. No UI framework: what they need from one goes through `UiPlatform` and `IDialogs` |
| `src/Packwright.WinUI` | The WinUI 3 desktop app: a `Views/*Page.xaml` for each page, shared controls in `Controls/`, and Windows dialogs and platform adapters in `Services/` |
| `tests/Packwright.Core.Tests` | xUnit tests of Core and Presentation workflows. The WinUI views have no UI tests |
| `tools/SandboxCheck` | Source of `src/Packwright.Core/Resources/sandbox-check.msi` |

## Files not to read whole

- `src/Packwright.Core/Resources/psadt-commands-4.1.8.json` (140 KB) lists every toolkit command and parameter for `PsadtCommandCatalog`. Search it for the command name.
- `tests/Packwright.Core.Tests/Fixtures` holds test installers, unmodified toolkit 4.1.8 and 3.10.2 files, winget manifests and a recorded Sandbox result. `Fixtures/README.md` says what each is and how it was made.
- `docs/images` and `src/Packwright.WinUI/Assets` hold screenshots and icons.
- `Import/Importer.cs`, `Catalog/StepCatalog.cs`, `Packaging/LeftoverAnalysis.cs`, `Generation/RemovalRemediation.cs` and `Analysis/InstallerOptions.cs` in Core are 45 to 160 KB each. Search for the member you need and read around it.

## Conventions

- The PowerShell Packwright writes lives in C# raw string literals, such as `SandboxPrep.Script`, `SandboxConfig.RunnerScript` and the methods of `RemovalRemediation`. Tests parse generated scripts with `ScriptAnalyzer.SyntaxErrors`.
- Read PowerShell typed into the app with `ScriptSyntax.Parse`, not PowerShell's own `Parser`. That one looks up modules, loads assemblies and opens network paths when it meets `using module`, `using assembly` or `configuration`, which can freeze the window. Its tree has "using" and "configuration" spelled differently, so text taken from it to show or keep goes through `ScriptSyntax.Restore`.
- Text fields of a step expand toolkit variables, and a backtick before a `$` keeps it as text. Text that nobody typed for such a field, such as a service name, a leftover path or a string from an imported script, goes in through `Ps.EscapeVariables`. `Ps.UnescapeVariables` gives the text back where it's written as a literal.
- An imported value that a field can't hold exactly stays PowerShell in a script step. A field shows `$files` for both `$files` and `"$files"`, which differ when it's a list, so `StepCatalog.BareVariables` in the step names the fields that had no quotes. `ImportFidelityTests` runs the original and the rebuilt commands and compares what the toolkit gets.
- Scripts run in Windows PowerShell 5.1, but the parser here is newer. `ScriptSyntax.Parse` reports syntax that 5.1 doesn't have (`WindowsPowerShell.NewerSyntax`).
- Project files (`.pwproj`) are JSON with enums saved by name. Keep enum values and saved properties that existing projects may hold. `ProjectsSavedWithRemovedSettingsStillOpen` checks that older projects still open.
- Text people read in the app, in generated files and in the README is plain and short, with British spelling (recognise, catalogue, licence).
- Test names are sentences that state the behaviour, such as `MissingSourceStopsTheBuildBeforeReplacingAnExistingPackage`.
- A change people can see updates the README, and its screenshot in `docs/images` when a screen changed.
