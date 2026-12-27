# Packwright

Packwright turns a Windows installer into a PSAppDeployToolkit package and an `.intunewin` file. Drop in an installer, check the app details and select **Save and build**. You can then test the package in Windows Sandbox.

## Download

Download **Packwright-win-x64.zip** from the [latest release](https://github.com/JordanIRL/packwright/releases/latest). Extract it and run `Packwright.exe`. It runs without installing .NET. A new build replaces the release each time `main` changes.

## What it does

**Work from a focused six-section workspace.** Every open package keeps the same collapsible sidebar — **Overview**, **Installer & files**, **Deployment**, **User experience**, **Intune & detection**, and **Build & test** — with a persistent top bar showing live readiness, **Save**, and **Save and build**. Complex areas are broken into clear, plain-English tabs rather than long scrolling walls so newcomers can discover every option naturally. **Overview** separates **Summary**, **App details**, **Logging & toolkit** (open cards for logs, file copy, MSI defaults, prompt timings, working folders, and special environments), and **Extensions** (bundled `PSAppDeployToolkit.*` modules). On **Summary**, set the app icon, publisher, name, version, description and install account in one place, or select any readiness tile to jump straight to that area.

![Overview with editable app details, the package settings and Save and build](docs/images/overview.png)

**Update an existing package.** Open a saved project and select **Update installer…** from the package menu, **Overview**, or **Installer & files**. Choose another release of the same installer type. Compare the files, versions and any changed MSI product code, then select **Apply update**. You can do this even if the original file has been moved or deleted.

![Reviewing a new Contoso Agent MSI before updating three steps and one detection rule](docs/images/installer-update.png)

Packwright updates matching file paths, linked versions and MSI product codes in uninstall, repair and detection. The uninstall step looks for the new version too, unless you changed the name in it. Packwright keeps your switches, prompts, supporting files and custom scripts. Review any warnings about old references or changed installer details. For an EXE, Packwright checks the new file and suggests switches without replacing yours.

**Apply update** leaves the changes unsaved. Select **Save and build** to update the open project, or **Save as…** to keep a separate project for the previous release. A copy gets its own default output folder, even when the original used the older shared `Output` folder. If you set a custom destination, check it on **Build & test** before building the copy.

When you publish the new build, it can supersede the version this project published before. See **Publishes to Intune** below.

**Start from a template.** Set up one package the way you like, then choose **Save as template…** from its menu. Tick the groups to reuse: prompts and progress, restarts, branding, dialog language, logging, file copy, PowerShell extensions, script signing and, if you want to override it, the install account. The dialog shows the values that differ from a new package and can list all of them. Next time, pick the template on **Start** before you choose an installer. Settings are applied in order: the installer's own details, your defaults in **Settings**, then the template.

![Saving a package's prompts, branding and logging as a template, with the values that differ from a new package](docs/images/templates.png)

A template never holds app details, icons, files, switches, detection, apps to close, message text, output folders or publishing records. For script signing it holds the certificate's thumbprint and your choices, never the certificate or its key, so packages made from it only build on a PC that has the certificate. It's only used when a package is created, so opening, updating or rebuilding a project never applies one, and changing or deleting a template leaves existing packages alone. Settings that need a newer toolkit than you use are left out, and Packwright says so.

Manage templates under **Settings → Templates**: preview, rename, duplicate, delete, choose a default for **Start**, or share them as `.pwtemplate` files. Importing shows what the file holds before you add it. Pick **No template** on **Start** to begin without one.

**Starts from your installer.** Drop an MSI, EXE, MSIX or MSP. Packwright reads the product name, version and product code, recognises how the installer was built (Windows Installer, Inno Setup, NSIS, InstallShield, WiX bundles, Advanced Installer, Squirrel, InstallAware, Setup Factory, Wise, Qt Installer Framework, install4j, InstallAnywhere, InstallBuilder, Smart Install Maker, Actual Installer, Clickteam, Citrix's setup engine, Adobe's self-extractor, Dell Update Packages, IExpress and self-extracting archives) and fills in the silent switches, the uninstall steps and detection. Some uninstallers end while the app is still being removed, so the uninstall step of an EXE waits up to 5 minutes for it to go.

Many EXE installers say how the app will show in Installed apps. Packwright reads that name, version, publisher and registry key from the install script of an NSIS or Inno Setup installer, the manifest of a WiX bundle and the package inside a Squirrel installer, without running them. So the app gets its real name even when the file's own details are missing or belong to the setup program, and detection looks for what will be there. A package for a .NET runtime or Visual C++ only finds and uninstalls its own series and kind of processor, because other apps may need the other copies. An installer that only installs for one person, such as a Squirrel app or a per-user WiX bundle, sets **Install as** to the signed-in user.

**Finds the app's icon.** A new package takes the app's icon from its MSI, EXE or MSIX and uses it in the toolkit's dialogs and Company Portal. If an MSI has no icon of its own, Packwright uses the one of the program its shortcut starts. For an EXE without one, it looks at the MSI packages inside. The project file keeps the icon, so it's still there when the installer has moved. To use another picture, drop a PNG or JPG on the icon on **Overview**, or select it to choose one. **App details** has **Use installer's icon** to go back. Packwright leaves out the standard icons it knows from setup tools, such as WiX's, as they say nothing about the app. The default logo in **Settings** is for apps without an icon. **Update installer…** brings the new release's icon along, unless you chose your own or removed it. Projects from earlier releases keep the icon they have.

**Fills in the Company Portal details.** A new package gets its description, information link and privacy link from the app's entry in the winget catalogue. If it has none, Packwright uses what the installer says. It only takes them from the catalogue when the entry is for the same file, or has the same publisher and app name, so your own in-house apps don't get another app's text. Anyone can suggest changes to the catalogue, so read the text before you publish. Whatever you type stays. For a package you made earlier, select **Find description and links** on **App details**. The links are on **Intune & detection → Company Portal & runtime**.

**Finds silent switches.** For EXE installers, Packwright checks the file and the winget catalogue in the background. **Skip checks** keeps the current settings and lets you build offline. Late results from skipped checks are ignored. **Installer & files** shows the switches in use alongside the sources Packwright checked, where you can review details or try other checks.

- **Installer type.** The marks the tool that built the installer leaves in the file, mapped to the switches that tool always accepts.
- **Packwright's list of known apps.** The switches of more than 50 widely deployed apps, such as Chrome, Teams, Microsoft 365 Apps, Adobe Acrobat Reader, Citrix Workspace, Git, Java and VLC. For XAMPP, it also adds a step after the install and before the uninstall that repairs two scripts, because its uninstaller never ends without them.
- **Text inside the installer.** Usage messages many installers carry, such as `/silent` or `/quiet` with their explanation.
- **The winget community catalogue.** The switches winget uses for the app, read from its manifest in the microsoft/winget-pkgs repository, for the installer's own version when it's listed and matched by SHA-256 when it's the exact same file. Checked automatically when the page opens.
- **The installer's own help.** On Windows, **Read its help** runs the installer under your account with a help argument such as `/?` for a few seconds. Only use this optional check with an installer you trust.
- **Files packed inside the installer.** Bootstrappers that carry their payload in cabinets, as Citrix Workspace's does, are unpacked offline (MSZIP and LZX), and the usage text inside them is read for the silent switches.

Suggestions are ordered by how much their source can be trusted, and switches several sources agree on are shown once with each source. Testing the built package in Windows Sandbox installs it for real with the switches you chose.

![Where Packwright looked for an installer's silent switches, with the help text the installer listed](docs/images/installer.png)

**Lists the options an installer takes, in plain words.** Besides its silent switches, an installer often takes choices such as which plug-ins to install. Packwright reads them from the files packed inside it, without running it: the usage text its setup program shows, the options its setup code checks (for example `/InstallMSTeamsPlugin=Y` and `InstallZoomPlugin=N` in Citrix Workspace's setup, which its help leaves out), and the settings of the MSI packages it carries, with their defaults. Each option is a list or toggle to pick from, such as "Microsoft Teams plug-in: Install (Y) or Don't install (N)", and whatever you pick is added to the install switches. Larger option sets separate **Installer**, **MSI packages** and **Changed** tabs, let you search across all options and switch names, and list active options at the top for quick removal.

![Options read from the files packed inside an installer, each with a list to pick from](docs/images/installer-options.png)

**Imports the packages you already have.** Open an `Invoke-AppDeployToolkit.ps1` from toolkit 4 or a `Deploy-Application.ps1` from toolkit 3. Toolkit 3 functions are mapped to their 4.1 equivalents. Anything that can't be turned into a step is kept as PowerShell, and so is a value that a field can't hold exactly, such as a list that a command makes. What was rewritten from toolkit 3 is marked for you to check. Variables the script sets at its top, such as a licence key, move to a step of their own at the start of each deployment that uses them.

**Shows the whole route.** Open **Deployment** to edit **Install**, **Uninstall**, **Repair** and inspect the generated **Script** in one place. Each deployment runs in three phases: before, during and after. The toolkit's own dialogs sit on the route where they appear. Choose **Add step** and filter by category or search across more than 65 kinds of action, including MSI and EXE installs (as System or as the signed-in user), MSP patches (as System or as user), generating MSI transforms (`.mst`), MSIX, zip archives, WIM mounting, local package caching, files, folders, permissions, registry values for the machine and for every user, shortcuts (including desktop shortcut cleanup on 4.2+), fonts (4.2+), services, environment variables, Active Setup, INI values & sections, Edge extensions, Group Policy updates, deferral history resets, Terminal Server install mode, text/password input prompts, list selection prompts (4.2+), persistent system tray icons (4.2+), dialogs and restarts. Reorder steps, expand **When to run** to guard a step on an app, file, folder, registry key, process, Windows service, pending restart, AC power, network connection, Autopilot ESP, OOBE completion, PowerPoint slideshow, microphone in use, Focus / Do Not Disturb mode (4.2+), administrator context or user busy state, expand **Failure handling & retries** to retry transient failures with a custom count and delay or carry on with a warning (the exit code of a try that failed then doesn't count, so Intune still sees a successful install), inspect **Generated PowerShell**, or write your own PowerShell. Steps and options that require PSAppDeployToolkit 4.2+ stay hidden while targeting 4.1.x and appear automatically once a 4.2+ toolkit is default.

Text fields can hold toolkit variables such as `$envProgramFiles`. To use a dollar sign as text before a letter, for example in the password `P@$word`, type a backtick before it: `` P@`$word ``. Packwright points out variables that nothing sets.

**Reuse groups of steps.** Under **Deployment**, select **Save steps** beside a phase, tick the steps to keep and give the group a name. Steps that only suit this app, such as the one that runs its installer, start unticked. To use a group in any package, choose **Add step**, search or pick **Saved groups**, and select it.

Before anything is added, Packwright shows each step with its PowerShell, marks steps that delete, stop, block or run your own scripts, and checks them against this package: missing files, the toolkit version, the install account and firewall rules with the same name. Choose a missing file there, untick steps you don't want, or cancel and nothing changes. Steps that can't work in this package are left out. The steps go in together after the selected step, and you can change them without affecting the saved group.

![Adding a saved group of steps, with a missing file to choose before the steps go into the package](docs/images/step-groups.png)

Rename, duplicate, export or delete a group from its **More actions** menu, and use **Import group…** for a `.pwsteps` file. Nothing in a group runs while you look through it. A group keeps everything typed into its steps, so check for passwords and licence keys before you share one.

**Write PowerShell with help.** In a **Custom PowerShell** step, start typing a toolkit command, one of its parameters or a snippet's prefix, and a list opens at the caret. Choose **Suggestions** to open it anywhere a command or parameter can go. It finds commands by any part of their name, so `Write-Log` leads to `Write-ADTLogEntry`, and shows what each one needs. Parameters the call already has, or can't take any more, are left out. Your own snippets and the examples are in the same list, and so are commands from the package's extensions.

![Toolkit commands suggested while typing in a Custom PowerShell step, with two mistakes listed below the script](docs/images/script-editor.png)

Mistakes are listed below the script as you type, such as a missing bracket or a parameter that a command doesn't have. Select one to go to it. Packages run in Windows PowerShell 5.1, so PowerShell 7 syntax such as `??` or `&&` counts as a mistake. So do `return` and `exit`, as a warning, because they end the whole deployment and not only the step. Both the list and the mistakes use the commands of the toolkit version you build with, so they change when you make another version the default. Packwright only reads the script. It never runs it, looks up modules or needs a connection.

**Keep PowerShell you use often.** In a **Custom PowerShell** step, **Insert snippet** puts saved PowerShell at the caret or in place of the selection, lined up with the code around it. Or choose **Add step → Snippets…** to start a new step from one. Search by name, tag, prefix or the code itself. If you type a snippet's prefix, such as `wait`, and then choose **Insert snippet**, the search starts there and the snippet replaces the word.

![Choosing a PowerShell snippet to insert, with its code on the right](docs/images/snippets.png)

Select code and choose **Save as snippet** to keep it with a name, description, tags and an optional prefix. Packwright points out mistakes as you type, using the commands of the toolkit you build with, and never runs a snippet. The examples that come with Packwright stay as they are; **Copy and edit…** makes one your own. Snippets can be shared as `.pwsnippet` files.

**Import registry values.** Under **Deployment**, choose the phase, select **Add step → Import .reg…** or drop a registry export onto that button. Review the keys, names, types and data. Each value becomes an editable step. PowerShell expressions in the export stay literal. For HKCU, a signed-in user package writes to that user. A System package asks you to choose the SYSTEM account or every user including new profiles. Existing values are overwritten. Optional uninstall cleanup deletes the named values even if they existed before or have since changed. Leave it off for shared settings.

Use a Windows registry export, also one in the older `REGEDIT4` format. The importer supports strings, expandable strings, multi-strings, binary data, DWORD, QWORD and typeless values, including empty ones and the default value. It skips empty keys and rejects deletion instructions, malformed data and unsupported types before adding any steps. Import up to 500 values at once, with a 2 MB file limit and up to 65,536 characters per encoded value.

**Manage Windows Firewall rules.** For a System package, search **Add step** for **firewall**. Give the rule a unique, stable name, enter the installed executable path (for example `%ProgramFiles%\Contoso\Agent.exe`), and choose direction, action, profile, protocol, destination port and remote address scope. The defaults allow inbound TCP on the Domain profile from the local subnet. A blank port means any destination port. Add **Remove Windows Firewall rule** to the uninstall route with the same name. The generated script manages rules by their internal `Packwright.` name and group. Different packages should use different names.

![The install route, with the steps that run before, during and after the install](docs/images/install-route.png)

**Decides what happens to other versions on a device.** Under **Deployment → Upgrade**, the installer handles older and newer versions unless you choose otherwise, because most installers upgrade themselves. Three different things are called an upgrade, and the page keeps them apart: **Update installer…** swaps the installer in the project, the rules on this page run on the device while the package installs, and supersedence is Intune's own link between two published apps.

- **Uninstall older versions first** is for installers that leave the old version behind. If the new install then fails, the device is left without the app.
- **Leave it and finish** or **Stop with an error** keeps a newer version. The first reports success and changes nothing, so detection has to accept the newer version. The second exits with `69001`.
- **Apps this one replaces** uninstalls other apps first, such as an earlier product with another name. Enter the exact name and publisher or an MSI product code, and limit the versions if you need to.

The page shows the publisher, identity, versions and commands of every rule before you build. An MSI is recognised by its upgrade code, so a new product code doesn't matter, and otherwise by its name and publisher in Installed apps. The package checks everything before it shows a dialog. If an app with the same name has no publisher, or a version can't be read, it stops with `69002` and changes nothing. An app whose own installer never writes a publisher, such as HandBrake, is recognised by its registry key instead. If an app is still there after its uninstall, it stops with `69003` and doesn't install. Installing the same version again and repairing work as before. A System package only looks at apps installed for the whole PC.

These rules stay out of the removal remediation, which removes every version. Packwright points out when Intune, or a step of your own, already uninstalls the same app. It also warns when install and uninstall or repair run the same EXE with the same arguments, or with none.

![The Upgrade tab, with an older Contoso Agent uninstalled first and what each rule looks for and runs](docs/images/upgrade.png)

**Choose when to show a prompt, brand it and customise the wording.** **User experience** is split into four focused tabs — **Welcome & apps**, **Progress & finish**, **Branding**, and **Messages** — with a live **Light / Dark** preview pinned beside all four. When a PSAppDeployToolkit 4.1 or 4.2 template is installed, Packwright renders the real toolkit dialogs offscreen with your logos, accent colours, wording and dialog language, and lets you select any dialog to inspect it at actual size; before a toolkit is downloaded, it falls back to a built-in mockup. New packages never show the welcome dialog and show a movable progress window in the bottom-right corner while they install, uninstall and repair. By default, live progress shows the Windows Installer percentage and current task for MSI packages, and the stage and elapsed time while silent EXE installers run; turn off **Show live progress** for a static progress bar instead. On **Welcome & apps**, add process names to close and pick a prompt preset (**Close without asking**, **Ask to close apps**, **Allow deferrals**, or **Always ask first**) or fine-tune deferrals and countdowns. Switch to **Progress & finish** for the progress window, completion message and restart prompt; **Branding** for light and dark accent colours, separate **Dark mode** and **Taskbar / tray** (4.2+) icons, and dialog language; and **Messages** to rewrite user-facing dialog wording with live preview and one-click reset. **Settings** uses five tabs — **Toolkit versions**, **Branding defaults**, **Logging & defaults**, **Templates**, and **Extensions & app** — for central fallback logos (Light, Dark and Taskbar) for apps without an icon, accent colours, prompt style, logging/Robocopy defaults, and your shared **PSADT extensions library**.

**Review suggested processes.** Open **User experience → Welcome & apps → Review suggestions**. Packwright looks at the main installer's MSI shortcuts, the main executable found during an EXE Sandbox test and its known-app catalogue. Select only processes that need to close. Older projects may need a fresh installer analysis for shortcut suggestions. Shared runtimes and protected Windows processes are filtered out of suggestions.

**Exclude processes from removal.** Under **Intune & detection → Removal remediation** or in a standalone remediation, review **Processes during removal**. It shows the names the script will use, including catalogue defaults. Enter comma-separated names in **Never close during removal** to exclude them from both name and app-folder matching. These per-project exclusions also hide matching suggestions. They do not change existing deployment prompts or control what the vendor's own uninstaller closes.

![Apps to close, the install prompt choices with Close without asking as the default, and the real PSAppDeployToolkit progress window preview](docs/images/user-experience.png)

**Detects the app properly.** Pick how Intune finds the app: by its MSI product code, by its name in Installed apps, by a file or folder, by a registry key or value, or with a PowerShell detection script. Packwright recommends the product code for an MSI, and the Installed apps entry for an EXE unless the winget catalogue lists a product code for that version. It fills in the details from the installer, an MSI packed inside it or the winget catalogue. For a patch (MSP), it looks for the app the patch updates, at the version the patch brings. Where it can, the rule looks for this version or later, so a device with an older version still gets this one, and a device that already has a newer build isn't sent it again. When a rule finds any version, the page says so. It also shows where the details came from. Installers choose their own folders and registry keys, so file and registry details can be guesses until you test the package. The rule says when they are. A full lifecycle test in Windows Sandbox saves the real registry key, and the main program when it can tell, or you can check them on a PC that has the app. Pick another way and the rule is filled in again. Select `+` to combine product code, file and registry rules, which must all match. Installed apps entry and custom scripts work on their own, as Intune can't combine a detection script with other rules. When you change the app's version, rules that hold it follow. Installed apps rules also follow the app's name and publisher. So do the folders, registry keys and scripts Packwright fills in, until you change them. Each rule is checked before you build. Packages are for 64-bit Windows 11 24H2 or later: pick x64 or ARM64 devices, and expand **Hardware minimums** if you need disk, memory or CPU checks. A rule that looks in a 32-bit location names it in its path, such as `%ProgramFiles(x86)%` or `HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node`. Intune takes Windows 11 23H2 at most as a minimum release, so the app is published with 23H2 and a requirement rule that checks for the Windows 11 24H2 build. If you turn on **Require a signed script**, Packwright warns when the build won't sign the detection script.

![Detection by the app's name in Installed apps, filled in from the installer](docs/images/detection.png)

**Create a custom registry entry.** Registry rules are read-only by default. If the installer already writes the value you want to check, leave the rule that way. To have the package create its own entry, open **Intune & detection** and choose **Registry**.

1. Replace the key Packwright filled in with a dedicated one, such as `HKLM\Software\Contoso\Agent` for a System installation. For a signed-in user installation, use `HKCU\Software\Contoso\Agent`.
2. For example, enter `InstalledVersion` as the value name, select **Version comparison**, choose **Greater than or equal to** and enter `2.4.1`. For a key-only check, choose **Key or value exists** and leave the name blank.
3. Select **Create this entry after installation**, then rebuild and install the package. The entry appears on the device where the package runs. Use **Registry Editor path** to copy the location. In Windows Sandbox, check inside the sandbox before uninstalling.

The package records ownership in a separate `Packwright.<id>` value. It refuses to overwrite an existing entry it doesn't own. Uninstall removes its own unchanged entry and deletes a key it created only if the key is empty. Keep the same rule when updating the package version so upgrades retain that ownership.

**Prepares the Intune app.** The Company Portal icon, name, publisher and description come from **Overview** and **App details**, which start with what the installer says. The app's name in Intune is its name alone, such as Citrix Workspace, since the publisher has a field of its own. Open **Intune & detection** and switch to **Company Portal & runtime** to preview how Intune lists the app and set the install experience, restart behaviour, return codes and maximum run time. Every build includes an `.intunewin` file, an app definition and a publish script, which **Build & test → Publish** runs for you. By default, packages save deployment and MSI logs directly to `C:\ProgramData\Microsoft\IntuneManagementExtension\Logs` so Intune's **Collect diagnostics** action collects them automatically; override the log folder per package under **Overview → Logging & toolkit** or globally in **Settings**.

**Creates removal scripts for all matching versions.** Every build writes `Detect.ps1` and `Remediate.ps1` to the `Remediation` folder. Open it from **Build & test**. New projects default to **Every copy**, including user profiles, PC-wide installs and copies installed by Intune. To keep PC-wide installs, choose **User profiles only** on **Intune & detection → Removal remediation**. Projects that already generated removal scripts keep their previous scope.

Run both scripts as System in 64-bit PowerShell. They check Installed apps names (matching both EXE and MSI installs), publisher aliases, MSI product and upgrade codes, and MSIX package identities. Each matching copy uses its own uninstall command or MSI product code. The package's minimum version and the version tested in Sandbox do not limit removal. A product code alone can miss releases with a different code. If Packwright cannot identify the app, it writes the files with a warning and blocks removal and publication until you add a rule and rebuild.

The suggested name rules allow version, enterprise release channel (such as `LTSR`, `LTS`, `ESR`, `CR`, `CU2`) and architecture changes while excluding related products such as helpers. Known apps automatically add vendor rebrand publisher aliases and default processes to close. When an entry lacks an expected publisher, the scripts can verify a signed installer for that product. PC-wide uninstallers must be protected against replacement by ordinary users. For a per-user copy, the script starts a temporary task with the profile owner's limited permissions. Windows allows that only while they're signed in. Until then the script reports that it's waiting for them, and the next run while they're signed in removes their copy. What a PC-wide copy left in the profile of someone who is signed out stays. An MSIX package counts as removed from someone's profile once Windows has accepted that. Windows finishes it when they next sign in.

Detection returns 1 for a match, 0 for a complete scan with no matches and 2 for an incomplete scan with no matches. Removal retries a busy Windows Installer twice, waits for each uninstall entry to disappear and checks again for remaining copies. Cleanup runs after verification. **Trigger Intune check-in after verified removal** is off by default; turn it on when using **User profiles only** to remove unmanaged copies so a Required Intune Win32 assignment reinstalls promptly. When enabled, once removal is verified and before returning exit code `0`, `Remediate.ps1` schedules a one-time SYSTEM task that waits up to 15 minutes for Intune to finish post-remediation detection, its delayed `HealthScripts` report upload and any active `AgentExecutor`, Windows Installer, app deployment or IME content staging work; if Intune is still busy after that, it leaves the service running. Otherwise it stops the `IntuneManagementExtension` service, clears stale Win32 app re-evaluation/GRS timers only for the matched app (never wiping unrelated apps), starts the service again, and cleans up its temporary task and staged script automatically. Rebuild after a full lifecycle test to include its findings. Review the matching rules before deploying.

Building leaves the scripts on disk. To add them to Intune, select **Publish to Intune** on **Build & test → Publish**, or next to the exported scripts on **Removal remediation**, and sign in as an Intune administrator in the PowerShell window that opens. The first publish adds the remediation unassigned. After that, **Update the remediation published before** is on: the next publish replaces its scripts and keeps its assignments, so devices run the new scripts at their next check. Each scope (**Every copy** vs **User profiles only**) tracks its own published remediation IDs, so switching scope never overwrites a live Intune remediation assigned for the other scope. If it isn't in the tenant you sign in to any more, a new one is added with a warning. Turn the option off to add a separate remediation instead. A new remediation gets the package's scope tags. Once it's published, a build or export that changes `Detect.ps1` or `Remediate.ps1` for that scope updates it in Intune on its own (**Update it in Intune after each build or export that changes its scripts**). A rebuild that leaves them as they were doesn't open PowerShell, even when it signs them again. Signing them for the first time, or with another certificate, counts as a change. To run the script yourself, use the command shown with it, such as `.\Publish-Remediation.ps1 -UpdateScriptId '…'`. Avoid assigning an **Every copy** remediation to devices that still need the app. Remediations need Windows Enterprise E3 or E5, or Education A3 or A5.

Packwright also keeps the latest removal remediation of every app in one folder, `Documents\Packwright\Remediations` by default, separated by scope (`Remediations\Contoso Agent` for **Every copy** and `Remediations\Contoso Agent (User profiles)` for **User profiles only**). Each build or export replaces only that scope's copy. Change the folder, or clear it to keep none, under **Settings → Logging & defaults**.

Select **Remediations** in the sidebar to see them all, whether or not a project is open. For each app you can publish or update the remediation in Intune, open its folder or project, copy its publish command, or delete it from the folder. The page says when the scripts changed since the last publish. Publishes from this page and from the app's project share one record, kept in `Remediation.json` beside the scripts. So the project's next build updates the same remediation in Intune rather than adding another.

If you only need the remediation, choose or drop an installer on **Removal remediation** on **Start** (or select **Or create a remediation without an installer**). Packwright inspects the installer for product codes, upgrade codes, Installed apps names and silent uninstall switches without building a Win32 package or needing PSAppDeployToolkit, and lets you export `Detect.ps1`, `Remediate.ps1`, `Publish-Remediation.ps1` and `README.txt` straight to a folder. You can also select **Export scripts…** from any open package on **Intune & detection → Removal remediation** or **Build & test → Publish**, save a remediation project as a `.pwproj` file, or convert it to a full package later from the project menu.

![The removal remediation on Intune: which copies to remove, and what it looks for and cleans up](docs/images/intune-removal.png)

**Checks before it builds.** Every toolkit call is checked against the real commands and parameters of the toolkit version you build with, and the generated script is parsed as PowerShell. Problems link straight to the step or setting that needs fixing.

Packages you made earlier or imported keep the steps they have. When something in one can stop the app from installing or uninstalling, a warning says so, with a button that fixes it. **Read again** reads the installer with this release of Packwright and updates the name, version, uninstall and detection that you haven't changed yourself. **Turn on** makes an EXE uninstall wait until the app is gone. If you turn that wait off in the step, Packwright doesn't ask again. Build and test the package after a fix.

**Signs the scripts, if your devices need it.** Some organisations only let devices run signed scripts. Under **Build & test → Script signing**, turn on **Sign the scripts** and choose a code-signing certificate. Packwright lists the ones in your personal certificates in Windows that have their private key and haven't expired. Signing is off until you turn it on. The page shows the exact files the next build signs:

- The deployment script is always signed. Extension modules without a signature are too, unless you turn that off, because PowerShell loads them with the script. An extension that already has a signature keeps it.
- The detection script is signed when the package has one.
- The removal remediation, the publishing scripts and the toolkit's `config.psd1` and `strings.psd1` files are up to you. PowerShell doesn't check those two when the package runs.

Installers, support files and the toolkit's own module are never signed. The choice for the removal remediation also applies to exports, and a remediation without a package has the same settings on its own page.

![Choosing a code-signing certificate and a timestamp service, with the five files the next build signs](docs/images/script-signing.png)

Enter a **Timestamp service** to keep the signatures valid after the certificate expires. Windows PowerShell needs an address that starts with `http://`. Windows sends the service a fingerprint of each signature, not the script. Signing many files with timestamps can add half a minute to a build.

Packwright signs the finished scripts before it creates the `.intunewin`, then checks that every signature is valid, comes from your certificate and has its timestamp, and that nothing else in the file changed. If anything is wrong, the build stops, says why and leaves the previous build as it was. This PC has to trust the authority that issued the certificate. Changing a signing choice asks for a rebuild. If the certificate expires or goes missing later, you can still test and publish the build you have.

The project only holds the certificate's thumbprint. The certificate, its private key and any password stay in Windows, which asks for a PIN itself when the key needs one. Before you deploy, add the certificate to **Trusted Publishers** on your devices. Devices that only run signed scripts also need the publisher that signed PSAppDeployToolkit there. The Sandbox test runs the signed files but doesn't check their signatures.

**Tests in Windows Sandbox.** On **Build & test**, switch between **Build & outputs**, **Script signing**, **Sandbox test**, and **Publish**. Under **Sandbox test**, choose **Full lifecycle** to install, reinstall, repair when configured, and uninstall the package. When the install fails, the test skips the reinstall and repair and goes straight to the uninstall. Packwright checks exit codes, run time, logs, detection, Installed apps, shortcuts, pending restarts and anything left behind. Choose **Install as people see it** to review the dialogs. Results appear live beside the leftover analysis, with how long the test took. Select **Open the log** to read the toolkit log in your default viewer.

New EXE packages leave **Repair** empty. Add a vendor's repair command under **Deployment → Repair** if available. For Citrix Workspace, Sandbox skips an older duplicate repair command and reports reinstall code `40032` as “already up to date” only when detection passes. This leaves Intune return codes unchanged.

**Tests an upgrade from a previous version.** Under **Sandbox test**, choose **Upgrade from a previous version** and select the output folder of an earlier build. Packwright says what should happen, going by both versions and your upgrade rules. It installs the previous package first and checks that it's there, then installs this one over it and checks detection, the version in Installed apps, what became of the old version, the uninstall and leftovers from either version. If the previous package doesn't install, the test stops there. If the upgrade fails, the results say which version is still installed.

The previous package is shared with Windows Sandbox read-only from its own folder, so none of it ends up in the new `.intunewin`. A rebuild replaces a project's output, so use **Save as…** before you update the installer to keep the earlier package. The results name both packages and stay apart from the full lifecycle test: an upgrade test never moves a package to **Tested**, and nothing it finds is added to the uninstall unless you choose to.

![An upgrade test from Contoso Agent 2.3.0 to 2.4.1 in Windows Sandbox, with the checks for both versions](docs/images/upgrade-test.png)

**Finds the app's registry key.** An EXE installer doesn't say which registry key it will use, so detection starts with **Installed apps entry**: a script Packwright writes that finds the app by its name in the registry. A full lifecycle test sees the key the app really adds. If a newer version should use the same key, the results show it with **Use it for detection**, which switches to a built-in Intune registry rule for that version or later. The package you tested stays as it is until you switch. Then build and test it again.

![A finished test in Windows Sandbox that found the app's registry key, with the button that uses it for detection](docs/images/registry-entry.png)

**Knows when to rebuild.** Packwright records SHA-256 hashes of the installer, package folders and branding images as it builds. It watches for changes in file names, sizes and write times, then checks the contents again before you run a test or publish. Replacing an installer at the same path triggers a rebuild warning even if its size and timestamp are unchanged. So does changing whether, how or with which certificate the scripts are signed. Rebuild older projects once to enable these checks.

Each build has its own ID. You can still read previous Sandbox reports on **Build & test**, but only a successful test of the current build moves the package to **Tested**. Packwright checks the app definition, archive metadata, publish script and any referenced detection script or icon before it publishes.

**Keeps the previous build during a rebuild.** Packwright prepares the new files in a temporary folder alongside the old build, so leave space for both. You can stop the build while it prepares the files. If replacing them fails, Packwright tries to restore the previous files. A build stops straight away while Windows Sandbox or another program is using the package. When a build fails, the bar at the top says so on every page and takes you to the reason. Once the new build is in place, Packwright removes the app's earlier `.intunewin` archives and its Sandbox results that are no longer needed. It keeps the results of the current build, a test still running, the newest test of each kind and the test the removal remediation uses. Files of other apps in the same folder, and files Packwright didn't write, stay.

**Cleans up what the uninstall leaves behind.** Packwright separates the app's files, settings and extra installed apps from shared runtimes and changes Windows made. When a full lifecycle test finishes, the files, folders, registry keys, services and tasks the app left behind are added to the **Clean up leftovers** step in Post-Uninstall. Windows keeps the package locked while the sandbox is open, so close Windows Sandbox when you've finished with it and Packwright builds the package again. If you change the package first, build it yourself when you're ready. A later test adds only what's new. Other apps the install added, such as VDI plugins, stay a choice: add their uninstall from the results if you want it. The cleanup skips anything already gone. A folder or key named after the publisher, such as `Program Files\Contoso`, is only removed once nothing else is in it, on the PC and in each user's profile, because the publisher's other apps may use it. Packwright warns when an older project deletes one with everything in it. Turn the step off to stop Packwright adding to it. Test the new build to check the result.

![A full lifecycle test in Windows Sandbox, with what the app left behind added to the uninstall and the package built again](docs/images/test-results.png)

**Publishes to Intune.** On **Build & test → Publish**, select **Publish to Intune**. Packwright opens a PowerShell window that runs `Publish-IntuneApp.ps1` from the `Intune` folder: sign in as an Intune administrator there and follow the upload. When it finishes, Packwright records the app it created, with its app ID, in the project. Publishing doesn't change the package, so the build stays current. Publishing the same build again asks first, because it creates another app.

Once this project has published a version, the next build can supersede it. **Supersede it** is on by default: Intune then updates the earlier version on devices this version is assigned to, and Company Portal only offers this version. Turn on **Uninstall it first** when this installer doesn't update the earlier version in place. If the package already uninstalls older versions under **Deployment → Upgrade**, leave one of the two off. Intune ignores supersedence on devices the new version isn't assigned to. Turn on **Copy its assignments** to give it the earlier version's groups, filters and settings straight away. Available assignments then also update copies people installed from Company Portal. Intune links 11 versions at most. When the chain is full, the new version is published on its own, and the warning says what to change in Intune. Packwright looks for the earlier version in the tenant you sign in to. If it isn't there any more, the new version is published on its own, with a warning.

You can still run the script yourself: the **Publish** tab shows the command with the same options. Packwright records what it published the next time you open the tab, as long as you haven't rebuilt in between.

**Gets Windows Sandbox ready before each test.** On current Windows 11 builds, Smart App Control's check makes every Windows Installer package wait several minutes in Windows Sandbox while nothing happens ([microsoft/Windows-Sandbox#68](https://github.com/microsoft/Windows-Sandbox/issues/68)). Each Sandbox run turns that check off inside the sandbox, turns off Microsoft Defender's scanning of each file installers write, turns on Windows Installer logging, and installs and removes a small test package first. It then copies the package into the sandbox, as Intune copies it to a device, so the runs don't read every file from your PC again. If the test package doesn't install, the run stops and says the problem is the sandbox rather than the package. Afterwards the logs every installer wrote, Windows Installer's events and a transcript of the run are in the results' `Logs` folder. Nothing outside the sandbox is changed.

## Requirements

| To | You need |
| --- | --- |
| Create and build packages | 64-bit Windows 10 or 11 (x64) |
| Sign scripts (optional) | A code-signing certificate with its private key in your personal certificates, from an authority this PC trusts |
| Test in Windows Sandbox | Windows 10 or 11 Pro, Enterprise or Education with Windows Sandbox turned on |
| Publish to Intune | The Microsoft.Graph.Authentication PowerShell module 2.34.0 or later and an Intune administrator account. No app registration or tenant ID |
| Publish the removal remediation | The same module and account |
| Build from source | Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) |

Packwright builds with PSAppDeployToolkit 4 (including 4.1 stable, 4.2 release candidates and newer 4.x releases). Every build uses the default version in **Settings**, and Packwright reads commands and parameters directly from the installed toolkit when checking your steps. To switch versions, select **Download from GitHub** (turn on **Include release candidates and pre-releases** to see release candidates), or add a `.zip` or `.7z` template archive or extracted template folder, then select **Make default**.

## Getting started

1. Choose or drop an installer on **Start**. Check the app details on **Overview** and follow any prompts to fix issues.
2. If you need PSAppDeployToolkit, select **Download toolkit** on **Start** or **Overview** for the latest stable release, or **Use a local copy** to import a `.zip`, `.7z` or folder (or enable pre-releases in **Settings**).
3. Select **Save and build** in the top bar. Choose where to save your `.pwproj` file the first time. Later, the same button saves your edits before rebuilding. For example, saving `Agent.pwproj` creates the package in `Output/Agent` beside the project. You can change the destination on **Build & test**.
4. When the build finishes, open the `.intunewin` folder or select **Test in Sandbox** to run a full lifecycle check on **Build & test → Sandbox test**. Review the results before publishing.
5. Switch to **Build & test → Publish** and select **Publish to Intune**. Sign in as an Intune administrator in the PowerShell window that opens and follow the upload. Check the new app in Intune.

For a direct MSI with a valid version, detection checks the product code and requires that version or newer. Clear **Also check the version** on **Intune & detection** to use the product code alone. New packages run as System by default. Installers that only install for one person, such as Squirrel apps and per-user WiX bundles, run as the signed-in user. Changing **Install as** on **Overview** or **Intune & detection** also updates **Needs administrator rights** in **App details**. Packwright flags a signed-in user install if the MSI step still specifies `ALLUSERS=1`.

New projects use the author from **Settings**, the creation date and script version `1.0.0`. Imported scripts keep their existing author, date and valid version. Older projects still open: any icon saved previously on Intune or toolkit settings carries over into **App details**. If a project had separate Company Portal details, review **App details** before rebuilding. Saving the project drops the old overrides and manual publication status.

Packwright stores paths to files, folders and branding images inside the project folder as relative paths. Move the whole folder to share those files with the project. **Save as…** in the package menu or on **Overview** creates a project that still points to the original files. It doesn't copy them.

If a source moves, open **Installer & files → Package files**, select the missing item and choose **Locate file** or **Locate folder**. Pick the original item under the same name to keep its destination and deployment steps. If you already moved it back, use the refresh button to check again.

## What a build contains

| Folder | Contents |
| --- | --- |
| `Package` | The toolkit with your `Invoke-AppDeployToolkit.ps1`, your files in `Files` and `SupportFiles`, and your toolkit settings. Run `Invoke-AppDeployToolkit.exe` to deploy. |
| `Intune` | The `.intunewin` file, the detection script, `IntuneApp.json`, `Publish-IntuneApp.ps1` and a summary of the app's Intune settings. After publishing, `Publish-Result.json` names the app it created. |
| `Sandbox` | `Test-Lifecycle.wsb`, `Test-Interactive.wsb`, the scripts they run, the detection test and the small package that checks the sandbox can install apps. Each test writes its results and logs to `Sandbox\Results`. An upgrade test adds `Test-Upgrade.wsb`, its script and a `Previous` folder with the earlier package's detection test, but not its installer. |
| `Remediation` | Every build includes `Detect.ps1`, `Remediate.ps1`, `Publish-Remediation.ps1` and `README.txt` with the matching rules and Intune settings. |

To publish without Packwright, run the script from the `Intune` folder:

```powershell
.\Publish-IntuneApp.ps1
```

To supersede an earlier version, add its Intune app ID. Add `-UninstallPreviousVersion` to have Intune uninstall it first, and `-CopyAssignments` to copy its assignments:

```powershell
.\Publish-IntuneApp.ps1 -SupersedeAppId '5aebf22d-5389-427e-b2a2-a47f3947287a' -CopyAssignments
```

The publish scripts open the Windows sign-in window. Sign in as an Intune administrator. They use Microsoft Graph Command Line Tools, so you don't need an app registration or tenant ID. `Publish-IntuneApp.ps1` asks for the `DeviceManagementApps.ReadWrite.All` delegated permission, plus `DeviceManagementRBAC.Read.All` when the app has scope tags. `Publish-Remediation.ps1` asks for `DeviceManagementScripts.ReadWrite.All`, plus the same permission for scope tags. If the tenant hasn't allowed these yet, an administrator who can grant consent approves them at the first sign-in.

The script adds the app with the requirements set on **Intune & detection**, including the `WindowsBuild.ps1` requirement script that checks for Windows 11 24H2 or later, and the return codes listed under **Company Portal & runtime**. It's unassigned unless `-CopyAssignments` copies the earlier version's assignments. If the upload fails, it removes the unfinished app again. If only the supersedence or the copied assignments fail, it keeps the app and says what to finish in the Intune admin center.

## Building from source

```shell
git clone https://github.com/JordanIRL/packwright.git
cd packwright
dotnet build
dotnet test
dotnet run --project src/Packwright.WinUI
```

To create a build that runs without .NET installed:

```shell
dotnet publish src/Packwright.WinUI -c Release -r win-x64 -o publish/win-x64
```

The build is the single Packwright program with its licences beside it.

## Project layout

| Folder | Contents |
| --- | --- |
| `src/Packwright.Core` | Project model, installer analysis, script generation, import, validation, packaging and Sandbox reports |
| `src/Packwright.Presentation` | View models and app services |
| `src/Packwright.WinUI` | The desktop app, built with WinUI 3 and the Windows App SDK |
| `tests/Packwright.Core.Tests` | Tests that run against real toolkit files, test installers and presentation workflows |
| `tools/SandboxCheck` | Source of the small package that checks Windows Sandbox can install apps |

## Licence

Packwright is under the MIT License with the Commons Clause. You can use, change and share it for free, but you can't sell it, or charge for a product or service whose value comes entirely or mostly from it. See [LICENSE](LICENSE).

Third-party software keeps its own licences.

## Third-party software

Packwright uses the Windows App SDK (WinUI 3), TextMateSharp and other open-source components. Packages it builds contain PSAppDeployToolkit, licensed under the GNU Lesser General Public License 3.0. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Packwright isn't made by, or affiliated with, the PSAppDeployToolkit team.
