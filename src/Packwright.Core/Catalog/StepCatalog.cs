using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Catalog;

/// <summary>
/// Every step type Packwright offers. Parameter names are checked against the PSAppDeployToolkit
/// command catalog (see <see cref="PsadtCommandCatalog"/>) by the unit tests.
/// </summary>
public static class StepCatalog
{
    private static readonly string[] PriorityClasses = ["", "Normal", "Idle", "High", "RealTime", "BelowNormal", "AboveNormal"];
    private static readonly string[] WindowStyles = ["", "Normal", "Hidden", "Minimized", "Maximized"];
    private static readonly string[] DialogPositions = ["", "Default", "TopLeft", "Top", "TopRight", "TopCenter", "Center", "BottomLeft", "Bottom", "BottomRight", "BottomCenter"];
    private static readonly string[] Alignments = ["", "Left", "Center", "Right"];
    private static readonly string[] RegistryTypes = ["", "String", "ExpandString", "DWord", "QWord", "MultiString", "Binary", "None"];
    private static readonly string[] EnvironmentTargets = ["Machine", "User", "Process"];

    private static readonly Dictionary<string, StepDefinition> ById;

    public static IReadOnlyList<StepDefinition> All { get; }

    static StepCatalog()
    {
        All = Build();
        ById = All.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
    }

    public static StepDefinition? Find(string id) => ById.TryGetValue(id, out var d) ? d : null;

    public static StepDefinition Get(string id) => Find(id) ?? throw new KeyNotFoundException($"Unknown step type '{id}'.");

    /// <summary>Creates a step pre-filled with the definition's default values.</summary>
    public static Step Create(string id, IDictionary<string, string>? values = null)
    {
        var def = Get(id);
        var step = new Step(id);
        foreach (var f in def.Fields.Where(f => !string.IsNullOrEmpty(f.DefaultValue)))
        {
            step.Values[f.Name] = f.DefaultValue;
        }

        if (values is not null)
        {
            foreach (var kv in values)
            {
                step.Values[kv.Key] = kv.Value;
            }
        }

        return step;
    }

    // ---------------------------------------------------------------- field helpers

    private static FieldDefinition Text(string name, string label, string help = "", bool required = false, bool advanced = false, string placeholder = "", string? parameter = "", string defaultValue = "", string? minToolkitVersion = null, (string Field, string[] Values)? visibleWhen = null)
        => new() { Name = name, Label = label, Kind = FieldKind.Text, Help = help, Required = required, Advanced = advanced, Placeholder = placeholder, Parameter = parameter == "" ? name : parameter, DefaultValue = defaultValue, MinToolkitVersion = minToolkitVersion, VisibleWhen = visibleWhen };

    private static FieldDefinition Multi(string name, string label, string help = "", bool required = false, bool advanced = false, string placeholder = "", string? parameter = "", string? minToolkitVersion = null)
        => new() { Name = name, Label = label, Kind = FieldKind.MultiLine, Help = help, Required = required, Advanced = advanced, Placeholder = placeholder, Parameter = parameter == "" ? name : parameter, MinToolkitVersion = minToolkitVersion };

    private static FieldDefinition PathF(string name, string label, string help = "", bool required = false, bool advanced = false, string placeholder = "", string? parameter = "", string? minToolkitVersion = null, (string Field, string[] Values)? visibleWhen = null)
        => new() { Name = name, Label = label, Kind = FieldKind.Path, Help = help, Required = required, Advanced = advanced, Placeholder = placeholder, Parameter = parameter == "" ? name : parameter, MinToolkitVersion = minToolkitVersion, VisibleWhen = visibleWhen };

    private static FieldDefinition Reg(string name, string label, string help = "", bool required = false, string placeholder = "HKLM:\\SOFTWARE\\Vendor\\App", string? parameter = "")
        => new() { Name = name, Label = label, Kind = FieldKind.RegistryPath, Help = help, Required = required, Placeholder = placeholder, Parameter = parameter == "" ? name : parameter };

    private static FieldDefinition File(string name, string label, string[] extensions, string help = "", bool required = false, bool advanced = false, string? parameter = "", string? minToolkitVersion = null)
        => new() { Name = name, Label = label, Kind = FieldKind.PackageFile, FileExtensions = extensions, Help = help, Required = required, Advanced = advanced, Parameter = parameter == "" ? name : parameter, MinToolkitVersion = minToolkitVersion };

    private static FieldDefinition Switch(string name, string label, string help = "", bool advanced = false, string? parameter = "", bool defaultOn = false, bool remembersOff = false, string? minToolkitVersion = null, (string Field, string[] Values)? visibleWhen = null)
        => new() { Name = name, Label = label, Kind = FieldKind.Switch, Help = help, Advanced = advanced, Parameter = parameter == "" ? name : parameter, DefaultValue = defaultOn ? "true" : string.Empty, RemembersOff = remembersOff, MinToolkitVersion = minToolkitVersion, VisibleWhen = visibleWhen };

    private static FieldDefinition Choice(string name, string label, string[] choices, string help = "", bool required = false, bool advanced = false, string defaultValue = "", string? parameter = "", string? minToolkitVersion = null)
        => new() { Name = name, Label = label, Kind = FieldKind.Choice, Choices = choices, Help = help, Required = required, Advanced = advanced, DefaultValue = defaultValue, Parameter = parameter == "" ? name : parameter, MinToolkitVersion = minToolkitVersion };

    private static FieldDefinition List(string name, string label, string help = "", bool required = false, bool advanced = false, string placeholder = "", string? parameter = "", string? minToolkitVersion = null)
        => new() { Name = name, Label = label, Kind = FieldKind.List, Help = help, Required = required, Advanced = advanced, Placeholder = placeholder, Parameter = parameter == "" ? name : parameter, MinToolkitVersion = minToolkitVersion };

    private static FieldDefinition Int(string name, string label, string help = "", bool advanced = false, string? parameter = "", string placeholder = "", string defaultValue = "", string? minToolkitVersion = null)
        => new() { Name = name, Label = label, Kind = FieldKind.Integer, Help = help, Advanced = advanced, Parameter = parameter == "" ? name : parameter, Placeholder = placeholder, DefaultValue = defaultValue, MinToolkitVersion = minToolkitVersion };

    private static FieldDefinition Seconds(string name, string label, string help = "", bool advanced = true, string? parameter = "")
        => new() { Name = name, Label = label, Kind = FieldKind.Seconds, Help = help, Advanced = advanced, Parameter = parameter == "" ? name : parameter, Placeholder = "seconds" };

    private static FieldDefinition GuidF(string name, string label, string help = "", bool advanced = false, string? parameter = "")
        => new() { Name = name, Label = label, Kind = FieldKind.Guid, Help = help, Advanced = advanced, Parameter = parameter == "" ? name : parameter, Placeholder = "{00000000-0000-0000-0000-000000000000}" };

    private static FieldDefinition CodeF(string name, string label, string help = "", bool required = false, bool advanced = false, string? parameter = "", string placeholder = "", (string Field, string[] Values)? visibleWhen = null, string? minToolkitVersion = null)
        => new() { Name = name, Label = label, Kind = FieldKind.Code, Help = help, Required = required, Advanced = advanced, Parameter = parameter == "" ? name : parameter, Placeholder = placeholder, VisibleWhen = visibleWhen, MinToolkitVersion = minToolkitVersion };

    private static FieldDefinition[] ExitCodeFields() =>
    [
        new() { Name = "SuccessExitCodes", Label = "Success exit codes", Kind = FieldKind.IntList, Parameter = "SuccessExitCodes", Advanced = true, Placeholder = "0, 1707", Help = "Replaces the success codes defined for the session (AppSuccessExitCodes)." },
        new() { Name = "RebootExitCodes", Label = "Reboot exit codes", Kind = FieldKind.IntList, Parameter = "RebootExitCodes", Advanced = true, Placeholder = "1641, 3010", Help = "Replaces the reboot codes defined for the session (AppRebootExitCodes)." },
        new() { Name = "IgnoreExitCodes", Label = "Ignore exit codes", Kind = FieldKind.CsvStrings, Parameter = "IgnoreExitCodes", Advanced = true, Placeholder = "1, 2 or *", Help = "Exit codes that are logged but never treated as a failure. Use * to ignore all." },
    ];

    private static string Name(Step s, string key) => System.IO.Path.GetFileName(s.Get(key).Replace('\\', '/'));

    private static string FirstLine(string value) => value.Split('\n').FirstOrDefault()?.Trim() ?? string.Empty;

    private static string Truncate(string value, int max = 70) => value.Length <= max ? value : value[..(max - 1)] + "…";

    // ---------------------------------------------------------------- catalog

    private static List<StepDefinition> Build() =>
    [
        new()
        {
            Id = "firewall-set",
            Title = "Add or update Windows Firewall rule",
            Category = StepCategories.System,
            Icon = "shield-check",
            Description = "Allow or block traffic for an installed program. Use a unique rule name and keep it across upgrades.",
            Keywords = "network port inbound outbound TCP UDP NetSecurity",
            Fields =
            [
                Text("RuleName", "Rule name", required: true, placeholder: "Contoso Agent inbound", help: "Use the same name in the removal step. Packwright adds its own prefix to the internal ID."),
                Text("Program", "Installed program", required: true, placeholder: @"%ProgramFiles%\Contoso\Agent.exe", help: "Enter the full .exe path on the device. Windows environment variables are supported."),
                Choice("Direction", "Direction", ["Inbound", "Outbound"], defaultValue: "Inbound"),
                Choice("Action", "Action", ["Allow", "Block"], defaultValue: "Allow"),
                Choice("Profile", "Network profile", ["Domain", "Private", "Public", "Domain,Private", "Any"], defaultValue: "Domain"),
                Choice("Protocol", "Protocol", ["TCP", "UDP"], defaultValue: "TCP"),
                Text("Port", "Destination port", help: "Local for inbound, remote for outbound. Leave empty for any port.", placeholder: "443"),
                Choice("RemoteAddress", "Remote addresses", ["LocalSubnet", "Any"], defaultValue: "LocalSubnet"),
            ],
            Summarize = s => $"{s.Get("Action")} {s.Get("Direction")} {s.Get("Protocol")} · {s.Get("RuleName")}",
            Emit = FirewallRule.Emit,
        },
        new()
        {
            Id = "firewall-remove",
            Title = "Remove Windows Firewall rule",
            Category = StepCategories.System,
            Icon = "shield-check",
            Description = "Remove a rule created by Packwright. A missing rule is already clean.",
            Keywords = "network firewall cleanup uninstall NetSecurity",
            Fields = [Text("RuleName", "Rule name", required: true, placeholder: "Contoso Agent inbound", help: "Enter the same name as the add or update step.")],
            Summarize = s => $"Remove firewall rule {s.Get("RuleName")}",
            Emit = FirewallRule.Emit,
        },
        // ============================================================ Install & uninstall
        new()
        {
            Id = "msi",
            Title = "Windows Installer (MSI)",
            Category = StepCategories.Install,
            Icon = "package",
            Command = "Start-ADTMsiProcess",
            Description = "Install, uninstall, repair or patch with msiexec. Logging, silent switches and 'already installed' checks are handled by the toolkit.",
            Keywords = "msiexec msi mst transform product code",
            Fields =
            [
                Choice("Action", "Action", ["Install", "Uninstall", "Repair", "Patch", "ActiveSetup"], required: true, defaultValue: "Install", help: "What msiexec should do."),
                File("FilePath", "MSI file", [".msi", ".msp"], help: "A file name is looked up in the package Files folder. Leave empty and use Product code to target an installed product."),
                GuidF("ProductCode", "Product code", help: "Uninstall or repair an installed product by its product code instead of a file."),
                List("Transforms", "Transforms (.mst)", help: "One per line. File names are looked up next to the MSI."),
                Text("AdditionalArgumentList", "Extra properties", placeholder: "PROPERTY=Value OTHER=1", help: "Appended to the toolkit's default msiexec arguments (REBOOT=ReallySuppress /QN)."),
                Text("ArgumentList", "Replace default arguments", advanced: true, help: "Replaces the default msiexec arguments from config.psd1 entirely."),
                List("Patches", "Patches (.msp)", advanced: true, help: "One per line. Applied during the install."),
                Text("LogFileName", "Log file name", advanced: true, help: "Overrides the generated msiexec log file name."),
                Choice("RepairMode", "Repair mode", ["", "Repair", "Reinstall"], advanced: true, help: "Repair runs /f, Reinstall runs a full reinstall."),
                Switch("RepairFromSource", "Repair from source", advanced: true),
                Switch("SkipMSIAlreadyInstalledCheck", "Skip 'already installed' check", advanced: true),
                Switch("IncludeUpdatesAndHotfixes", "Include updates and hotfixes", advanced: true, help: "Also match updates when resolving the product code."),
                Switch("SecureArgumentList", "Hide arguments in the log", advanced: true),
                Switch("NoWait", "Don't wait for msiexec to finish", advanced: true),
                PathF("WorkingDirectory", "Working directory", advanced: true),
                Choice("PriorityClass", "Process priority", PriorityClasses, advanced: true),
                .. ExitCodeFields(),
            ],
            Summarize = s =>
            {
                var target = s.Has("FilePath") ? Name(s, "FilePath") : s.Has("ProductCode") ? s.Get("ProductCode") : "(choose an MSI)";
                var mst = Ps.SplitList(s.Get("Transforms")).Select(System.IO.Path.GetFileName).ToList();
                return $"{s.Get("Action").DefaultIfEmpty("Install")} {target}" + (mst.Count > 0 ? $" with {string.Join(", ", mst)}" : string.Empty);
            },
        },
        new()
        {
            Id = "msi-user",
            Title = "Windows Installer (MSI) as user",
            Category = StepCategories.Install,
            Icon = "person",
            Command = "Start-ADTMsiProcessAsUser",
            Description = "Install, uninstall or repair a per-user MSI in the signed-in user's context.",
            Keywords = "msiexec msi mst per-user user context as user",
            Fields =
            [
                Choice("Action", "Action", ["Install", "Uninstall", "Repair", "Patch", "ActiveSetup"], required: true, defaultValue: "Install", help: "What msiexec should do."),
                File("FilePath", "MSI file", [".msi", ".msp"], help: "A file name is looked up in the package Files folder. Leave empty and use Product code to target an installed product."),
                GuidF("ProductCode", "Product code", help: "Uninstall or repair an installed product by its product code instead of a file."),
                List("Transforms", "Transforms (.mst)", help: "One per line. File names are looked up next to the MSI."),
                Text("AdditionalArgumentList", "Extra properties", placeholder: "PROPERTY=Value", help: "Appended to the toolkit's default msiexec arguments."),
                Text("ArgumentList", "Replace default arguments", advanced: true),
                Text("Username", "User (DOMAIN\\user)", advanced: true, help: "Defaults to the signed-in user."),
                Switch("UseHighestAvailableToken", "Use highest available token", advanced: true),
                Switch("ContinueWhenNoUserLoggedOn", "Skip silently if nobody is signed in", advanced: true, minToolkitVersion: "4.2"),
                Text("LogFileName", "Log file name", advanced: true),
                Switch("SkipMSIAlreadyInstalledCheck", "Skip 'already installed' check", advanced: true),
                Switch("SecureArgumentList", "Hide arguments in the log", advanced: true),
                Switch("NoWait", "Don't wait for msiexec to finish", advanced: true),
                .. ExitCodeFields(),
            ],
            Summarize = s =>
            {
                var target = s.Has("FilePath") ? Name(s, "FilePath") : s.Has("ProductCode") ? s.Get("ProductCode") : "(choose an MSI)";
                return $"{s.Get("Action").DefaultIfEmpty("Install")} {target} as the user";
            },
        },
        new()
        {
            Id = "exe",
            Title = "Run installer or program",
            Category = StepCategories.Install,
            Icon = "play",
            Command = "Start-ADTProcess",
            Description = "Run a setup.exe, script or any program and check its exit code.",
            Keywords = "exe setup execute process start silent switches",
            Fields =
            [
                File("FilePath", "Program", [".exe", ".cmd", ".bat", ".ps1", ".vbs"], required: true, help: "A file name is looked up in the package Files folder. Full paths and variables such as $envProgramFiles also work."),
                Text("ArgumentList", "Arguments", placeholder: "/S", help: "Command-line arguments, for example the installer's silent switches."),
                PathF("WorkingDirectory", "Working directory", advanced: true, help: "Defaults to the package Files folder."),
                Choice("WindowStyle", "Window style", WindowStyles, advanced: true, help: "Can't be combined with 'No window'."),
                Switch("CreateNoWindow", "No window", advanced: true, help: "Run console programs without a window and capture their output in the log."),
                Switch("UseShellExecute", "Use shell execute", advanced: true),
                Switch("WaitForMsiExec", "Wait for other MSI installs first", advanced: true),
                Seconds("MsiExecWaitTime", "Max wait for msiexec", help: "Used with 'Wait for other MSI installs first'."),
                Seconds("Timeout", "Timeout", help: "Stop waiting after this many seconds."),
                Switch("NoTerminateOnTimeout", "Leave the process running on timeout", advanced: true),
                Switch("WaitForChildProcesses", "Wait for child processes", advanced: true, help: "Useful for bootstrappers that start the real installer and exit."),
                Switch("KillChildProcessesWithParent", "Kill child processes with parent", advanced: true),
                Switch("SecureArgumentList", "Hide arguments in the log", advanced: true),
                Switch("NoWait", "Don't wait for the program to finish", advanced: true),
                Choice("PriorityClass", "Process priority", PriorityClasses, advanced: true),
                .. ExitCodeFields(),
            ],
            Summarize = s => $"Run {Name(s, "FilePath").DefaultIfEmpty("(choose a program)")} {s.Get("ArgumentList")}".Trim(),
        },
        new()
        {
            Id = "exe-user",
            Title = "Run program as the signed-in user",
            Category = StepCategories.Install,
            Icon = "person",
            Command = "Start-ADTProcessAsUser",
            Description = "Run something in the context of the user who is signed in, for example per-user configuration.",
            Keywords = "user context hkcu per-user as user",
            Fields =
            [
                PathF("FilePath", "Program", required: true, help: "Use a full path or a toolkit variable; the user can't see the package's temporary folder."),
                Text("ArgumentList", "Arguments"),
                PathF("WorkingDirectory", "Working directory", advanced: true),
                Text("Username", "User (DOMAIN\\user)", advanced: true, help: "Defaults to the active console user."),
                Choice("WindowStyle", "Window style", WindowStyles, advanced: true),
                Switch("CreateNoWindow", "No window", advanced: true),
                Switch("UseHighestAvailableToken", "Use highest available token", advanced: true),
                Switch("InheritEnvironmentVariables", "Inherit environment variables", advanced: true),
                Switch("ExpandEnvironmentVariables", "Expand environment variables", advanced: true),
                Switch("WaitForChildProcesses", "Wait for child processes", advanced: true),
                Switch("ContinueWhenNoUserLoggedOn", "Skip silently if nobody is signed in", advanced: true, minToolkitVersion: "4.2"),
                Seconds("Timeout", "Timeout"),
                Switch("NoWait", "Don't wait for the program to finish", advanced: true),
                .. ExitCodeFields(),
            ],
            Summarize = s => $"Run {Name(s, "FilePath").DefaultIfEmpty("(program)")} as the user {s.Get("ArgumentList")}".Trim(),
        },
        new()
        {
            Id = "msp",
            Title = "Apply MSI patch (MSP)",
            Category = StepCategories.Install,
            Icon = "bandage",
            Command = "Start-ADTMspProcess",
            Description = "Apply a Windows Installer patch if the product it targets is installed.",
            Keywords = "patch msp update",
            Fields =
            [
                File("FilePath", "Patch file", [".msp"], required: true),
                Text("AdditionalArgumentList", "Extra properties", placeholder: "PROPERTY=Value"),
                Text("LogFileName", "Log file name", advanced: true),
                Switch("SecureArgumentList", "Hide arguments in the log", advanced: true),
                Switch("NoWait", "Don't wait for msiexec to finish", advanced: true),
                .. ExitCodeFields(),
            ],
            Summarize = s => $"Apply patch {Name(s, "FilePath").DefaultIfEmpty("(choose an MSP)")}",
        },
        new()
        {
            Id = "msp-user",
            Title = "Apply MSI patch (MSP) as user",
            Category = StepCategories.Install,
            Icon = "person",
            Command = "Start-ADTMspProcessAsUser",
            Description = "Apply a Windows Installer patch (.msp) in the signed-in user's context.",
            Keywords = "patch msp update per-user user context as user",
            Fields =
            [
                File("FilePath", "Patch file", [".msp"], required: true),
                Text("AdditionalArgumentList", "Extra properties", placeholder: "PROPERTY=Value"),
                Text("Username", "User (DOMAIN\\user)", advanced: true, help: "Defaults to the signed-in user."),
                Switch("UseHighestAvailableToken", "Use highest available token", advanced: true),
                Switch("ContinueWhenNoUserLoggedOn", "Skip silently if nobody is signed in", advanced: true, minToolkitVersion: "4.2"),
                Text("LoggingOptions", "msiexec logging options", advanced: true, placeholder: "/L*V"),
                Text("LogFileName", "Log file name", advanced: true),
                Switch("NoWait", "Don't wait for msiexec to finish", advanced: true),
                .. ExitCodeFields(),
            ],
            Summarize = s => $"Apply patch {Name(s, "FilePath").DefaultIfEmpty("(choose an MSP)")} as the user",
        },
        new()
        {
            Id = "new-mst",
            Title = "Create MSI transform (.mst)",
            Category = StepCategories.Install,
            Icon = "package",
            Command = "New-ADTMsiTransform",
            Description = "Generate a new .mst transform file from an MSI and a list of MSI properties before installing.",
            Keywords = "mst transform msi property generate create",
            Fields =
            [
                File("MsiPath", "Source MSI file", [".msi"], required: true, help: "A file name is expanded from the package Files folder, or enter a full path."),
                PathF("NewTransformPath", "Output .mst path", placeholder: "$($adtSession.DirFiles)\\custom.mst", help: "Leave empty to create the .mst next to the MSI."),
                Multi("TransformProperties", "Properties (KEY=Value, one per line)", required: true, placeholder: "ALLUSERS=1\nREBOOT=ReallySuppress", help: "One KEY=Value pair per line."),
                File("ApplyTransformPath", "Base transform to build on (.mst)", [".mst"], help: "Optional existing .mst to start from.", advanced: true),
            ],
            Summarize = s => $"Create transform for {Name(s, "MsiPath").DefaultIfEmpty("(MSI)")}",
            BuildParameters = BuildNewMstParameters,
            Emit = s => StepEmitter.FormatCall("New-ADTMsiTransform", BuildNewMstParameters(s), "mstParams"),
        },
        new()
        {
            Id = "uninstall-app",
            Title = "Uninstall application by name",
            Category = StepCategories.Install,
            Icon = "trash",
            Command = "Uninstall-ADTApplication",
            Description = "Find installed apps in 'Installed apps' by name or product code and uninstall them silently. Ideal for removing older versions before an upgrade.",
            Keywords = "remove uninstall old version upgrade cleanup",
            Fields =
            [
                List("Name", "Application name", placeholder: "Contoso Agent", help: "One per line. Matched against the display name in Installed apps."),
                Choice("NameMatch", "Match", ["", "Contains", "Exact", "Wildcard", "Regex"], help: "Contains is the default."),
                List("ProductCode", "Product codes", advanced: true, help: "One per line. Use instead of, or together with, the name."),
                Choice("ApplicationType", "Installer type", ["", "All", "MSI", "EXE"], help: "Limit to MSI or EXE based installs."),
                Text("ArgumentList", "Uninstaller arguments", placeholder: "/S", help: "Silent switches for EXE uninstallers (for MSI, replaces the default arguments)."),
                Text("AdditionalArgumentList", "Additional arguments", advanced: true),
                CodeF("FilterScript", "Filter script", advanced: true, placeholder: "$_.Publisher -match 'Contoso'", help: "A Where-Object style filter evaluated for each installed app ($_)."),
                Switch("IncludeUpdatesAndHotfixes", "Include updates and hotfixes", advanced: true),
                Switch("Force", "Include hidden or system components", advanced: true, minToolkitVersion: "4.2", help: "Also match entries marked SystemComponent or NoRemove in the registry."),
                Switch("ForceUninstallString", "Use the app's own uninstall command", advanced: true, minToolkitVersion: "4.2", help: "Run the registered UninstallString instead of msiexec even for MSI installs."),
                Text("LoggingOptions", "msiexec logging options", advanced: true, placeholder: "/L*V"),
                Text("LogFileName", "Log file name", advanced: true),
                Switch("WaitForChildProcesses", "Wait for child processes", advanced: true),
                Switch("WaitUntilRemoved", "Wait until the app is gone", advanced: true, parameter: null, remembersOff: true, help: "Some uninstallers end while the app is still being removed. This waits up to 5 minutes for it to leave Installed apps."),
                .. ExitCodeFields(),
            ],
            Follow = WaitUntilRemovedLines,
            Summarize = s =>
            {
                var names = Ps.SplitList(s.Get("Name")).ToList();
                var codes = Ps.SplitList(s.Get("ProductCode")).ToList();
                var what = names.Count > 0 ? string.Join(", ", names.Select(n => $"\"{n}\"")) : codes.Count > 0 ? string.Join(", ", codes) : s.Has("FilterScript") ? "apps matching a filter" : "(choose an app)";
                var type = s.Get("ApplicationType") is { Length: > 0 } t and not "All" ? $" ({t})" : string.Empty;
                return $"Uninstall {what}{type}";
            },
        },
        new()
        {
            Id = "msix-install",
            Title = "Provision MSIX / AppX package",
            Category = StepCategories.Install,
            Icon = "box",
            Description = "Provision an MSIX or AppX package for every user on the device (Add-AppxProvisionedPackage).",
            Keywords = "msix appx appxbundle store provisioned",
            Fields =
            [
                File("PackagePath", "Package", [".msix", ".msixbundle", ".appx", ".appxbundle"], required: true, parameter: null),
                List("Dependencies", "Dependency packages", help: "One file name per line, from the Files folder.", parameter: null),
                File("LicensePath", "Licence file", [".xml"], help: "Leave empty to provision without a licence (-SkipLicense).", parameter: null),
            ],
            Summarize = s => $"Provision {Name(s, "PackagePath").DefaultIfEmpty("(choose a package)")} for all users",
            Emit = s =>
            {
                var lines = new List<string>
                {
                    $"$appxParams = @{{ Online = $true; PackagePath = {FilesPath(s.Get("PackagePath"))} }}",
                };
                var deps = Ps.SplitList(s.Get("Dependencies")).ToList();
                if (deps.Count > 0)
                {
                    lines.Add($"$appxParams.DependencyPackagePath = @({string.Join(", ", deps.Select(FilesPath))})");
                }

                lines.Add(s.Has("LicensePath")
                    ? $"$appxParams.LicensePath = {FilesPath(s.Get("LicensePath"))}"
                    : "$appxParams.SkipLicense = $true");
                lines.Add($"Write-ADTLogEntry -Message \"Provisioning package [$($appxParams.PackagePath)].\"");
                lines.Add("$null = Add-AppxProvisionedPackage @appxParams");
                return lines;
            },
        },
        new()
        {
            Id = "msix-remove",
            Title = "Remove MSIX / AppX package",
            Category = StepCategories.Install,
            Icon = "trash",
            Description = "Remove a provisioned package and uninstall it for every user.",
            Keywords = "msix appx remove deprovision store",
            Fields =
            [
                Text("PackageName", "Package name", required: true, placeholder: "Contoso.App", parameter: null, help: "The package identity name, without version or publisher ID."),
            ],
            Summarize = s => $"Remove package {s.Get("PackageName").DefaultIfEmpty("(name)")} for all users",
            Emit = s =>
            {
                var name = Ps.Quote(s.Get("PackageName"));
                return
                [
                    $"Write-ADTLogEntry -Message {Ps.SingleQuote($"Removing package [{s.Get("PackageName")}] for all users.")}",
                    $"Get-AppxProvisionedPackage -Online | Where-Object {{ $_.DisplayName -eq {name} }} | ForEach-Object {{ $null = Remove-AppxProvisionedPackage -Online -PackageName $_.PackageName -AllUsers }}",
                    $"Get-AppxPackage -AllUsers -Name {name} | Remove-AppxPackage -AllUsers",
                ];
            },
        },
        new()
        {
            Id = "msu",
            Title = "Install Windows updates (MSU) from folder",
            Category = StepCategories.Install,
            Icon = "download",
            Command = "Install-ADTMSUpdates",
            Description = "Install every .msu and .msp in a folder that isn't already installed.",
            Keywords = "kb hotfix msu update",
            Fields =
            [
                PathF("Directory", "Folder", required: true, placeholder: "$($adtSession.DirFiles)\\Updates"),
            ],
            Summarize = s => $"Install updates from {s.Get("Directory").DefaultIfEmpty("(folder)")}",
        },

        // ============================================================ Files & folders
        new()
        {
            Id = "copy-file",
            Title = "Copy files",
            Category = StepCategories.Files,
            Icon = "copy",
            Command = "Copy-ADTFile",
            Description = "Copy files or folders, for example configuration files from SupportFiles to Program Files.",
            Keywords = "copy file folder robocopy",
            Fields =
            [
                List("Path", "Source", required: true, placeholder: "$($adtSession.DirSupportFiles)\\settings.xml", help: "One per line. Wildcards are allowed."),
                PathF("Destination", "Destination folder", required: true, placeholder: "$envProgramFiles\\Contoso"),
                Switch("Recurse", "Include sub-folders"),
                Switch("Flatten", "Flatten folder structure", advanced: true),
                Switch("NoClobber", "Keep existing files (don't overwrite)", advanced: true, minToolkitVersion: "4.2"),
                Switch("ContinueFileCopyOnError", "Keep copying if a file fails", advanced: true),
                Choice("FileCopyMode", "Copy engine", ["", "Native", "Robocopy"], advanced: true),
                Text("RobocopyParams", "Robocopy parameters", advanced: true, help: "Replaces the default robocopy parameters."),
                Text("RobocopyAdditionalParams", "Extra robocopy parameters", advanced: true),
            ],
            Summarize = s => $"Copy {string.Join(", ", Ps.SplitList(s.Get("Path")).Select(System.IO.Path.GetFileName)).DefaultIfEmpty("(files)")} to {s.Get("Destination").DefaultIfEmpty("(destination)")}",
        },
        new()
        {
            Id = "remove-file",
            Title = "Delete files",
            Category = StepCategories.Files,
            Icon = "trash",
            Command = "Remove-ADTFile",
            Description = "Delete files, for example leftover shortcuts or logs.",
            Keywords = "delete remove file shortcut lnk",
            Fields =
            [
                List("Path", "Files", required: true, placeholder: "$envCommonDesktop\\Contoso.lnk", help: "One per line. Wildcards are allowed."),
                Switch("Recurse", "Include sub-folders"),
            ],
            Summarize = s => $"Delete {string.Join(", ", Ps.SplitList(s.Get("Path"))).DefaultIfEmpty("(files)")}",
        },
        new()
        {
            Id = "new-folder",
            Title = "Create folder",
            Category = StepCategories.Files,
            Icon = "folder-add",
            Command = "New-ADTFolder",
            Description = "Create a folder (and any missing parents).",
            Keywords = "mkdir directory create folder",
            Fields = [PathF("LiteralPath", "Folder", required: true, placeholder: "$envProgramData\\Contoso")],
            Summarize = s => $"Create folder {s.Get("LiteralPath").DefaultIfEmpty("(path)")}",
        },
        new()
        {
            Id = "remove-folder",
            Title = "Delete folder",
            Category = StepCategories.Files,
            Icon = "folder-remove",
            Command = "Remove-ADTFolder",
            Description = "Delete a folder and its contents.",
            Keywords = "rmdir delete remove directory folder",
            Fields =
            [
                PathF("Path", "Folder", required: true, placeholder: "$envProgramFiles\\Contoso"),
                Switch("DisableRecursion", "Only delete if empty of sub-folders", advanced: true),
                Switch("OnlyIfEmpty", "Only delete if completely empty", advanced: true, minToolkitVersion: "4.2", help: "Skips the folder if it still contains any files or sub-folders."),
            ],
            Summarize = s => $"Delete folder {s.Get("Path").DefaultIfEmpty("(path)")}",
        },
        new()
        {
            Id = "remove-leftovers",
            Title = "Clean up leftovers",
            Category = StepCategories.Files,
            Icon = "trash",
            Description = "Delete folders, files, registry keys, services and scheduled tasks an app leaves behind after its uninstall, on the PC and in every user's profile. Anything already gone is skipped. Test results can fill this in for you.",
            Keywords = "leftovers cleanup clean up remove delete residue uninstall folder registry profile",
            Fields =
            [
                List("Folders", "Folders", parameter: null, placeholder: "$envProgramFiles\\Contoso\nC:\\ProgramData\\Contoso", help: "One per line. Each is deleted with everything in it."),
                List("Files", "Files", parameter: null, placeholder: "$envCommonDesktop\\Contoso.lnk", help: "One per line."),
                List("RegistryKeys", "Registry keys", parameter: null, placeholder: "HKLM:\\SOFTWARE\\Contoso", help: "One per line. Each is deleted with its sub-keys."),
                List("ProfilePaths", "In each user's profile", parameter: null, placeholder: "AppData\\Roaming\\Contoso", help: "Files or folders, one per line, relative to the profile folder. Removed from every user on the PC."),
                List("UserKeys", "In each user's registry (HKCU)", parameter: null, placeholder: "HKCU\\Software\\Contoso", help: "One per line. Removed from every user on the PC."),
                List("EmptyFolders", "Then delete these folders if they're empty", parameter: null, advanced: true, placeholder: "$envProgramFiles\\Contoso", help: "For a folder other apps may share, such as the vendor's folder in Program Files."),
                List("EmptyKeys", "Then delete these registry keys if they're empty", parameter: null, advanced: true, placeholder: "HKLM:\\SOFTWARE\\Contoso"),
                List("EmptyProfilePaths", "Then delete these folders in each user's profile if they're empty", parameter: null, advanced: true, placeholder: "AppData\\Roaming\\Contoso", help: "One per line, relative to the profile folder."),
                List("EmptyUserKeys", "Then delete these keys in each user's registry if they're empty", parameter: null, advanced: true, placeholder: "HKCU\\Software\\Contoso"),
                List("ChildlessKeys", "Then delete these registry keys if no other key is in them", parameter: null, advanced: true, placeholder: "HKLM:\\SOFTWARE\\Contoso", help: "Their own values go too. For the vendor's key when the app only leaves values there."),
                List("ChildlessUserKeys", "Then delete these keys in each user's registry if no other key is in them", parameter: null, advanced: true, placeholder: "HKCU\\Software\\Contoso"),
                List("Services", "Services", parameter: null, advanced: true, placeholder: "ContosoUpdater", help: "Service names, one per line. Each is stopped and deleted."),
                List("Tasks", "Scheduled tasks", parameter: null, advanced: true, placeholder: "\\Contoso\\Update", help: "Full task paths, one per line."),
            ],
            Summarize = s =>
            {
                var parts = new List<string>();
                void Count(string key, string one, string many)
                {
                    var n = Ps.SplitList(s.Get(key)).Count();
                    if (n > 0)
                    {
                        parts.Add(n == 1 ? $"1 {one}" : $"{n} {many}");
                    }
                }

                Count("Folders", "folder", "folders");
                Count("Files", "file", "files");
                Count("RegistryKeys", "registry key", "registry keys");
                Count("Services", "service", "services");
                Count("Tasks", "scheduled task", "scheduled tasks");
                var perUser = Ps.SplitList(s.Get("ProfilePaths")).Count() + Ps.SplitList(s.Get("UserKeys")).Count();
                if (perUser > 0)
                {
                    parts.Add(perUser == 1 ? "1 item in each user's profile" : $"{perUser} items in each user's profile");
                }

                if (parts.Count == 0)
                {
                    Count("EmptyFolders", "empty folder", "empty folders");
                    Count("EmptyKeys", "empty registry key", "empty registry keys");
                    Count("EmptyProfilePaths", "empty folder in each user's profile", "empty folders in each user's profile");
                    Count("EmptyUserKeys", "empty key in each user's registry", "empty keys in each user's registry");
                    Count("ChildlessKeys", "shared registry key", "shared registry keys");
                    Count("ChildlessUserKeys", "shared key in each user's registry", "shared keys in each user's registry");
                }

                return parts.Count == 0 ? "Clean up leftovers (add what to delete)" : $"Clean up leftovers: {JoinWords(parts)}";
            },
            Emit = LeftoverCleanupLines,
        },
        new()
        {
            Id = "copy-to-profiles",
            Title = "Copy files to every user profile",
            Category = StepCategories.Files,
            Icon = "people",
            Command = "Copy-ADTFileToUserProfiles",
            Description = "Copy files into each user's profile (AppData, Desktop, ...), including the default profile for new users.",
            Keywords = "appdata user profile per-user config",
            Fields =
            [
                List("Path", "Source", required: true, placeholder: "$($adtSession.DirSupportFiles)\\config.json"),
                Text("Destination", "Destination (inside the profile)", placeholder: "Contoso\\App"),
                Choice("BasePath", "Profile location", ["", "Profile", "AppData", "LocalAppData", "Desktop", "Documents", "StartMenu", "Temp", "OneDrive", "OneDriveCommercial"], defaultValue: "AppData"),
                Switch("Recurse", "Include sub-folders"),
                Switch("Flatten", "Flatten folder structure", advanced: true),
                Switch("NoClobber", "Keep existing files (don't overwrite)", advanced: true, minToolkitVersion: "4.2"),
                Switch("ExcludeDefaultUser", "Skip the default profile", advanced: true),
                List("ExcludeNTAccount", "Skip these accounts", advanced: true, placeholder: "CONTOSO\\svc-account"),
                Switch("IncludeSystemProfiles", "Include system profiles", advanced: true),
                Switch("IncludeServiceProfiles", "Include service profiles", advanced: true),
                Switch("ContinueFileCopyOnError", "Keep copying if a file fails", advanced: true),
            ],
            Summarize = s => $"Copy {string.Join(", ", Ps.SplitList(s.Get("Path")).Select(System.IO.Path.GetFileName)).DefaultIfEmpty("(files)")} to each user's {s.Get("BasePath").DefaultIfEmpty("profile")}" + (s.Has("Destination") ? $"\\{s.Get("Destination")}" : string.Empty),
        },
        new()
        {
            Id = "remove-from-profiles",
            Title = "Delete files from every user profile",
            Category = StepCategories.Files,
            Icon = "people",
            Command = "Remove-ADTFileFromUserProfiles",
            Description = "Delete files from each user's profile. Paths are relative to the profile root.",
            Keywords = "appdata user profile cleanup",
            Fields =
            [
                List("Path", "Paths inside the profile", required: true, placeholder: "AppData\\Roaming\\Contoso"),
                Switch("Recurse", "Include sub-folders"),
                Switch("ExcludeDefaultUser", "Skip the default profile", advanced: true),
                List("ExcludeNTAccount", "Skip these accounts", advanced: true),
                Switch("IncludeSystemProfiles", "Include system profiles", advanced: true),
                Switch("IncludeServiceProfiles", "Include service profiles", advanced: true),
            ],
            Summarize = s => $"Delete {string.Join(", ", Ps.SplitList(s.Get("Path"))).DefaultIfEmpty("(paths)")} from every profile",
        },
        new()
        {
            Id = "zip-files",
            Title = "Create zip archive",
            Category = StepCategories.Files,
            Icon = "archive",
            Command = "New-ADTZipFile",
            Description = "Compress files or folders into a .zip archive, for example to back up logs or user data.",
            Keywords = "zip archive compress backup",
            Fields =
            [
                List("Path", "Files or folders to zip", required: true, placeholder: "$envProgramData\\Contoso\\Logs", help: "One per line. Wildcards are allowed."),
                PathF("DestinationPath", "Output zip file", required: true, placeholder: "$envProgramData\\Contoso\\backup.zip"),
                Choice("CompressionLevel", "Compression", ["", "Optimal", "Fastest", "NoCompression"]),
                Switch("Force", "Overwrite existing zip file", defaultOn: true),
                Switch("Update", "Add to an existing zip file", advanced: true),
                Switch("RemoveSourceAfterArchiving", "Delete original files after zipping", advanced: true),
            ],
            Summarize = s => $"Zip to {Name(s, "DestinationPath").DefaultIfEmpty("(archive.zip)")}",
        },
        new()
        {
            Id = "mount-wim",
            Title = "Mount WIM image",
            Category = StepCategories.Files,
            Icon = "disc",
            Command = "Mount-ADTWimFile",
            Description = "Mount a .wim archive (useful for large multi-file installers) so later steps can read from it.",
            Keywords = "wim image mount archive dism",
            Fields =
            [
                File("ImagePath", "WIM file", [".wim"], required: true, help: "A file name is expanded from the package Files folder, or enter a full path."),
                PathF("Path", "Mount folder", required: true, placeholder: "$($adtSession.DirFiles)\\Mounted", help: "Empty folder where the image will be mounted."),
                Int("Index", "Image index", defaultValue: "1", help: "Usually 1. Clear this when selecting an image by name instead."),
                Text("Name", "Image name", advanced: true, help: "Select an image by name instead of index. Clear Image index when using this."),
                Switch("Force", "Mount even if the folder isn't empty", advanced: true),
            ],
            Summarize = s => $"Mount {Name(s, "ImagePath").DefaultIfEmpty("(WIM)")} at {s.Get("Path").DefaultIfEmpty("(folder)")}",
            BuildParameters = BuildMountWimParameters,
            Emit = s => StepEmitter.FormatCall("Mount-ADTWimFile", BuildMountWimParameters(s), "wimParams"),
        },
        new()
        {
            Id = "dismount-wim",
            Title = "Dismount WIM image",
            Category = StepCategories.Files,
            Icon = "disc",
            Command = "Dismount-ADTWimFile",
            Description = "Dismount a previously mounted .wim archive when installation finishes.",
            Keywords = "wim image dismount unmount archive",
            Fields =
            [
                PathF("Path", "Mount folder", required: true, placeholder: "$($adtSession.DirFiles)\\Mounted", help: "Folder where the WIM image was mounted."),
            ],
            Summarize = s => $"Dismount WIM at {s.Get("Path").DefaultIfEmpty("(folder)")}",
        },
        new()
        {
            Id = "cache-content",
            Title = "Cache package files locally",
            Category = StepCategories.Files,
            Icon = "archive",
            Command = "Copy-ADTContentToCache",
            Description = "Copy package files to the local cache folder so they stay available for repair or uninstall.",
            Keywords = "cache local copy files repair",
            Fields =
            [
                PathF("LiteralPath", "Cache folder", placeholder: "Leave empty for toolkit default", help: "Leave empty to use CachePath from config.psd1."),
                Choice("Content", "What to cache", ["", "Files", "SupportFiles", "Toolkit"], advanced: true, minToolkitVersion: "4.2", help: "Leave on Toolkit default to copy everything."),
            ],
            Summarize = s => s.Has("LiteralPath") ? $"Cache package files to {s.Get("LiteralPath")}" : "Cache package files locally",
        },
        new()
        {
            Id = "remove-cache",
            Title = "Remove cached package files",
            Category = StepCategories.Files,
            Icon = "archive",
            Command = "Remove-ADTContentFromCache",
            Description = "Delete package files previously copied to the local cache folder.",
            Keywords = "cache clean remove delete",
            Fields =
            [
                PathF("LiteralPath", "Cache folder", placeholder: "Leave empty for toolkit default", help: "Leave empty to use CachePath from config.psd1."),
            ],
            Summarize = s => s.Has("LiteralPath") ? $"Remove cached files from {s.Get("LiteralPath")}" : "Remove cached package files",
        },
        new()
        {
            Id = "permissions",
            Title = "Set file or folder permissions",
            Category = StepCategories.Files,
            Icon = "shield",
            Command = "Set-ADTItemPermission",
            Description = "Grant or remove NTFS permissions on a file or folder.",
            Keywords = "acl ntfs permission rights icacls",
            Fields =
            [
                PathF("LiteralPath", "File or folder", required: true, placeholder: "$envProgramData\\Contoso"),
                List("User", "Users or groups", required: true, placeholder: "BUILTIN\\Users", help: "One per line. Names or SIDs such as *S-1-5-32-545."),
                Choice("Permission", "Permission", ["FullControl", "Modify", "ReadAndExecute", "Read", "Write", "ListDirectory", "Traverse"], required: true, defaultValue: "Modify"),
                Choice("PermissionType", "Allow or deny", ["", "Allow", "Deny"]),
                Choice("Inheritance", "Inheritance", ["", "None", "ContainerInherit", "ObjectInherit", "ContainerInherit,ObjectInherit"], defaultValue: "ContainerInherit,ObjectInherit"),
                Choice("Propagation", "Propagation", ["", "None", "NoPropagateInherit", "InheritOnly"], advanced: true),
                Choice("Method", "Method", ["", "AddAccessRule", "SetAccessRule", "ResetAccessRule", "RemoveAccessRule", "RemoveAccessRuleAll", "RemoveAccessRuleSpecific"], advanced: true),
            ],
            Summarize = s => $"Grant {s.Get("Permission").DefaultIfEmpty("access")} on {s.Get("LiteralPath").DefaultIfEmpty("(path)")} to {string.Join(", ", Ps.SplitList(s.Get("User"))).DefaultIfEmpty("(users)")}",
        },

        // ============================================================ Registry
        new()
        {
            Id = "set-reg",
            Title = "Set registry value",
            Category = StepCategories.Registry,
            Icon = "registry",
            Command = "Set-ADTRegistryKey",
            Description = "Create a key, or set a value under it. Leave the value name empty to just create the key.",
            Keywords = "registry hklm reg add key value dword",
            Fields =
            [
                Reg("LiteralPath", "Key", required: true),
                Text("Name", "Value name", placeholder: "DisableUpdates"),
                Multi("Value", "Data", placeholder: "1"),
                Choice("Type", "Type", RegistryTypes, defaultValue: "String"),
                Switch("Wow6432Node", "Use the 32-bit registry view (WOW6432Node)", advanced: true),
                Text("SID", "User SID", advanced: true, help: "Write to this user's hive instead of HKCU."),
            ],
            Summarize = s => s.Has("Name")
                ? $"Set {s.Get("LiteralPath")}\\{s.Get("Name")} = {s.Get("Value")} ({s.Get("Type").DefaultIfEmpty("String")})"
                : $"Create key {s.Get("LiteralPath").DefaultIfEmpty("(key)")}",
            BuildParameters = s => RegistryParameters(s, includeValue: true).ToList(),
            Emit = s => [CommandLine("Set-ADTRegistryKey", RegistryParameters(s, includeValue: true))],
        },
        new()
        {
            Id = "remove-reg",
            Title = "Delete registry key or value",
            Category = StepCategories.Registry,
            Icon = "registry",
            Command = "Remove-ADTRegistryKey",
            Description = "Delete a registry value, or a whole key when no value name is given.",
            Keywords = "registry delete remove reg",
            Fields =
            [
                Reg("LiteralPath", "Key", required: true),
                Text("Name", "Value name", help: "Leave empty to delete the key."),
                Switch("Recurse", "Delete sub-keys too"),
                Switch("Wow6432Node", "Use the 32-bit registry view (WOW6432Node)", advanced: true),
                Text("SID", "User SID", advanced: true),
            ],
            Summarize = s => s.Has("Name") ? $"Delete value {s.Get("LiteralPath")}\\{s.Get("Name")}" : $"Delete key {s.Get("LiteralPath").DefaultIfEmpty("(key)")}",
        },
        new()
        {
            Id = "set-reg-allusers",
            Title = "Set registry value for every user (HKCU)",
            Category = StepCategories.Registry,
            Icon = "people",
            Description = "Write an HKEY_CURRENT_USER value into every user's hive, including the default profile for new users.",
            Keywords = "hkcu current user all users registry per-user",
            Fields =
            [
                Reg("LiteralPath", "Key (under HKCU)", required: true, placeholder: "HKCU\\Software\\Contoso\\App", parameter: null),
                Text("Name", "Value name", parameter: null),
                Multi("Value", "Data", parameter: null),
                Choice("Type", "Type", RegistryTypes, defaultValue: "String", parameter: null),
            ],
            Summarize = s => $"For every user: set {s.Get("LiteralPath")}\\{s.Get("Name")} = {s.Get("Value")}",
            Emit = s =>
            [
                "Invoke-ADTAllUsersRegistryAction -ScriptBlock {",
                "    " + CommandLine("Set-ADTRegistryKey", [("SID", "$_.SID"), .. RegistryParameters(s, includeValue: true)]),
                "}",
            ],
        },
        new()
        {
            Id = "remove-reg-allusers",
            Title = "Delete registry value for every user (HKCU)",
            Category = StepCategories.Registry,
            Icon = "people",
            Description = "Delete an HKEY_CURRENT_USER key or value from every user's hive.",
            Keywords = "hkcu current user all users registry cleanup",
            Fields =
            [
                Reg("LiteralPath", "Key (under HKCU)", required: true, placeholder: "HKCU\\Software\\Contoso\\App", parameter: null),
                Text("Name", "Value name", parameter: null, help: "Leave empty to delete the key."),
                Switch("Recurse", "Delete sub-keys too", parameter: null),
            ],
            Summarize = s => $"For every user: delete {s.Get("LiteralPath")}" + (s.Has("Name") ? $"\\{s.Get("Name")}" : string.Empty),
            Emit = s =>
            {
                Func<string, string> quote = s.GetBool("LiteralData") ? Ps.Literal : Ps.Quote;
                var p = new List<(string, string)> { ("SID", "$_.SID"), ("LiteralPath", quote(s.Get("LiteralPath"))) };
                if (s.Has("Name"))
                {
                    p.Add(("Name", quote(s.Get("Name"))));
                }

                if (s.GetBool("Recurse"))
                {
                    p.Add(("Recurse", string.Empty));
                }

                return ["Invoke-ADTAllUsersRegistryAction -ScriptBlock {", "    " + CommandLine("Remove-ADTRegistryKey", p), "}"];
            },
        },

        // ============================================================ Shortcuts
        new()
        {
            Id = "new-shortcut",
            Title = "Create shortcut",
            Category = StepCategories.Shortcuts,
            Icon = "link",
            Command = "New-ADTShortcut",
            Description = "Create a Start menu or desktop shortcut (.lnk or .url).",
            Keywords = "lnk start menu desktop icon shortcut",
            Fields =
            [
                PathF("LiteralPath", "Shortcut file", required: true, placeholder: "$envCommonStartMenuPrograms\\Contoso\\Contoso App.lnk"),
                PathF("TargetPath", "Target", required: true, placeholder: "$envProgramFiles\\Contoso\\App.exe"),
                Text("Arguments", "Arguments"),
                PathF("WorkingDirectory", "Start in"),
                PathF("IconLocation", "Icon file", advanced: true),
                Int("IconIndex", "Icon index", advanced: true),
                Text("Description", "Comment", advanced: true),
                Choice("WindowStyle", "Run", ["", "Normal", "Maximized", "Minimized"], advanced: true),
                Switch("RunAsAdmin", "Run as administrator", advanced: true),
                Text("Hotkey", "Shortcut key", advanced: true, placeholder: "CTRL+ALT+F"),
            ],
            Summarize = s => $"Create shortcut {Name(s, "LiteralPath").DefaultIfEmpty("(name)")} → {s.Get("TargetPath").DefaultIfEmpty("(target)")}",
        },
        new()
        {
            Id = "set-shortcut",
            Title = "Change existing shortcut",
            Category = StepCategories.Shortcuts,
            Icon = "link",
            Command = "Set-ADTShortcut",
            Description = "Update the target, arguments or icon of an existing shortcut.",
            Keywords = "lnk modify shortcut",
            Fields =
            [
                PathF("LiteralPath", "Shortcut file", required: true),
                PathF("TargetPath", "Target"),
                Text("Arguments", "Arguments"),
                PathF("WorkingDirectory", "Start in"),
                PathF("IconLocation", "Icon file", advanced: true),
                Int("IconIndex", "Icon index", advanced: true),
                Text("Description", "Comment", advanced: true),
                Choice("WindowStyle", "Run", ["", "Normal", "Maximized", "Minimized", "DontChange"], advanced: true),
                Switch("RunAsAdmin", "Run as administrator", advanced: true),
                Text("Hotkey", "Shortcut key", advanced: true),
            ],
            Summarize = s => $"Update shortcut {Name(s, "LiteralPath").DefaultIfEmpty("(shortcut)")}",
        },
        new()
        {
            Id = "remove-desktop-shortcut",
            Title = "Remove desktop shortcuts",
            Category = StepCategories.Shortcuts,
            Icon = "trash",
            Command = "Remove-ADTDesktopShortcut",
            MinToolkitVersion = "4.2",
            Description = "Remove unwanted desktop shortcuts created during installation or matching a filter.",
            Keywords = "desktop shortcut icon lnk clean remove",
            Fields =
            [
                Choice("Mode", "Which shortcuts to remove", ["Since install started", "Matching filter", "All desktop shortcuts"], required: true, defaultValue: "Since install started", parameter: null),
                Choice("Scope", "Desktop", ["", "AllUsersDesktop", "RunAsActiveUser"], help: "Toolkit default is the public desktop (AllUsersDesktop)."),
                CodeF("FilterScript", "Filter script", required: true, placeholder: "$_.Name -like 'Contoso*'", help: "PowerShell filter evaluated for each shortcut file ($_).", visibleWhen: ("Mode", ["Matching filter"])),
            ],
            Summarize = s => s.Get("Mode") switch
            {
                "Matching filter" => "Remove desktop shortcuts matching filter",
                "All desktop shortcuts" => "Remove all desktop shortcuts",
                _ => "Remove desktop shortcuts created during install",
            },
            BuildParameters = BuildRemoveDesktopShortcutParameters,
            Emit = s => StepEmitter.FormatCall("Remove-ADTDesktopShortcut", BuildRemoveDesktopShortcutParameters(s), "shortcutParams"),
        },

        // ============================================================ Services
        new()
        {
            Id = "stop-service",
            Title = "Stop service",
            Category = StepCategories.Services,
            Icon = "stop",
            Command = "Stop-ADTServiceAndDependencies",
            Description = "Stop a Windows service and the services that depend on it.",
            Keywords = "service stop sc",
            Fields =
            [
                Text("Name", "Service name", required: true, placeholder: "ContosoAgent"),
                Switch("SkipDependentServices", "Leave dependent services running", advanced: true),
                Seconds("PendingStatusWait", "Wait for pending status"),
            ],
            Summarize = s => $"Stop service {s.Get("Name").DefaultIfEmpty("(name)")}",
        },
        new()
        {
            Id = "start-service",
            Title = "Start service",
            Category = StepCategories.Services,
            Icon = "play",
            Command = "Start-ADTServiceAndDependencies",
            Description = "Start a Windows service and the services it depends on.",
            Keywords = "service start sc",
            Fields =
            [
                Text("Name", "Service name", required: true, placeholder: "ContosoAgent"),
                Switch("SkipDependentServices", "Don't start dependent services", advanced: true),
                Seconds("PendingStatusWait", "Wait for pending status"),
            ],
            Summarize = s => $"Start service {s.Get("Name").DefaultIfEmpty("(name)")}",
        },
        new()
        {
            Id = "service-startmode",
            Title = "Set service start type",
            Category = StepCategories.Services,
            Icon = "gear",
            Command = "Set-ADTServiceStartMode",
            Description = "Change how a service starts, for example disable an updater service.",
            Keywords = "service startup disabled automatic manual",
            Fields =
            [
                Text("Service", "Service name", required: true, placeholder: "ContosoUpdater"),
                Choice("StartMode", "Start type", ["Automatic", "Automatic (Delayed Start)", "Manual", "Disabled", "Boot", "System"], required: true, defaultValue: "Disabled"),
            ],
            Summarize = s => $"Set {s.Get("Service").DefaultIfEmpty("(service)")} to {s.Get("StartMode")}",
        },

        // ============================================================ System
        new()
        {
            Id = "set-env",
            Title = "Set environment variable",
            Category = StepCategories.System,
            Icon = "variable",
            Command = "Set-ADTEnvironmentVariable",
            Description = "Create or update a machine or user environment variable.",
            Keywords = "env path variable setx",
            Fields =
            [
                Text("Variable", "Name", required: true, placeholder: "CONTOSO_HOME"),
                Text("Value", "Value", required: true),
                Choice("Target", "Scope", EnvironmentTargets, defaultValue: "Machine"),
                Switch("Append", "Append to list (e.g. PATH)", advanced: true, minToolkitVersion: "4.2", help: "Adds the value to a semicolon-separated variable instead of replacing it."),
                Switch("Remove", "Remove from list (e.g. PATH)", advanced: true, minToolkitVersion: "4.2", help: "Removes the value from a semicolon-separated variable."),
                Switch("Expandable", "Expandable string (REG_EXPAND_SZ)", advanced: true, minToolkitVersion: "4.2", help: "Allows %VARIABLE% references inside the value."),
            ],
            Summarize = s => s.GetBool("Append")
                ? $"Append {s.Get("Value")} to %{s.Get("Variable")}% ({s.Get("Target").DefaultIfEmpty("Machine")})"
                : s.GetBool("Remove")
                    ? $"Remove {s.Get("Value")} from %{s.Get("Variable")}% ({s.Get("Target").DefaultIfEmpty("Machine")})"
                    : $"Set %{s.Get("Variable")}% = {s.Get("Value")} ({s.Get("Target").DefaultIfEmpty("Machine")})",
        },
        new()
        {
            Id = "remove-env",
            Title = "Remove environment variable",
            Category = StepCategories.System,
            Icon = "variable",
            Command = "Remove-ADTEnvironmentVariable",
            Description = "Delete a machine or user environment variable.",
            Keywords = "env variable delete",
            Fields =
            [
                Text("Variable", "Name", required: true),
                Choice("Target", "Scope", EnvironmentTargets, defaultValue: "Machine"),
            ],
            Summarize = s => $"Remove %{s.Get("Variable")}% ({s.Get("Target").DefaultIfEmpty("Machine")})",
        },
        new()
        {
            Id = "active-setup",
            Title = "Active Setup (run once per user)",
            Category = StepCategories.System,
            Icon = "people",
            Command = "Set-ADTActiveSetup",
            Description = "Run a command once for every user the next time they sign in. Classic way to apply per-user settings from a system install.",
            Keywords = "active setup stubpath per-user once logon",
            Fields =
            [
                PathF("StubExePath", "Command or script", required: true, placeholder: "$envProgramFiles\\Contoso\\UserSetup.exe", help: ".exe, .vbs, .cmd, .bat, .ps1 and .js are supported.", visibleWhen: ("PurgeActiveSetupKey", ["", "false"])),
                Text("Arguments", "Arguments", visibleWhen: ("PurgeActiveSetupKey", ["", "false"])),
                Text("Version", "Version", advanced: true, help: "Increase to make the command run again for everyone.", visibleWhen: ("PurgeActiveSetupKey", ["", "false"])),
                Text("Locale", "Locale", advanced: true, visibleWhen: ("PurgeActiveSetupKey", ["", "false"])),
                Switch("Wow6432Node", "Register in the 32-bit view", advanced: true),
                Switch("NoExecuteForCurrentUser", "Don't run now for the signed-in user", advanced: true, visibleWhen: ("PurgeActiveSetupKey", ["", "false"])),
                Switch("DisableActiveSetup", "Register disabled", advanced: true, visibleWhen: ("PurgeActiveSetupKey", ["", "false"])),
                Switch("PurgeActiveSetupKey", "Remove this Active Setup entry instead", advanced: true, help: "Use in uninstall to remove the registration."),
            ],
            Summarize = s => s.GetBool("PurgeActiveSetupKey") ? "Remove Active Setup entry" : $"Active Setup: {Name(s, "StubExePath").DefaultIfEmpty("(command)")} {s.Get("Arguments")}".Trim(),
        },
        new()
        {
            Id = "register-dll",
            Title = "Register DLL",
            Category = StepCategories.System,
            Icon = "puzzle",
            Command = "Register-ADTDll",
            Description = "Register a COM DLL with regsvr32.",
            Keywords = "regsvr32 com dll register",
            Fields = [PathF("FilePath", "DLL", required: true)],
            Summarize = s => $"Register {Name(s, "FilePath").DefaultIfEmpty("(dll)")}",
        },
        new()
        {
            Id = "unregister-dll",
            Title = "Unregister DLL",
            Category = StepCategories.System,
            Icon = "puzzle",
            Command = "Unregister-ADTDll",
            Description = "Unregister a COM DLL with regsvr32 /u.",
            Keywords = "regsvr32 com dll unregister",
            Fields = [PathF("FilePath", "DLL", required: true)],
            Summarize = s => $"Unregister {Name(s, "FilePath").DefaultIfEmpty("(dll)")}",
        },
        new()
        {
            Id = "ini-set",
            Title = "Set INI value",
            Category = StepCategories.System,
            Icon = "document",
            Command = "Set-ADTIniValue",
            Description = "Write a key in an INI file section.",
            Keywords = "ini config file",
            Fields =
            [
                PathF("FilePath", "INI file", required: true),
                Text("Section", "Section", required: true),
                Text("Key", "Key", required: true),
                Text("Value", "Value", required: true),
                Switch("Force", "Create the file if it doesn't exist", advanced: true),
            ],
            Summarize = s => $"Set [{s.Get("Section")}] {s.Get("Key")}={s.Get("Value")} in {Name(s, "FilePath")}",
        },
        new()
        {
            Id = "ini-remove",
            Title = "Remove INI value",
            Category = StepCategories.System,
            Icon = "document",
            Command = "Remove-ADTIniValue",
            Description = "Delete a key from an INI file section.",
            Keywords = "ini config file",
            Fields =
            [
                PathF("FilePath", "INI file", required: true),
                Text("Section", "Section", required: true),
                Text("Key", "Key", required: true),
            ],
            Summarize = s => $"Remove [{s.Get("Section")}] {s.Get("Key")} from {Name(s, "FilePath")}",
        },
        new()
        {
            Id = "ini-set-section",
            Title = "Set INI section",
            Category = StepCategories.System,
            Icon = "document",
            Command = "Set-ADTIniSection",
            Description = "Write multiple key=value pairs into a section of an INI file in one step.",
            Keywords = "ini section config file",
            Fields =
            [
                PathF("FilePath", "INI file", required: true, placeholder: "$envProgramData\\Contoso\\settings.ini"),
                Text("Section", "Section", required: true, placeholder: "Settings"),
                Multi("Content", "Entries (Key=Value, one per line)", required: true, placeholder: "Server=app.contoso.com\nPort=443", help: "One Key=Value pair per line."),
                Switch("Overwrite", "Replace the entire section", advanced: true),
                Switch("Force", "Create the file if it doesn't exist", advanced: true),
            ],
            Summarize = s => $"Set INI section [{s.Get("Section")}] in {Name(s, "FilePath")}",
            BuildParameters = BuildIniSectionParameters,
            Emit = s => StepEmitter.FormatCall("Set-ADTIniSection", BuildIniSectionParameters(s), "iniParams"),
        },
        new()
        {
            Id = "ini-remove-section",
            Title = "Remove INI section",
            Category = StepCategories.System,
            Icon = "document",
            Command = "Remove-ADTIniSection",
            Description = "Delete an entire section and all of its keys from an INI file.",
            Keywords = "ini section delete remove config file",
            Fields =
            [
                PathF("FilePath", "INI file", required: true),
                Text("Section", "Section", required: true),
            ],
            Summarize = s => $"Remove INI section [{s.Get("Section")}] from {Name(s, "FilePath")}",
        },
        new()
        {
            Id = "edge-extension-add",
            Title = "Add Microsoft Edge extension",
            Category = StepCategories.System,
            Icon = "globe",
            Command = "Add-ADTEdgeExtension",
            Description = "Force-install or allow an Edge extension through policy.",
            Keywords = "edge browser extension policy",
            Fields =
            [
                Text("ExtensionID", "Extension ID", required: true),
                Text("UpdateUrl", "Update URL", required: true, defaultValue: "https://edge.microsoft.com/extensionwebstorebase/v1/crx"),
                Choice("InstallationMode", "Mode", ["force_installed", "normal_installed", "allowed", "blocked", "removed"], required: true, defaultValue: "force_installed"),
                Text("MinimumVersionRequired", "Minimum version", advanced: true),
            ],
            Summarize = s => $"Edge extension {s.Get("ExtensionID")} ({s.Get("InstallationMode")})",
        },
        new()
        {
            Id = "edge-extension-remove",
            Title = "Remove Microsoft Edge extension",
            Category = StepCategories.System,
            Icon = "globe",
            Command = "Remove-ADTEdgeExtension",
            Description = "Remove an extension previously added through policy.",
            Keywords = "edge browser extension",
            Fields = [Text("ExtensionID", "Extension ID", required: true)],
            Summarize = s => $"Remove Edge extension {s.Get("ExtensionID")}",
        },
        new()
        {
            Id = "update-desktop",
            Title = "Refresh desktop and environment",
            Category = StepCategories.System,
            Icon = "refresh",
            Command = "Update-ADTDesktop",
            Description = "Refresh icons and environment variables for the desktop and Explorer.",
            Keywords = "refresh explorer icons",
            Summarize = _ => "Refresh desktop",
        },
        new()
        {
            Id = "add-font",
            Title = "Install fonts",
            Category = StepCategories.System,
            Icon = "file-text",
            Command = "Add-ADTFont",
            MinToolkitVersion = "4.2",
            Description = "Install .ttf, .ttc or .otf font files and register them with Windows.",
            Keywords = "font ttf otf ttc typography install",
            Fields =
            [
                List("Path", "Font files or folders", required: true, placeholder: "$($adtSession.DirFiles)\\Fonts", help: "One per line. Accepts .ttf, .ttc and .otf files or folders containing them."),
                Switch("Recurse", "Include sub-folders"),
            ],
            Summarize = s => $"Install fonts from {string.Join(", ", Ps.SplitList(s.Get("Path")).Select(System.IO.Path.GetFileName)).DefaultIfEmpty("(path)")}",
        },
        new()
        {
            Id = "remove-font",
            Title = "Remove fonts",
            Category = StepCategories.System,
            Icon = "file-text",
            Command = "Remove-ADTFont",
            MinToolkitVersion = "4.2",
            Description = "Uninstall fonts from Windows and remove their registry entries.",
            Keywords = "font ttf otf ttc uninstall remove",
            Fields =
            [
                List("Name", "Font names or file names", required: true, placeholder: "MyFont.ttf", help: "One per line, for example MyFont.ttf or the font's registered name."),
            ],
            Summarize = s => $"Remove fonts {string.Join(", ", Ps.SplitList(s.Get("Name"))).DefaultIfEmpty("(name)")}",
        },
        new()
        {
            Id = "update-group-policy",
            Title = "Update Group Policy",
            Category = StepCategories.System,
            Icon = "refresh",
            Command = "Update-ADTGroupPolicy",
            Description = "Run gpupdate for the computer and user.",
            Keywords = "gpupdate policy",
            Fields =
            [
                Choice("Target", "Policy scope", ["", "Computer", "User"], advanced: true, minToolkitVersion: "4.2", help: "Leave on Toolkit default to update both computer and user policy."),
                Switch("Force", "Reapply all policies (/force)", advanced: true, minToolkitVersion: "4.2"),
                Switch("NoWait", "Don't wait for gpupdate to finish", advanced: true, minToolkitVersion: "4.2"),
            ],
            Summarize = s => s.Has("Target") ? $"Update Group Policy ({s.Get("Target")})" : "Update Group Policy",
        },
        new()
        {
            Id = "reset-defer",
            Title = "Reset deferral history",
            Category = StepCategories.System,
            Icon = "refresh",
            Command = "Reset-ADTDeferHistory",
            Description = "Clear any saved deferral counter and deadline for this application from the registry.",
            Keywords = "defer deferral history reset clear",
            Summarize = _ => "Reset deferral history",
        },
        new()
        {
            Id = "ts-install-on",
            Title = "Enable Terminal Server install mode",
            Category = StepCategories.System,
            Icon = "gear",
            Command = "Enable-ADTTerminalServerInstallMode",
            Description = "Switch an RDS or Citrix server into install mode (change user /install) before installing.",
            Keywords = "rds citrix terminal server install mode change user",
            Summarize = _ => "Enable Terminal Server install mode",
        },
        new()
        {
            Id = "ts-install-off",
            Title = "Disable Terminal Server install mode",
            Category = StepCategories.System,
            Icon = "gear",
            Command = "Disable-ADTTerminalServerInstallMode",
            Description = "Return an RDS or Citrix server to execute mode (change user /execute) after installing.",
            Keywords = "rds citrix terminal server execute mode change user",
            Summarize = _ => "Disable Terminal Server install mode",
        },

        // ============================================================ User interface
        new()
        {
            Id = "prompt",
            Title = "Show message",
            Category = StepCategories.UserInterface,
            Icon = "chat",
            Command = "Show-ADTInstallationPrompt",
            Description = "Show a message to the user with up to three buttons. Skipped automatically in silent deployments.",
            Keywords = "message prompt dialog notify",
            Fields =
            [
                Multi("Message", "Message", required: true),
                Text("ButtonRightText", "Right button", defaultValue: "OK"),
                Text("ButtonMiddleText", "Middle button", advanced: true),
                Text("ButtonLeftText", "Left button", advanced: true),
                Choice("DefaultButton", "Default button", ["", "Right", "Middle", "Left"], advanced: true, minToolkitVersion: "4.2", help: "Button highlighted when the user presses Enter. Must match a button label above."),
                Choice("MessageAlignment", "Text alignment", Alignments, advanced: true),
                Choice("WindowLocation", "Position", DialogPositions, advanced: true),
                Switch("NoWait", "Continue without waiting for the user", help: "The message stays on screen while the deployment carries on."),
                Switch("PersistPrompt", "Keep the message centred on screen", advanced: true),
                Switch("MinimizeWindows", "Minimise other windows", advanced: true),
                Switch("NoExitOnTimeout", "Don't fail the deployment if the message times out", advanced: true),
                Switch("NotTopMost", "Not always on top", advanced: true),
                Switch("AllowMove", "Let the user move the message", advanced: true),
            ],
            Summarize = s => $"Show message \"{Truncate(FirstLine(s.Get("Message")), 60)}\"",
        },
        new()
        {
            Id = "prompt-input",
            Title = "Ask for text or password",
            Category = StepCategories.UserInterface,
            Icon = "chat",
            Command = "Show-ADTInstallationPrompt",
            Description = "Prompt the user to type a value (such as a server name, licence key or password). Read the answer from $promptResult in a Custom PowerShell step.",
            Keywords = "input prompt text password ask licence key question",
            Fields =
            [
                Multi("Message", "Message", required: true, placeholder: "Enter the server name to connect to:"),
                Text("DefaultValue", "Default text", placeholder: "Optional pre-filled value", help: "Leave empty when using masked password input."),
                Switch("SecureInput", "Mask input (password)", minToolkitVersion: "4.2", help: "Hides typed characters as dots. Cannot be combined with Default text."),
                Text("ButtonRightText", "Right button", defaultValue: "OK"),
                Text("ButtonLeftText", "Left button", defaultValue: "Cancel"),
                Text("ButtonMiddleText", "Middle button", advanced: true),
                Choice("DefaultButton", "Default button", ["", "Right", "Middle", "Left"], advanced: true, minToolkitVersion: "4.2"),
                Choice("WindowLocation", "Position", DialogPositions, advanced: true),
                Switch("PersistPrompt", "Keep the message centred on screen", advanced: true),
                Switch("NoExitOnTimeout", "Don't fail the deployment if the message times out", advanced: true),
                Switch("NotTopMost", "Not always on top", advanced: true),
                Switch("AllowMove", "Let the user move the message", advanced: true),
            ],
            Summarize = s => (s.GetBool("SecureInput") ? "Ask for password: " : "Ask for input: ") + $"\"{Truncate(FirstLine(s.Get("Message")), 50)}\"",
            BuildParameters = BuildPromptInputParameters,
            Emit = s => FormatAssignment("$promptResult", "Show-ADTInstallationPrompt", BuildPromptInputParameters(s), "promptParams"),
        },
        new()
        {
            Id = "prompt-list",
            Title = "Ask user to pick from a list",
            Category = StepCategories.UserInterface,
            Icon = "chat",
            Command = "Show-ADTInstallationPrompt",
            MinToolkitVersion = "4.2",
            Description = "Show a dropdown list so the user can choose an option (such as region, role or edition). Read the chosen item from $promptResult in a Custom PowerShell step.",
            Keywords = "dropdown list selection choose pick menu prompt",
            Fields =
            [
                Multi("Message", "Message", required: true, placeholder: "Choose the configuration profile:"),
                List("ListItems", "Choices (one per line)", required: true, placeholder: "Standard\nDeveloper\nKiosk"),
                Int("DefaultIndex", "Pre-selected item (0 = first)", placeholder: "0", help: "Zero-based index of the item selected initially."),
                Text("ButtonRightText", "Right button", defaultValue: "OK"),
                Text("ButtonLeftText", "Left button", defaultValue: "Cancel"),
                Text("ButtonMiddleText", "Middle button", advanced: true),
                Choice("DefaultButton", "Default button", ["", "Right", "Middle", "Left"], advanced: true),
                Choice("WindowLocation", "Position", DialogPositions, advanced: true),
                Switch("PersistPrompt", "Keep the message centred on screen", advanced: true),
                Switch("NoExitOnTimeout", "Don't fail the deployment if the message times out", advanced: true),
                Switch("NotTopMost", "Not always on top", advanced: true),
                Switch("AllowMove", "Let the user move the message", advanced: true),
            ],
            Summarize = s => $"Ask to pick from list: \"{Truncate(FirstLine(s.Get("Message")), 50)}\"",
            BuildParameters = s => DefaultParameters(Get("prompt-list"), s),
            Emit = s => FormatAssignment("$promptResult", "Show-ADTInstallationPrompt", DefaultParameters(Get("prompt-list"), s), "promptParams"),
        },
        new()
        {
            Id = "progress",
            Title = "Show or update progress",
            Category = StepCategories.UserInterface,
            Icon = "progress",
            Command = "Show-ADTInstallationProgress",
            Description = "Show the progress window, or change its text while long steps run.",
            Keywords = "progress status message",
            Fields =
            [
                Text("StatusMessage", "Message", placeholder: "Installing Contoso App. Please wait..."),
                Text("StatusMessageDetail", "Detail", placeholder: "This window will close automatically."),
                new() { Name = "StatusBarPercentage", Label = "Percent complete", Kind = FieldKind.Number, Parameter = "StatusBarPercentage", Advanced = true, Placeholder = "0-100" },
                Choice("MessageAlignment", "Text alignment", Alignments, advanced: true),
                Choice("WindowLocation", "Position", DialogPositions, advanced: true),
                Switch("NotTopMost", "Not always on top", advanced: true),
                Switch("AllowMove", "Let the user move the window", advanced: true),
            ],
            Summarize = s => s.Has("StatusMessage") ? $"Progress: \"{Truncate(s.Get("StatusMessage"), 60)}\"" : "Show progress (default message)",
        },
        new()
        {
            Id = "close-progress",
            Title = "Close progress window",
            Category = StepCategories.UserInterface,
            Icon = "progress",
            Command = "Close-ADTInstallationProgress",
            Description = "Hide the progress window, for example before showing your own dialog.",
            Keywords = "progress close hide",
            Summarize = _ => "Close progress window",
        },
        new()
        {
            Id = "balloon",
            Title = "Show notification",
            Category = StepCategories.UserInterface,
            Icon = "bell",
            Command = "Show-ADTBalloonTip",
            Description = "Show a small notification near the clock.",
            Keywords = "balloon toast notification tray",
            Fields =
            [
                Text("BalloonTipText", "Text", required: true),
                Choice("BalloonTipIcon", "Icon", ["", "Info", "Warning", "Error", "None"]),
                Int("BalloonTipTime", "Show for (ms)", advanced: true, placeholder: "10000"),
            ],
            Summarize = s => $"Notify \"{Truncate(s.Get("BalloonTipText"), 60)}\"",
        },
        new()
        {
            Id = "show-notify-icon",
            Title = "Show system tray icon",
            Category = StepCategories.UserInterface,
            Icon = "bell",
            Command = "Show-ADTNotifyIcon",
            MinToolkitVersion = "4.2",
            Description = "Show a persistent icon in the notification area near the clock while the deployment runs.",
            Keywords = "tray notify icon taskbar notification area",
            Fields =
            [
                Text("ToolTipText", "Hover text", placeholder: "Installing Contoso App...", help: "Text shown when the user hovers over the tray icon."),
                Switch("Force", "Show even in non-interactive mode", advanced: true),
            ],
            Summarize = s => s.Has("ToolTipText") ? $"Show tray icon \"{Truncate(s.Get("ToolTipText"), 50)}\"" : "Show system tray icon",
        },
        new()
        {
            Id = "close-notify-icon",
            Title = "Close system tray icon",
            Category = StepCategories.UserInterface,
            Icon = "bell",
            Command = "Close-ADTNotifyIcon",
            MinToolkitVersion = "4.2",
            Description = "Remove the persistent system tray icon shown earlier in the deployment.",
            Keywords = "tray notify icon close hide taskbar",
            Summarize = _ => "Close system tray icon",
        },
        new()
        {
            Id = "dialog-box",
            Title = "Ask a question (dialog box)",
            Category = StepCategories.UserInterface,
            Icon = "question",
            Command = "Show-ADTDialogBox",
            Description = "Show a standard Windows dialog box. Combine with a custom script step to act on the answer stored in $dialogResult.",
            Keywords = "messagebox yes no question",
            Fields =
            [
                Multi("Text", "Text", required: true),
                Choice("Buttons", "Buttons", ["", "Ok", "OkCancel", "AbortRetryIgnore", "YesNoCancel", "YesNo", "RetryCancel", "CancelTryContinue"]),
                Choice("DefaultButton", "Default button", ["", "First", "Second", "Third"], advanced: true),
                Choice("Icon", "Icon", ["", "None", "Stop", "Question", "Exclamation", "Information"]),
                Switch("NotTopMost", "Not always on top", advanced: true),
            ],
            Summarize = s => $"Ask \"{Truncate(FirstLine(s.Get("Text")), 60)}\"",
            BuildParameters = s => DefaultParameters(Get("dialog-box"), s),
            Emit = s => FormatAssignment("$dialogResult", "Show-ADTDialogBox", DefaultParameters(Get("dialog-box"), s), "dialogParams"),
        },
        new()
        {
            Id = "restart-prompt",
            Title = "Ask to restart",
            Category = StepCategories.UserInterface,
            Icon = "restart",
            Command = "Show-ADTInstallationRestartPrompt",
            Description = "Ask the user to restart, with an optional countdown.",
            Keywords = "reboot restart prompt countdown",
            Fields =
            [
                Int("CountdownSeconds", "Countdown (seconds)", placeholder: "600"),
                Int("CountdownNoHideSeconds", "Can't be minimised for the last (seconds)", placeholder: "60"),
                Switch("NoCountdown", "No countdown", help: "Let the user restart when they're ready."),
                Switch("SilentRestart", "Restart without asking in silent mode", advanced: true),
                Int("SilentCountdownSeconds", "Silent restart delay (seconds)", advanced: true),
                Choice("WindowLocation", "Position", DialogPositions, advanced: true),
                Switch("NotTopMost", "Not always on top", advanced: true),
                Switch("AllowMove", "Let the user move the window", advanced: true),
                Switch("AllowCancel", "Let people cancel the restart", advanced: true, minToolkitVersion: "4.2"),
                Switch("NoForceCloseApps", "Close apps gracefully instead of forcing them shut", advanced: true, minToolkitVersion: "4.2"),
                Switch("PersistPrompt", "Bring the prompt back if moved out of sight", advanced: true, minToolkitVersion: "4.2"),
                Text("ShutdownReasonText", "Shutdown reason (Event Log)", advanced: true, minToolkitVersion: "4.2", placeholder: "Optional"),
            ],
            Summarize = s => s.GetBool("NoCountdown") ? "Ask to restart (no countdown)" : $"Ask to restart ({s.Get("CountdownSeconds").DefaultIfEmpty("default")} s countdown)",
        },
        new()
        {
            Id = "block-apps",
            Title = "Block apps from starting",
            Category = StepCategories.UserInterface,
            Icon = "block",
            Command = "Block-ADTAppExecution",
            Description = "Stop the user from starting the listed programs until the deployment ends. The welcome dialog can do this for you.",
            Keywords = "block execution prevent launch",
            Fields = [List("Processes", "Processes", required: true, placeholder: "winword", help: "One per line, without .exe.")],
            Summarize = s => $"Block {string.Join(", ", Ps.SplitList(s.Get("Processes"))).DefaultIfEmpty("(processes)")}",
        },
        new()
        {
            Id = "unblock-apps",
            Title = "Unblock apps",
            Category = StepCategories.UserInterface,
            Icon = "block",
            Command = "Unblock-ADTAppExecution",
            Description = "Lift an earlier block. The toolkit also does this when the deployment ends.",
            Keywords = "unblock execution",
            Summarize = _ => "Unblock apps",
        },

        // ============================================================ Logging & scripting
        new()
        {
            Id = "log",
            Title = "Write to log",
            Category = StepCategories.Scripting,
            Icon = "note",
            Command = "Write-ADTLogEntry",
            Description = "Add a line to the deployment log.",
            Keywords = "log write message",
            Fields =
            [
                Text("Message", "Message", required: true),
                Choice("Severity", "Severity", ["", "Success", "Info", "Warning", "Error"]),
                Text("Source", "Source", advanced: true),
            ],
            Summarize = s => $"Log \"{Truncate(s.Get("Message"), 60)}\"",
        },
        new()
        {
            Id = "custom",
            Title = "Custom PowerShell",
            Category = StepCategories.Scripting,
            Icon = "code",
            Description = "Any PowerShell you need. All toolkit functions and variables ($adtSession, $envProgramFiles, ...) are available.",
            Keywords = "script code powershell custom",
            Fields = [CodeF("Script", "PowerShell", required: true, parameter: null, placeholder: "# Your code here")],
            Summarize = s => s.Has("Script") ? Truncate(FirstLine(s.Get("Script").TrimStart('#', ' ')), 70) : "Custom PowerShell",
            Emit = s => ScriptLines.Split(s.Get("Script")),
        },
    ];

    // ---------------------------------------------------------------- generation helpers

    private static List<(string Name, string Value)> BuildMountWimParameters(Step s)
    {
        var p = new List<(string, string)>();
        if (s.Has("ImagePath"))
        {
            p.Add(("ImagePath", FilesPath(s.Get("ImagePath"))));
        }

        foreach (var item in DefaultParameters(Get("mount-wim"), s))
        {
            if (!item.Name.Equals("ImagePath", StringComparison.OrdinalIgnoreCase))
            {
                p.Add(item);
            }
        }

        return p;
    }

    private static List<(string Name, string Value)> BuildRemoveDesktopShortcutParameters(Step s)
    {
        var p = new List<(string, string)>();
        if (s.Has("Scope"))
        {
            p.Add(("Scope", Ps.Quote(s.Get("Scope").Trim())));
        }

        switch (s.Get("Mode"))
        {
            case "Matching filter":
                var filter = FormatValue(Get("remove-desktop-shortcut").Fields.First(f => f.Name == "FilterScript"), s.Get("FilterScript"));
                if (filter is not null)
                {
                    p.Add(("FilterScript", filter));
                }

                break;
            case "All desktop shortcuts":
                p.Add(("RemoveAllShortcuts", string.Empty));
                break;
            default:
                p.Add(("SinceSessionStart", string.Empty));
                break;
        }

        return p;
    }

    private static List<(string Name, string Value)> BuildPromptInputParameters(Step s)
    {
        var p = new List<(string, string)> { ("RequestInput", string.Empty) };
        var secure = s.GetBool("SecureInput");
        foreach (var item in DefaultParameters(Get("prompt-input"), s))
        {
            if (secure && item.Name.Equals("DefaultValue", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            p.Add(item);
        }

        return p;
    }

    /// <summary>
    /// Finds the copies that NSIS and InstallBuilder uninstallers make of themselves in the temporary folder. Some take the
    /// app out of Installed apps first and delete its files afterwards. The upgrade and removal scripts look the same way.
    /// </summary>
    internal const string UninstallerCopies = @"Get-Process | Where-Object { $_.Path -match '\\(~nsu[^\\]*\.tmp|_uninstall[0-9A-F]+)\\' }";

    /// <summary>
    /// Waits until the apps an uninstall step names are gone and their uninstallers have ended. The time limit matters: an
    /// uninstaller can leave something running, such as a browser or Explorer, that never ends by itself.
    /// </summary>
    internal static IReadOnlyList<string> WaitUntilRemovedLines(Step s)
    {
        if (!s.GetBool("WaitUntilRemoved"))
        {
            return [];
        }

        string[] which = ["Name", "NameMatch", "ProductCode", "ApplicationType", "FilterScript", "IncludeUpdatesAndHotfixes", "Force"];
        var parameters = DefaultParameters(Find("uninstall-app")!, s).Where(p => which.Contains(p.Name)).ToList();
        return parameters.Count == 0
            ? []
            :
            [
                .. ScriptLines.Split($"for ($waited = 0; $waited -lt 300 -and (({CommandLine("Get-ADTApplication", parameters)}) -or ({UninstallerCopies})); $waited += 2)"),
                "{",
                "    # The app is still listed, or a copy of its uninstaller in the temporary folder is still busy.",
                "    Start-Sleep -Seconds 2",
                "}",
            ];
    }

    private static List<(string Name, string Value)> BuildNewMstParameters(Step s)
    {
        var p = new List<(string, string)>();
        if (s.Has("MsiPath"))
        {
            p.Add(("MsiPath", FilesPath(s.Get("MsiPath"))));
        }

        if (s.Has("ApplyTransformPath"))
        {
            p.Add(("ApplyTransformPath", FilesPath(s.Get("ApplyTransformPath"))));
        }

        if (s.Has("NewTransformPath"))
        {
            p.Add(("NewTransformPath", Ps.Quote(s.Get("NewTransformPath").Trim())));
        }

        if (s.Has("TransformProperties"))
        {
            p.Add(("TransformProperties", HashtableLiteral(s.Get("TransformProperties"))));
        }

        return p;
    }

    private static List<(string Name, string Value)> BuildIniSectionParameters(Step s)
    {
        var p = new List<(string, string)>();
        if (s.Has("FilePath"))
        {
            p.Add(("FilePath", Ps.Quote(s.Get("FilePath").Trim())));
        }

        if (s.Has("Section"))
        {
            p.Add(("Section", Ps.Quote(s.Get("Section").Trim())));
        }

        if (s.Has("Content"))
        {
            p.Add(("Content", HashtableLiteral(s.Get("Content"))));
        }

        if (s.GetBool("Overwrite"))
        {
            p.Add(("Overwrite", string.Empty));
        }

        if (s.GetBool("Force"))
        {
            p.Add(("Force", string.Empty));
        }

        return p;
    }

    private static IReadOnlyList<string> FormatAssignment(string variable, string command, IReadOnlyList<(string Name, string Value)> parameters, string splatName = "params")
    {
        var lines = StepEmitter.FormatCall(command, parameters, splatName).ToList();
        if (lines.Count > 0)
        {
            lines[^1] = $"{variable} = {lines[^1]}";
        }

        return lines;
    }

    /// <summary>Converts Key=Value lines into a PowerShell hashtable literal.</summary>
    internal static string HashtableLiteral(string raw)
    {
        var pairs = new List<(string Key, string Value)>();
        var indexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in raw.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (key.Length > 0)
            {
                if (indexByKey.TryGetValue(key, out var existingIndex))
                {
                    pairs[existingIndex] = (key, value);
                }
                else
                {
                    indexByKey[key] = pairs.Count;
                    pairs.Add((key, value));
                }
            }
        }

        if (pairs.Count == 0)
        {
            return "@{}";
        }

        if (pairs.Count <= 2)
        {
            return "@{ " + string.Join("; ", pairs.Select(kv => $"{Ps.SingleQuote(kv.Key)} = {Ps.Quote(kv.Value)}")) + " }";
        }

        return "@{\n" + string.Join("\n", pairs.Select(kv => $"    {Ps.SingleQuote(kv.Key)} = {Ps.Quote(kv.Value)}")) + "\n}";
    }

    private static string DefaultIfEmpty(this string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;

    /// <summary>"a", "a and b", "a, b and c".</summary>
    internal static string JoinWords(IReadOnlyList<string> parts) => parts.Count switch
    {
        0 => string.Empty,
        1 => parts[0],
        _ => string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1],
    };

    /// <summary>
    /// The cleanup step's code. Everything is checked before it's deleted, so a leftover that is already gone
    /// (or never existed on this PC) is skipped without a warning in the toolkit log.
    /// </summary>
    private static List<string> LeftoverCleanupLines(Step s)
    {
        var lines = new List<string>();
        var folders = Ps.SplitList(s.Get("Folders")).ToList();
        var files = Ps.SplitList(s.Get("Files")).ToList();
        var keys = Ps.SplitList(s.Get("RegistryKeys")).Select(StepEmitter.NormalizeRegistryProviderPath).ToList();
        var services = Ps.SplitList(s.Get("Services")).ToList();
        var tasks = Ps.SplitList(s.Get("Tasks")).ToList();
        var profilePaths = Ps.SplitList(s.Get("ProfilePaths")).Select(p => p.TrimStart('\\')).ToList();
        var userKeys = Ps.SplitList(s.Get("UserKeys")).ToList();
        var emptyFolders = Ps.SplitList(s.Get("EmptyFolders")).ToList();
        var emptyKeys = Ps.SplitList(s.Get("EmptyKeys")).Select(StepEmitter.NormalizeRegistryProviderPath).ToList();
        var emptyProfilePaths = Ps.SplitList(s.Get("EmptyProfilePaths")).Select(p => p.TrimStart('\\')).ToList();
        var emptyUserKeys = Ps.SplitList(s.Get("EmptyUserKeys")).ToList();
        var childlessKeys = Ps.SplitList(s.Get("ChildlessKeys")).Select(StepEmitter.NormalizeRegistryProviderPath).ToList();
        var childlessUserKeys = Ps.SplitList(s.Get("ChildlessUserKeys")).ToList();

        // Services and tasks first, so nothing still running holds the files.
        foreach (var service in services)
        {
            var name = Ps.Quote(service);
            lines.Add($"if (Get-Service -Name {name} -ErrorAction Ignore)");
            lines.Add("{");
            lines.Add($"    Stop-ADTServiceAndDependencies -Name {name}");
            lines.Add($"    $null = & \"$envWinDir\\System32\\sc.exe\" delete {name}");
            lines.Add("}");
        }

        foreach (var task in tasks)
        {
            var trimmed = task.Trim().TrimEnd('\\');
            if (trimmed.Length == 0)
            {
                continue;
            }

            var full = trimmed.StartsWith('\\') ? trimmed : "\\" + trimmed;
            var cut = full.LastIndexOf('\\');
            lines.Add($"Get-ScheduledTask -TaskPath {Ps.Quote(full[..(cut + 1)])} -TaskName {Ps.Quote(full[(cut + 1)..])} -ErrorAction Ignore | Unregister-ScheduledTask -Confirm:$false");
        }

        lines.AddRange(ForEachLeftover(folders, "if (Test-Path -LiteralPath $leftover -PathType Container) { Remove-ADTFolder -LiteralPath $leftover }"));
        lines.AddRange(ForEachLeftover(files, "if (Test-Path -LiteralPath $leftover -PathType Leaf) { Remove-ADTFile -LiteralPath $leftover }"));
        lines.AddRange(ForEachLeftover(keys, "if (Test-Path -LiteralPath $leftover) { Remove-ADTRegistryKey -LiteralPath $leftover -Recurse }"));

        if (profilePaths.Count + emptyProfilePaths.Count > 0)
        {
            lines.Add("foreach ($userProfile in Get-ADTUserProfiles)");
            lines.Add("{");
            lines.AddRange(Ps.Indent(ForEachLeftover(profilePaths,
                "$leftoverPath = Join-Path -Path $userProfile.ProfilePath -ChildPath $leftover",
                "if (Test-Path -LiteralPath $leftoverPath) { Remove-ADTFile -LiteralPath $leftoverPath -Recurse }")));
            lines.AddRange(Ps.Indent(ForEachLeftover(emptyProfilePaths,
                "$leftoverPath = Join-Path -Path $userProfile.ProfilePath -ChildPath $leftover",
                "if ((Test-Path -LiteralPath $leftoverPath -PathType Container) -and !(Get-ChildItem -LiteralPath $leftoverPath -Force -ErrorAction Ignore)) { Remove-ADTFolder -LiteralPath $leftoverPath }")));
            lines.Add("}");
        }

        // The toolkit can only unload the registry of someone who isn't signed in once every key in it is closed.
        IEnumerable<string> DeleteUserKeys(List<string> keys, string isEmpty) => Ps.Indent(ForEachLeftover(keys,
            "$leftoverKey = Get-Item -LiteralPath (Convert-ADTRegistryPath -Key $leftover -SID $_.SID) -ErrorAction Ignore",
            $"$isUnused = $leftoverKey -and {isEmpty}",
            "if ($leftoverKey) { $leftoverKey.Close() }",
            "if ($isUnused) { Remove-ADTRegistryKey -LiteralPath $leftover -SID $_.SID }"));

        if (userKeys.Count + emptyUserKeys.Count + childlessUserKeys.Count > 0)
        {
            lines.Add("Invoke-ADTAllUsersRegistryAction -ScriptBlock {");
            lines.AddRange(Ps.Indent(ForEachLeftover(userKeys,
                "if (Test-Path -LiteralPath (Convert-ADTRegistryPath -Key $leftover -SID $_.SID)) { Remove-ADTRegistryKey -LiteralPath $leftover -SID $_.SID -Recurse }")));
            lines.AddRange(DeleteUserKeys(emptyUserKeys, "!$leftoverKey.SubKeyCount -and !$leftoverKey.ValueCount"));
            lines.AddRange(DeleteUserKeys(childlessUserKeys, "!$leftoverKey.SubKeyCount"));
            lines.Add("}");
        }

        lines.AddRange(ForEachLeftover(emptyFolders, "if ((Test-Path -LiteralPath $leftover -PathType Container) -and !(Get-ChildItem -LiteralPath $leftover -Force -ErrorAction Ignore)) { Remove-ADTFolder -LiteralPath $leftover }"));
        lines.AddRange(ForEachLeftover(emptyKeys, "if (Get-Item -LiteralPath $leftover -ErrorAction Ignore | Where-Object { !$_.SubKeyCount -and !$_.ValueCount }) { Remove-ADTRegistryKey -LiteralPath $leftover }"));
        lines.AddRange(ForEachLeftover(childlessKeys, "if (Get-Item -LiteralPath $leftover -ErrorAction Ignore | Where-Object { !$_.SubKeyCount }) { Remove-ADTRegistryKey -LiteralPath $leftover }"));

        if (lines.Count == 0)
        {
            lines.Add("## Nothing to clean up yet.");
        }

        return lines;
    }

    private static IEnumerable<string> ForEachLeftover(IReadOnlyList<string> items, params string[] body)
    {
        if (items.Count == 0)
        {
            yield break;
        }

        if (items.Count == 1)
        {
            yield return $"foreach ($leftover in @({Ps.Quote(items[0])}))";
        }
        else
        {
            yield return "foreach ($leftover in @(";
            foreach (var item in items)
            {
                yield return "    " + Ps.Quote(item);
            }

            yield return "))";
        }

        yield return "{";
        foreach (var line in body)
        {
            yield return "    " + line;
        }

        yield return "}";
    }

    /// <summary>
    /// The toolkit looks up bare file names in the Files folder itself, but files in a sub-folder need the
    /// full path. Bare names stay as they are; relative paths are expanded against $adtSession.DirFiles.
    /// </summary>
    public static string PackageFileArgument(string value)
    {
        var trimmed = value.Trim();
        if ((trimmed.Contains('\\') || trimmed.Contains('/'))
            && !Ps.ContainsVariable(trimmed) && !System.IO.Path.IsPathRooted(trimmed) && !trimmed.StartsWith("\\\\", StringComparison.Ordinal)
            && !(trimmed.Length > 1 && trimmed[1] == ':'))
        {
            var relative = Ps.UnescapeVariables(trimmed).Replace('/', '\\').TrimStart('\\');
            return "\"$($adtSession.DirFiles)\\" + Ps.DoubleQuote(relative, literal: true)[1..];
        }

        return Ps.Quote(trimmed);
    }

    /// <summary>Path expression for a file shipped in the Files folder.</summary>
    internal static string FilesPath(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return "''";
        }

        if (Ps.ContainsVariable(trimmed) || System.IO.Path.IsPathRooted(trimmed) || trimmed.StartsWith("\\\\", StringComparison.Ordinal)
            || (trimmed.Length > 1 && trimmed[1] == ':'))
        {
            return Ps.Quote(trimmed);
        }

        var relative = Ps.UnescapeVariables(trimmed).Replace('/', '\\').TrimStart('\\');
        return "\"$($adtSession.DirFiles)\\" + Ps.DoubleQuote(relative, literal: true)[1..];
    }

    private static IEnumerable<(string, string)> RegistryParameters(Step s, bool includeValue)
    {
        Func<string, string> quote = s.GetBool("LiteralData") ? Ps.Literal : Ps.Quote;
        yield return ("LiteralPath", quote(s.Get("LiteralPath")));
        if (s.Has("Name"))
        {
            yield return ("Name", quote(s.Get("Name")));
        }

        if (includeValue && (s.Has("Name") || s.Has("Value")))
        {
            var type = s.Get("Type");
            var value = s.Get("Value");
            yield return ("Value", FormatRegistryValue(type, value, s.GetBool("LiteralData"), IsBare(s, "Value")));
            if (!string.IsNullOrEmpty(type))
            {
                // Known types are written bare. Imported scripts can use a variable instead, which still works in quotes.
                yield return ("Type", RegistryTypes.Contains(type, StringComparer.OrdinalIgnoreCase) ? type : quote(type.Trim()));
            }
        }

        if (s.GetBool("Wow6432Node"))
        {
            yield return ("Wow6432Node", string.Empty);
        }

        if (s.Has("SID"))
        {
            yield return ("SID", Ps.Quote(s.Get("SID")));
        }
    }

    /// <summary>
    /// A value of an imported step that names the fields, with commas, where the script had a variable without quotes. The
    /// toolkit gets a list from $files and one text from "$files", and a field shows $files for both. What people type into a
    /// field has always been put in quotes.
    /// </summary>
    public const string BareVariables = "BareVariables";

    private static bool IsBare(Step step, string field) => Ps.SplitCsv(step.Get(BareVariables)).Contains(field, StringComparer.OrdinalIgnoreCase);

    private static string FormatRegistryValue(string type, string value, bool literal, bool bare)
    {
        if (literal && type == "MultiString")
            return value.Length == 0 ? "([string[]]@())" : $"([string[]]@({string.Join(", ", value.ReplaceLineEndings("\n").Split('\n').Select(Ps.Literal))}))";
        Func<string, string> quote = literal ? Ps.Literal : Ps.Quote;
        switch (type)
        {
            case "DWord" or "QWord":
                var trimmed = value.Trim();
                if ((trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 2
                        && ulong.TryParse(trimmed[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out _))
                    || long.TryParse(trimmed, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
                {
                    return trimmed;
                }

                return quote(value);
            case "MultiString":
                var parts = value.Split(['\n', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                return $"@({string.Join(", ", parts.Select(p => Ps.ListItem(p, bare)))})";
            case "Binary" or "None" when !literal && Ps.IsOnlyVariable(value):
                // In quotes, bytes become a text that can't be turned into bytes again.
                return value.Trim();
            case "Binary" or "None":
                var bytes = new List<string>();
                foreach (var token in value.Split([',', ' ', '\t', '\r', '\n', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var hex = token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? token[2..] : token;
                    if (byte.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                    {
                        bytes.Add("0x" + parsed.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        return quote(value);
                    }
                }

                return $"([byte[]]@({string.Join(", ", bytes)}))";
            default:
                return quote(value);
        }
    }

    /// <summary>Formats a command call on one line. An empty value means a switch.</summary>
    public static string CommandLine(string command, IEnumerable<(string Name, string Value)> parameters)
    {
        var parts = new List<string> { command };
        foreach (var (name, value) in parameters)
        {
            parts.Add(value.Length == 0 ? $"-{name}" : $"-{name} {value}");
        }

        return string.Join(' ', parts);
    }

    /// <summary>Builds the parameter list for a standard command step from its field values.</summary>
    public static List<(string Name, string Value)> DefaultParameters(StepDefinition def, Step step)
    {
        var result = new List<(string, string)>();
        foreach (var field in def.Fields)
        {
            if (field.Parameter is null || !field.IsVisible(step.Get))
            {
                continue;
            }

            var raw = step.Get(field.Name);
            var formatted = step.Type == "remove-reg" && step.GetBool("LiteralData") && field.Name is ("LiteralPath" or "Name") && raw.Length > 0
                ? Ps.Literal(raw) : FormatValue(field, raw, IsBare(step, field.Name));
            if (formatted is null)
            {
                continue;
            }

            result.Add((field.Parameter, formatted));
        }

        return result;
    }

    /// <summary>Converts a raw field value into a PowerShell argument. Null means "omit the parameter".</summary>
    public static string? FormatValue(FieldDefinition field, string raw, bool bare = false)
    {
        switch (field.Kind)
        {
            case FieldKind.Switch:
                return bool.TryParse(raw, out var on) && on ? string.Empty : null;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        switch (field.Kind)
        {
            case FieldKind.Integer:
                return int.TryParse(raw.Trim(), System.Globalization.NumberStyles.Integer, inv, out var i) ? i.ToString(inv) : null;
            case FieldKind.Number:
                return double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float, inv, out var d) ? Ps.Number(d) : null;
            case FieldKind.Seconds:
                return int.TryParse(raw.Trim(), System.Globalization.NumberStyles.Integer, inv, out var sec) ? Ps.TimeSpanFromSeconds(sec) : null;
            case FieldKind.Minutes:
                return int.TryParse(raw.Trim(), System.Globalization.NumberStyles.Integer, inv, out var min) ? Ps.TimeSpanFromMinutes(min) : null;
            case FieldKind.List:
                var items = Ps.SplitList(raw).ToList();
                return items.Count == 0 ? null : Ps.QuoteList(items, bare);
            case FieldKind.IntList:
                var ints = Ps.SplitCsv(raw).ToList();
                return ints.Count == 0 ? null : Ps.IntList(ints);
            case FieldKind.CsvStrings:
                var csv = Ps.SplitCsv(raw).ToList();
                return csv.Count == 0 ? null : Ps.QuoteList(csv, bare);
            case FieldKind.Guid:
                return Ps.Guid(raw);
            case FieldKind.Code:
                var body = raw.Replace("\r\n", "\n").Trim();
                return body.Contains('\n') ? $"{{\n{string.Join('\n', ScriptLines.Split(body).Select(l => "    " + l))}\n}}" : $"{{ {body} }}";
            case FieldKind.MultiLine:
                return Ps.QuoteMessage(raw.Replace("\r\n", "\n"));
            case FieldKind.Choice:
                return Ps.Quote(raw.Trim());
            case FieldKind.PackageFile:
                return PackageFileArgument(raw);
            default:
                return Ps.ListItem(raw.Trim(), bare);
        }
    }
}
