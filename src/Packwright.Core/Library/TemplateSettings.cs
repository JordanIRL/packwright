using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Library;

/// <summary>The groups of settings a package template can hold. Each is saved and applied as a whole.</summary>
public enum TemplateSection
{
    Prompts,
    Restart,
    Branding,
    Language,
    Logging,
    FileCopy,
    Extensions,
    Signing,
    InstallAccount,
}

/// <summary>One project setting a template may hold. Settings that aren't listed in <see cref="All"/> never enter or leave a template.</summary>
public abstract partial class TemplateSetting
{
    private static readonly JsonSerializerOptions ValueOptions = new()
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    private static readonly (string Value, string Display)[] WindowLocations =
    [
        ("", "Centre (toolkit default)"),
        ("BottomRight", "Bottom right"),
        ("TopRight", "Top right"),
        ("BottomLeft", "Bottom left"),
        ("TopLeft", "Top left"),
        ("TopCenter", "Top centre"),
        ("BottomCenter", "Bottom centre"),
        ("Center", "Centre"),
    ];

    /// <summary>
    /// Every setting a template can hold. App details, files, switches, detection, processes, exclusions, output, build
    /// and publishing records aren't here on purpose. Neither are values that belong to one package although they sit
    /// beside reusable ones: the deferral end date, the disk space the app needs, message text and the log's file name.
    /// </summary>
    public static IReadOnlyList<TemplateSetting> All { get; } = [.. Define()];

    private TemplateSetting(TemplateSection section, string key, string group, string label, string? minToolkitVersion)
    {
        Section = section;
        Key = key;
        Group = group;
        Label = label;
        MinToolkitVersion = minToolkitVersion;
    }

    public TemplateSection Section { get; }

    /// <summary>The setting's name in a template file.</summary>
    public string Key { get; }

    /// <summary>What the setting belongs to within its section, for example "Install prompt". Can be empty.</summary>
    public string Group { get; }

    public string Label { get; }

    /// <summary>Minimum PSADT version the setting needs. Null means supported from 4.1.</summary>
    public string? MinToolkitVersion { get; }

    /// <param name="toolkitVersion">The toolkit in use, or null when none has been added yet and nothing can be ruled out.</param>
    public bool IsSupported(string? toolkitVersion) => toolkitVersion is null || ToolkitLibrary.MeetsMinimumVersion(toolkitVersion, MinToolkitVersion);

    /// <summary>The value in plain words.</summary>
    public abstract string Describe(object? value);

    /// <summary>Reads the project's value. False when it's one a template can't hold.</summary>
    internal abstract bool TryCapture(PackageProject project, out object? value);

    internal abstract void Apply(PackageProject project, object? value);

    internal abstract JsonNode? ToJson(object? value);

    /// <exception cref="FormatException">The value isn't valid for this setting.</exception>
    internal abstract object? FromJson(JsonNode? node);

    /// <summary>The project's value as text, to tell whether applying a template changed it.</summary>
    internal abstract string Fingerprint(PackageProject project);

    private static IEnumerable<TemplateSetting> Define()
    {
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            var prefix = type.ToString().ToLowerInvariant();
            var prompt = $"{type} prompt";
            WelcomeOptions Welcome(PackageProject p) => p.Experience.GetWelcome(type);

            TemplateSetting PromptFlag(string key, string label, Func<WelcomeOptions, bool> get, Action<WelcomeOptions, bool> set, string? minimum = null) =>
                Flag(TemplateSection.Prompts, $"{prefix}Prompt.{key}", prompt, label, p => get(Welcome(p)), (p, v) => set(Welcome(p), v), minimum);
            TemplateSetting PromptNumber(string key, string label, string unit, string none, Func<WelcomeOptions, int?> get, Action<WelcomeOptions, int?> set) =>
                Number(TemplateSection.Prompts, $"{prefix}Prompt.{key}", prompt, label, unit, none, p => get(Welcome(p)), (p, v) => set(Welcome(p), v));

            yield return new Setting<WelcomeMode>(TemplateSection.Prompts, $"{prefix}Prompt.mode", prompt, "Show the welcome dialog",
                p => Welcome(p).Mode, (p, v) => Welcome(p).Mode = v,
                v => v switch
                {
                    WelcomeMode.Always => "Always",
                    WelcomeMode.WhenAppsToClose => "Only when a listed app is open",
                    _ => "Never",
                },
                v => (Enum.IsDefined(v), v));
            yield return PromptFlag("silent", "Close listed apps without asking", w => w.Silent, (w, v) => w.Silent = v);
            yield return PromptFlag("allowDefer", "Let people defer", w => w.AllowDefer, (w, v) => w.AllowDefer = v);
            yield return PromptFlag("allowDeferOnlyWhenAppsOpen", "Offer Defer only when listed apps are open", w => w.AllowDeferOnlyWhenAppsOpen, (w, v) => w.AllowDeferOnlyWhenAppsOpen = v);
            yield return PromptNumber("deferTimes", "Maximum deferrals", "", "No limit", w => w.DeferTimes, (w, v) => w.DeferTimes = v);
            yield return new Setting<double?>(TemplateSection.Prompts, $"{prefix}Prompt.deferDays", prompt, "Deferral window",
                p => Welcome(p).DeferDays, (p, v) => Welcome(p).DeferDays = v,
                v => v is { } days ? $"{days.ToString("0.##", CultureInfo.CurrentCulture)} {(days == 1 ? "day" : "days")}" : "No limit",
                v => v is null ? (true, v) : (double.IsFinite(v.Value), v > 0 ? v : null));
            yield return PromptNumber("deferRunIntervalMinutes", "Wait between prompts", "minute", "Not set", w => w.DeferRunIntervalMinutes, (w, v) => w.DeferRunIntervalMinutes = v);
            yield return PromptNumber("closeCountdownSeconds", "Close apps after", "second", "Not set", w => w.CloseProcessesCountdown, (w, v) => w.CloseProcessesCountdown = v);
            yield return PromptNumber("forceCloseCountdownSeconds", "Force-close after", "second", "Not set", w => w.ForceCloseProcessesCountdown, (w, v) => w.ForceCloseProcessesCountdown = v);
            yield return PromptNumber("finalCountdownSeconds", "Final countdown", "second", "Not set", w => w.ForceCountdown, (w, v) => w.ForceCountdown = v);
            yield return PromptFlag("promptToSave", "Ask people to save documents before closing apps", w => w.PromptToSave, (w, v) => w.PromptToSave = v);
            yield return PromptFlag("blockExecution", "Prevent listed apps from reopening during installation", w => w.BlockExecution, (w, v) => w.BlockExecution = v);
            yield return PromptFlag("continueOnClosure", "Continue automatically once listed apps are closed", w => w.ContinueOnProcessClosure, (w, v) => w.ContinueOnProcessClosure = v, "4.2");
            yield return PromptFlag("persist", "Bring the dialog back to centre if moved out of sight", w => w.PersistPrompt, (w, v) => w.PersistPrompt = v);
            yield return PromptFlag("minimiseWindows", "Minimise other windows when the dialog opens", w => w.MinimizeWindows, (w, v) => w.MinimizeWindows = v);
            yield return PromptFlag("allowMinimise", "Let people minimise the dialog", w => w.AllowMinimize, (w, v) => w.AllowMinimize = v, "4.2");
            yield return PromptFlag("hideCloseButton", "Hide the Close Apps button", w => w.HideCloseButton, (w, v) => w.HideCloseButton = v);
            yield return PromptFlag("allowMove", "Let people move the dialog", w => w.AllowMove, (w, v) => w.AllowMove = v);
            yield return PromptFlag("notTopMost", "Don't keep the dialog on top of other windows", w => w.NotTopMost, (w, v) => w.NotTopMost = v);
            yield return Position($"{prefix}Prompt.location", prompt,
                p => Welcome(p).WindowLocation, (p, v) => Welcome(p).WindowLocation = v);
            yield return PromptFlag("checkDiskSpace", "Check free disk space", w => w.CheckDiskSpace, (w, v) => w.CheckDiskSpace = v);

            var progress = $"{type} progress";
            ProgressOptions Progress(PackageProject p) => p.Experience.GetProgress(type);
            yield return Flag(TemplateSection.Prompts, $"{prefix}Progress.enabled", progress, "Show the progress window", p => Progress(p).Enabled, (p, v) => Progress(p).Enabled = v);
            yield return Flag(TemplateSection.Prompts, $"{prefix}Progress.live", progress, "Show live progress", p => Progress(p).LiveProgress, (p, v) => Progress(p).LiveProgress = v);
            yield return Position($"{prefix}Progress.location", progress,
                p => Progress(p).WindowLocation, (p, v) => Progress(p).WindowLocation = v);
            yield return Flag(TemplateSection.Prompts, $"{prefix}Progress.allowMove", progress, "Let people move the window", p => Progress(p).AllowMove, (p, v) => Progress(p).AllowMove = v);
            yield return Flag(TemplateSection.Prompts, $"{prefix}Progress.notTopMost", progress, "Don't keep the window on top", p => Progress(p).NotTopMost, (p, v) => Progress(p).NotTopMost = v);
        }

        const string finish = "Completion and timing";
        yield return Flag(TemplateSection.Prompts, "completion.enabled", finish, "Show a completion message", p => p.Experience.CompletionPrompt.Enabled, (p, v) => p.Experience.CompletionPrompt.Enabled = v);
        yield return Flag(TemplateSection.Prompts, "completion.noWait", finish, "Finish without waiting for OK", p => p.Experience.CompletionPrompt.NoWait, (p, v) => p.Experience.CompletionPrompt.NoWait = v);
        yield return Flag(TemplateSection.Prompts, "notifications", finish, "Show Windows notifications", p => p.Toolkit.BalloonNotifications, (p, v) => p.Toolkit.BalloonNotifications = v);
        yield return Number(TemplateSection.Prompts, "dialogTimeoutSeconds", finish, "Dialog timeout", "second", "Toolkit default", p => p.Toolkit.DialogTimeoutSeconds, (p, v) => p.Toolkit.DialogTimeoutSeconds = v);
        yield return Number(TemplateSection.Prompts, "saveTimeoutSeconds", finish, "Time to save work", "second", "Toolkit default", p => p.Toolkit.PromptToSaveTimeoutSeconds, (p, v) => p.Toolkit.PromptToSaveTimeoutSeconds = v);
        yield return Number(TemplateSection.Prompts, "promptPersistSeconds", finish, "Re-centre the welcome dialog every", "second", "Toolkit default", p => p.Toolkit.PromptPersistIntervalSeconds, (p, v) => p.Toolkit.PromptPersistIntervalSeconds = v);

        const string restart = "Restart prompt";
        yield return Flag(TemplateSection.Restart, "prompt.enabled", restart, "Ask people to restart", p => p.Experience.RestartPrompt.Enabled, (p, v) => p.Experience.RestartPrompt.Enabled = v);
        yield return Flag(TemplateSection.Restart, "prompt.noCountdown", restart, "Let people choose when to restart", p => p.Experience.RestartPrompt.NoCountdown, (p, v) => p.Experience.RestartPrompt.NoCountdown = v);
        yield return Number(TemplateSection.Restart, "prompt.countdownSeconds", restart, "Restart countdown", "second", "Toolkit default", p => p.Experience.RestartPrompt.CountdownSeconds, (p, v) => p.Experience.RestartPrompt.CountdownSeconds = v);
        yield return Number(TemplateSection.Restart, "prompt.noHideSeconds", restart, "Keep it on screen for the final", "second", "Toolkit default", p => p.Experience.RestartPrompt.CountdownNoHideSeconds, (p, v) => p.Experience.RestartPrompt.CountdownNoHideSeconds = v);
        yield return Flag(TemplateSection.Restart, "prompt.silentRestart", restart, "Restart automatically when silent", p => p.Experience.RestartPrompt.SilentRestart, (p, v) => p.Experience.RestartPrompt.SilentRestart = v);
        yield return Number(TemplateSection.Restart, "prompt.silentCountdownSeconds", restart, "Silent restart delay", "second", "Toolkit default", p => p.Experience.RestartPrompt.SilentCountdownSeconds, (p, v) => p.Experience.RestartPrompt.SilentCountdownSeconds = v);
        yield return Flag(TemplateSection.Restart, "prompt.allowCancel", restart, "Let people cancel the restart", p => p.Experience.RestartPrompt.AllowCancel, (p, v) => p.Experience.RestartPrompt.AllowCancel = v, "4.2");
        yield return Flag(TemplateSection.Restart, "prompt.noForceCloseApps", restart, "Close apps gracefully", p => p.Experience.RestartPrompt.NoForceCloseApps, (p, v) => p.Experience.RestartPrompt.NoForceCloseApps = v, "4.2");
        yield return Flag(TemplateSection.Restart, "prompt.persist", restart, "Bring the prompt back to centre if moved out of sight", p => p.Experience.RestartPrompt.PersistPrompt, (p, v) => p.Experience.RestartPrompt.PersistPrompt = v, "4.2");
        yield return Number(TemplateSection.Restart, "promptPersistSeconds", restart, "Re-centre the restart prompt every", "second", "Toolkit default", p => p.Toolkit.RestartPromptPersistIntervalSeconds, (p, v) => p.Toolkit.RestartPromptPersistIntervalSeconds = v);
        yield return Choice(TemplateSection.Restart, "intuneBehaviour", string.Empty, "Restart behaviour in Intune",
            [("basedOnReturnCode", "Based on the return code"), ("allow", "Intune may restart the device"), ("suppress", "Never restart"), ("force", "Always restart")],
            p => p.Intune.RestartBehavior, (p, v) => p.Intune.RestartBehavior = v);

        // A package without a company name has nothing to share, so it doesn't clear the name set in Settings.
        yield return new Setting<string>(TemplateSection.Branding, "companyName", string.Empty, "Company name",
            p => p.Toolkit.CompanyName, (p, v) => p.Toolkit.CompanyName = v, v => v, v => (!string.IsNullOrWhiteSpace(v) && IsLine(v), v?.Trim() ?? string.Empty));
        yield return Colour("accentColour", "Accent colour", null, "Toolkit default", p => p.Toolkit.FluentAccentColor, (p, v) => p.Toolkit.FluentAccentColor = v);
        yield return Colour("accentColourDark", "Accent colour in dark mode", "4.2", "Same as the accent colour", p => p.Toolkit.FluentAccentColorDark, (p, v) => p.Toolkit.FluentAccentColorDark = v);

        // Imported packages can use a regional language, such as en-GB, that Packwright doesn't list.
        yield return new Setting<string>(TemplateSection.Language, "dialogLanguage", string.Empty, "Dialog language",
            p => p.Toolkit.LanguageOverride, (p, v) => p.Toolkit.LanguageOverride = v,
            v => v.Length == 0 ? "Match Windows" : LanguageName(v),
            v => (string.IsNullOrWhiteSpace(v) || LanguageCode().IsMatch(v.Trim()),
                ToolkitOptions.Languages.FirstOrDefault(l => string.Equals(l, v?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? v?.Trim() ?? string.Empty));

        yield return DevicePath("logFolder", "Log folder", "Intune's diagnostics folder", p => p.Toolkit.LogPath, (p, v) => p.Toolkit.LogPath = v);
        yield return DevicePath("logFolderStandardUser", "Log folder without admin rights", "Toolkit default", p => p.Toolkit.LogPathNoAdminRights, (p, v) => p.Toolkit.LogPathNoAdminRights = v);
        yield return Choice(TemplateSection.Logging, "layout", string.Empty, "Log organisation",
            [("flat", "Single folder"), ("subfolder", "Subfolder per app"), ("hierarchy", @"Publisher\App\Version folders")],
            p => p.Toolkit.LogToHierarchy ? "hierarchy" : p.Toolkit.LogToSubfolder ? "subfolder" : "flat",
            (p, v) => (p.Toolkit.LogToHierarchy, p.Toolkit.LogToSubfolder) = (v == "hierarchy", v == "subfolder"));
        yield return Choice(TemplateSection.Logging, "style", string.Empty, "Log format", [("CMTrace", "CMTrace"), ("Legacy", "Legacy plain text")],
            p => string.IsNullOrWhiteSpace(p.Toolkit.LogStyle) ? "CMTrace" : p.Toolkit.LogStyle, (p, v) => p.Toolkit.LogStyle = v == "Legacy" ? v : string.Empty);
        yield return Flag(TemplateSection.Logging, "append", string.Empty, "Append to the existing log", p => p.Toolkit.LogAppend ?? true, (p, v) => p.Toolkit.LogAppend = v ? null : false);
        yield return Number(TemplateSection.Logging, "maxHistory", string.Empty, "Old logs to keep", "file", "Toolkit default", p => p.Toolkit.LogMaxHistory, (p, v) => p.Toolkit.LogMaxHistory = v);
        yield return Number(TemplateSection.Logging, "maxSizeMB", string.Empty, "Maximum log size (MB)", "", "Toolkit default", p => p.Toolkit.LogMaxSizeMB, (p, v) => p.Toolkit.LogMaxSizeMB = v);
        yield return Number(TemplateSection.Logging, "maxHierarchy", string.Empty, "Versions to keep", "", "Toolkit default", p => p.Toolkit.LogMaxHierarchy, (p, v) => p.Toolkit.LogMaxHierarchy = v, "4.2");
        yield return Flag(TemplateSection.Logging, "compress", string.Empty, "Zip logs when finished", p => p.Toolkit.CompressLogs, (p, v) => p.Toolkit.CompressLogs = v);
        yield return Flag(TemplateSection.Logging, "debug", string.Empty, "Record detailed debug entries", p => p.Toolkit.LogDebugMessage, (p, v) => p.Toolkit.LogDebugMessage = v);
        yield return Flag(TemplateSection.Logging, "separateAdminRuns", string.Empty, "Keep manual admin runs separate", p => p.Toolkit.PathsBasedOnSystemContext, (p, v) => p.Toolkit.PathsBasedOnSystemContext = v, "4.2");
        yield return new Setting<string>(TemplateSection.Logging, "msiFlags", string.Empty, "MSI logging flags",
            p => p.Toolkit.MsiLoggingOptions, (p, v) => p.Toolkit.MsiLoggingOptions = v, v => v.Length == 0 ? "Toolkit default" : v, v => (IsLine(v), v?.Trim() ?? string.Empty));
        yield return DevicePath("msiLogFolder", "MSI log folder", "Same as the log folder", p => p.Toolkit.MsiLogPath, (p, v) => p.Toolkit.MsiLogPath = v);
        yield return DevicePath("msiLogFolderStandardUser", "MSI log folder without admin rights", "Toolkit default", p => p.Toolkit.MsiLogPathNoAdminRights, (p, v) => p.Toolkit.MsiLogPathNoAdminRights = v);

        yield return Choice(TemplateSection.FileCopy, "engine", string.Empty, "File copy engine", [("Native", "Native"), ("Robocopy", "Robocopy")],
            p => string.IsNullOrWhiteSpace(p.Toolkit.FileCopyMode) ? "Native" : p.Toolkit.FileCopyMode, (p, v) => p.Toolkit.FileCopyMode = v == "Robocopy" ? v : string.Empty);

        // Only names from the shared library travel. A folder attached to one package is a path on this PC.
        yield return new Setting<string[]>(TemplateSection.Extensions, "names", string.Empty, "Adds",
            p => [.. p.Toolkit.Extensions.Select(e => e.Trim()).Where(ExtensionLibrary.IsValidExtensionFolderName).Distinct(StringComparer.OrdinalIgnoreCase)],
            (p, names) =>
            {
                foreach (var name in names.Where(n => !p.Toolkit.Extensions.Any(e => string.Equals(e.Trim(), n, StringComparison.OrdinalIgnoreCase))))
                {
                    p.Toolkit.Extensions.Add(name);
                }
            },
            names => string.Join(", ", names),
            names => names is { Length: > 0 } && names.All(n => n is not null && ExtensionLibrary.IsValidExtensionFolderName(n))
                ? (true, [.. names.Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)])
                : (false, []));

        // The certificate and its key stay in Windows. Its thumbprint is public, and only says which certificate to look for.
        yield return Flag(TemplateSection.Signing, "enabled", string.Empty, "Sign the scripts", p => p.Signing.Enabled, (p, v) => p.Signing.Enabled = v);
        yield return new Setting<string>(TemplateSection.Signing, "certificate", string.Empty, "Certificate thumbprint",
            p => p.Signing.Thumbprint, (p, v) => p.Signing.Thumbprint = v, v => v.Length == 0 ? "None" : v,
            v => (string.IsNullOrEmpty(v) || SigningSettings.IsThumbprint(v), v?.ToUpperInvariant() ?? string.Empty));
        yield return new Setting<string>(TemplateSection.Signing, "timestampService", string.Empty, "Timestamp service",
            p => p.Signing.TimestampServer, (p, v) => p.Signing.TimestampServer = v, v => v.Length == 0 ? "None" : v,
            v => (string.IsNullOrWhiteSpace(v) || (IsLine(v) && SigningSettings.IsTimestampServer(v)), v?.Trim() ?? string.Empty));
        yield return Flag(TemplateSection.Signing, "extensions", string.Empty, "Sign extensions without a signature", p => p.Signing.Extensions, (p, v) => p.Signing.Extensions = v);
        yield return Flag(TemplateSection.Signing, "settingsFiles", string.Empty, "Sign the toolkit's settings and text", p => p.Signing.SettingsFiles, (p, v) => p.Signing.SettingsFiles = v);
        yield return Flag(TemplateSection.Signing, "detectionScript", string.Empty, "Sign the detection script", p => p.Signing.DetectionScript, (p, v) => p.Signing.DetectionScript = v);
        yield return Flag(TemplateSection.Signing, "remediation", string.Empty, "Sign the removal remediation", p => p.Signing.Remediation, (p, v) => p.Signing.Remediation = v);
        yield return Flag(TemplateSection.Signing, "publishScripts", string.Empty, "Sign the publishing scripts", p => p.Signing.PublishScripts, (p, v) => p.Signing.PublishScripts = v);

        yield return Choice(TemplateSection.InstallAccount, "account", string.Empty, "Install as", [("system", "System"), ("user", "Signed-in user")],
            p => p.Intune.InstallExperience,
            (p, v) =>
            {
                var before = p.Intune.InstallExperience;
                if (string.Equals(before, v, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                p.Intune.InstallExperience = v;
                p.App.RequireAdmin = v == "system";

                // Detection filled in from the installer looks in different places for each account.
                ProjectLinks.Follow(p, nameof(IntuneSettings.InstallExperience), before, v);
            });
    }

    private static TemplateSetting Flag(TemplateSection section, string key, string group, string label, Func<PackageProject, bool> get, Action<PackageProject, bool> set, string? minimum = null) =>
        new Setting<bool>(section, key, group, label, get, set, v => v ? "Yes" : "No", minimum: minimum);

    /// <summary>A whole number. The toolkit ignores zero and less, so they're saved as not set.</summary>
    private static TemplateSetting Number(TemplateSection section, string key, string group, string label, string unit, string none, Func<PackageProject, int?> get, Action<PackageProject, int?> set, string? minimum = null) =>
        new Setting<int?>(section, key, group, label, get, set,
            v => v is { } n ? (unit.Length == 0 ? $"{n}" : $"{n} {unit}{(n == 1 ? string.Empty : "s")}") : none,
            v => (true, v > 0 ? v : null), minimum);

    private static TemplateSetting Choice(TemplateSection section, string key, string group, string label, (string Value, string Display)[] choices, Func<PackageProject, string> get, Action<PackageProject, string> set, Dictionary<string, string>? aliases = null)
    {
        (string Value, string Display)? Find(string? value)
        {
            var wanted = value?.Trim() ?? string.Empty;
            wanted = aliases?.GetValueOrDefault(wanted) ?? wanted;
            return choices.Where(c => string.Equals(c.Value, wanted, StringComparison.OrdinalIgnoreCase)).Cast<(string, string)?>().FirstOrDefault();
        }

        return new Setting<string>(section, key, group, label, get, set, v => Find(v)?.Display ?? v, v => (Find(v) is not null, Find(v)?.Value ?? string.Empty));
    }

    /// <summary>Where a dialog appears. The toolkit has second names for some places, which imported packages can use.</summary>
    private static TemplateSetting Position(string key, string group, Func<PackageProject, string> get, Action<PackageProject, string> set) =>
        Choice(TemplateSection.Prompts, key, group, "Screen position", WindowLocations, get, set, new(StringComparer.OrdinalIgnoreCase)
        {
            ["Default"] = string.Empty,
            ["Top"] = "TopCenter",
            ["Bottom"] = "BottomCenter",
        });

    private static TemplateSetting Colour(string key, string label, string? minimum, string none, Func<PackageProject, string> get, Action<PackageProject, string> set) =>
        new Setting<string>(TemplateSection.Branding, key, string.Empty, label, get, set,
            v => v.Length == 0 ? none : "#" + (v.StartsWith("0xFF", StringComparison.Ordinal) ? v[4..] : v[2..]),
            v => (string.IsNullOrWhiteSpace(v) || Psd1Patcher.IsValidAccentColor(v), Psd1Patcher.NormalizeAccent(v ?? string.Empty) ?? string.Empty), minimum);

    private static TemplateSetting DevicePath(string key, string label, string none, Func<PackageProject, string> get, Action<PackageProject, string> set) =>
        new Setting<string>(TemplateSection.Logging, key, string.Empty, label, get, set, v => v.Length == 0 ? none : v, v => (IsLine(v), v?.Trim() ?? string.Empty));

    private static bool IsLine(string? text) => text is null || (text.Length <= 1000 && !text.Any(char.IsControl));

    [GeneratedRegex(@"\A[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8}){0,3}\z")]
    private static partial Regex LanguageCode();

    private static string LanguageName(string code)
    {
        try
        {
            return CultureInfo.GetCultureInfo(code).EnglishName;
        }
        catch (CultureNotFoundException)
        {
            return code;
        }
    }

    /// <param name="get">Reads the value from a project.</param>
    /// <param name="set">Writes a value that has passed <paramref name="accept"/> to a project.</param>
    /// <param name="accept">Tidies a value, and says whether a template can hold it.</param>
    private sealed class Setting<T>(
        TemplateSection section,
        string key,
        string group,
        string label,
        Func<PackageProject, T> get,
        Action<PackageProject, T> set,
        Func<T, string> describe,
        Func<T, (bool Ok, T Value)>? accept = null,
        string? minimum = null)
        : TemplateSetting(section, key, group, label, minimum)
    {
        public override string Describe(object? value) => describe((T)value!);

        internal override bool TryCapture(PackageProject project, out object? value)
        {
            var (ok, tidy) = Accept(get(project));
            value = tidy;
            return ok;
        }

        internal override void Apply(PackageProject project, object? value) => set(project, (T)value!);

        internal override JsonNode? ToJson(object? value) => JsonSerializer.SerializeToNode((T)value!, ValueOptions);

        internal override object? FromJson(JsonNode? node)
        {
            try
            {
                if (node is not null || Nullable.GetUnderlyingType(typeof(T)) is not null)
                {
                    var (ok, value) = Accept(node is null ? default! : node.Deserialize<T>(ValueOptions)!);
                    if (ok)
                    {
                        return value;
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                throw new FormatException($"The template's \"{Key}\" setting isn't valid.", ex);
            }

            throw new FormatException($"The template's \"{Key}\" setting isn't valid.");
        }

        internal override string Fingerprint(PackageProject project)
        {
            var current = get(project);
            var (ok, tidy) = Accept(current);
            return ToJson(ok ? tidy : current)?.ToJsonString() ?? string.Empty;
        }

        private (bool Ok, T Value) Accept(T value) => accept?.Invoke(value) ?? (true, value);
    }
}
