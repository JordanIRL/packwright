using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Packwright.Core.Analysis;
using Packwright.Core.Library;
using Packwright.Core.Models;

namespace Packwright.Core.Serialization;

/// <summary>Reads and writes .pwproj files (indented JSON).</summary>
public static class ProjectSerializer
{
    public const string Extension = ".pwproj";

    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        IgnoreReadOnlyProperties = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static string Serialize(PackageProject project) => JsonSerializer.Serialize(project, Options);

    public static PackageProject Deserialize(string json)
    {
        PackageProject project;
        try
        {
            project = JsonSerializer.Deserialize<PackageProject>(json, Options) ?? new PackageProject();
        }
        catch (JsonException) when (IsJson(json, out var schema) && schema > PackageProject.CurrentSchemaVersion)
        {
            // A newer project can hold values this version doesn't know, which is no reason to call it damaged.
            throw SavedByNewerVersion(schema);
        }

        if (project.SchemaVersion > PackageProject.CurrentSchemaVersion)
        {
            throw SavedByNewerVersion(project.SchemaVersion);
        }

        SanitizeDeserialized(project);

        // Earlier projects omitted the user-only scope. Keep it when removal was already enabled.
        // Earlier projects also stored separate icon paths on Intune and Toolkit. Carry one into Application.
        var hasLegacyRemoval = json.Contains("\"buildRemovalRemediation\"", StringComparison.Ordinal);
        var needsLegacyIcon = !project.App.HasIcon
            && (json.Contains("\"iconPath\"", StringComparison.OrdinalIgnoreCase)
                || json.Contains("\"logoPath\"", StringComparison.OrdinalIgnoreCase)
                || json.Contains("\"logoDarkPath\"", StringComparison.OrdinalIgnoreCase));
        if (hasLegacyRemoval || needsLegacyIcon)
        {
            var root = JsonSerializer.Deserialize<JsonElement>(json, Options);
            if (hasLegacyRemoval
                && root.TryGetProperty("intune", out var intune) && intune.ValueKind == JsonValueKind.Object
                && intune.TryGetProperty("buildRemovalRemediation", out var enabled) && enabled.ValueKind == JsonValueKind.True
                && !intune.TryGetProperty("removalScope", out _))
            {
                project.Intune.RemovalScope = RemovalScope.InstalledByUsers;
            }

            if (needsLegacyIcon)
            {
                string?[] legacyIcons =
                [
                    ReadLegacyString(root, "intune", "iconPath"),
                    ReadLegacyString(root, "toolkit", "logoPath"),
                    ReadLegacyString(root, "toolkit", "logoDarkPath"),
                ];
                project.App.IconPath = legacyIcons.FirstOrDefault(AppIcon.IsSupportedPath)
                    ?? legacyIcons.FirstOrDefault(p => p is not null)
                    ?? string.Empty;
            }
        }

        // Older projects cached uncertain option guesses. Keep the actual step arguments intact.
        foreach (var file in project.Files)
        {
            file.Analysis?.Options?.Options?.RemoveAll(o => o is null || o.IsUnconfirmedCodeOption);
        }

        // Early Sandbox suggestions prefixed a complete uninstall path a second time.
        // Only repair that specific shape, retaining the user's value and comparison.
        const string prefix = @"HKEY_LOCAL_MACHINE\" + RegistryTarget.Uninstall;
        foreach (var rule in project.Detection.Rules.Where(r => r.Kind == DetectionKind.Registry && r.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            var observed = RegistryTarget.Parse(rule.Path[prefix.Length..]);
            if ((observed.IsMachine || observed.IsUser) && observed.ItemPath.StartsWith(RegistryTarget.Uninstall, StringComparison.OrdinalIgnoreCase))
            {
                rule.Path = observed.Path;
                rule.Check32BitOn64System = observed.Is32Bit;
            }
        }

        // Packages are for 64-bit Windows only. A rule saved with the 32-bit setting names the 32-bit location instead.
        foreach (var rule in project.Detection.Rules)
        {
            DetectionRules.Use64BitPaths(rule);
        }

        return project;
    }

    private static NotSupportedException SavedByNewerVersion(int schema) =>
        new($"This project was saved by a newer version of Packwright (schema {schema}).");

    /// <summary>True when the text is complete JSON, whether or not it can be read as a project.</summary>
    /// <param name="schema">The schema version it gives, or 0.</param>
    internal static bool IsJson(string text, out int schema)
    {
        schema = 0;
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("schemaVersion", out var version)
                && version.ValueKind == JsonValueKind.Number)
            {
                _ = version.TryGetInt32(out schema);
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void SanitizeDeserialized(PackageProject project)
    {
        project.App ??= new AppInfo();
        project.App.Vendor ??= string.Empty;
        project.App.Name ??= string.Empty;
        project.App.Version ??= string.Empty;
        project.App.Language ??= string.Empty;
        project.App.Revision ??= string.Empty;
        project.App.ScriptVersion ??= string.Empty;
        project.App.ScriptAuthor ??= string.Empty;
        project.App.InstallName ??= string.Empty;
        project.App.InstallTitle ??= string.Empty;
        project.App.SuccessExitCodes ??= string.Empty;
        project.App.RebootExitCodes ??= string.Empty;
        project.App.Description ??= string.Empty;
        project.App.IconPath ??= string.Empty;
        if (project.App.InstallerIcon is { } icon && !IconImage.IsPng(icon))
        {
            project.App.InstallerIcon = null;
        }

        project.App.DarkIconPath ??= string.Empty;
        project.App.TaskbarIconPath ??= string.Empty;

        project.Files ??= [];
        RemoveNulls(project.Files);
        foreach (var file in project.Files)
        {
            file.SourcePath ??= string.Empty;
            file.SubFolder ??= string.Empty;
            if (file.Analysis is not null)
            {
                SanitizeAnalysis(file.Analysis);
            }
        }

        project.Experience ??= new UserExperience();
        project.Experience.WelcomeCustomMessage ??= string.Empty;
        project.Experience.ProcessesToClose ??= [];
        RemoveNulls(project.Experience.ProcessesToClose);
        foreach (var proc in project.Experience.ProcessesToClose)
        {
            proc.Name ??= string.Empty;
            proc.Description ??= string.Empty;
        }

        project.Experience.InstallWelcome ??= WelcomeOptions.InstallDefaults();
        project.Experience.UninstallWelcome ??= WelcomeOptions.MaintenanceDefaults();
        project.Experience.RepairWelcome ??= WelcomeOptions.MaintenanceDefaults();
        foreach (var welcome in new[] { project.Experience.InstallWelcome, project.Experience.UninstallWelcome, project.Experience.RepairWelcome })
        {
            welcome.WindowLocation ??= string.Empty;
        }

        project.Experience.InstallProgress ??= new ProgressOptions();
        project.Experience.UninstallProgress ??= new ProgressOptions();
        project.Experience.RepairProgress ??= new ProgressOptions();
        foreach (var progress in new[] { project.Experience.InstallProgress, project.Experience.UninstallProgress, project.Experience.RepairProgress })
        {
            progress.StatusMessage ??= string.Empty;
            progress.StatusMessageDetail ??= string.Empty;
            progress.WindowLocation ??= string.Empty;
        }

        project.Experience.CompletionPrompt ??= new CompletionPromptOptions();
        project.Experience.CompletionPrompt.Message ??= string.Empty;
        project.Experience.CompletionPrompt.ButtonText ??= string.Empty;
        project.Experience.RestartPrompt ??= new RestartPromptOptions();
        project.Experience.RestartPrompt.ShutdownReasonText ??= string.Empty;
        project.Experience.Wording ??= new DialogWordingOptions();
        project.Experience.Wording.WelcomeCloseMessage ??= string.Empty;
        project.Experience.Wording.WelcomeNoProcessesMessage ??= string.Empty;
        project.Experience.Wording.RestartMessage ??= string.Empty;
        project.Experience.Wording.BlockExecutionMessage ??= string.Empty;
        project.Install ??= new DeploymentFlow();
        SanitizeFlow(project.Install);
        project.Uninstall ??= new DeploymentFlow();
        SanitizeFlow(project.Uninstall);
        project.Repair ??= new DeploymentFlow();
        SanitizeFlow(project.Repair);
        project.Upgrade ??= new UpgradeSettings();
        project.Upgrade.LegacyApps ??= [];
        RemoveNulls(project.Upgrade.LegacyApps);
        foreach (var app in project.Upgrade.LegacyApps)
        {
            app.Name ??= string.Empty;
            app.Publisher ??= string.Empty;
            app.ProductCode ??= string.Empty;
            app.FromVersion ??= string.Empty;
            app.BelowVersion ??= string.Empty;
            app.Arguments ??= string.Empty;
        }

        project.Detection ??= new DetectionSettings();
        project.Detection.Rules ??= [];
        RemoveNulls(project.Detection.Rules);
        foreach (var rule in project.Detection.Rules)
        {
            rule.ProductCode ??= string.Empty;
            rule.ProductVersion ??= string.Empty;
            rule.Path ??= string.Empty;
            rule.Item ??= string.Empty;
            rule.Value ??= string.Empty;
            rule.DisplayName ??= string.Empty;
            rule.MinimumVersion ??= string.Empty;
            rule.PublisherFilter ??= string.Empty;
            rule.Script ??= string.Empty;
        }

        project.Detection.Requirements ??= new RequirementSettings();
        project.Intune ??= new IntuneSettings();
        project.Intune.Developer ??= string.Empty;
        project.Intune.Owner ??= string.Empty;
        project.Intune.Notes ??= string.Empty;
        project.Intune.InformationUrl ??= string.Empty;
        project.Intune.PrivacyUrl ??= string.Empty;
        project.Intune.Categories ??= string.Empty;
        project.Intune.ScopeTags ??= string.Empty;
        project.Intune.InstallExperience ??= "system";
        project.Intune.RestartBehavior ??= "basedOnReturnCode";
        project.Intune.DeployMode ??= string.Empty;
        project.Intune.InstallCommandOverride ??= string.Empty;
        project.Intune.UninstallCommandOverride ??= string.Empty;
        project.Intune.OutputFolder ??= string.Empty;
        project.Intune.ReturnCodes ??= new(ReturnCodeEntry.Defaults());
        RemoveNulls(project.Intune.ReturnCodes);
        foreach (var rc in project.Intune.ReturnCodes)
        {
            rc.Type ??= "success";
            rc.Note ??= string.Empty;
        }

        project.Toolkit ??= new ToolkitOptions();
        project.Toolkit.Version ??= string.Empty;
        project.Toolkit.DialogStyle ??= "Fluent";
        project.Toolkit.FluentAccentColor ??= string.Empty;
        project.Toolkit.FluentAccentColorDark ??= string.Empty;
        project.Toolkit.CompanyName ??= string.Empty;
        project.Toolkit.LogPath ??= string.Empty;
        project.Toolkit.LogPathNoAdminRights ??= string.Empty;
        project.Toolkit.LogStyle ??= string.Empty;
        project.Toolkit.FileCopyMode ??= string.Empty;
        project.Toolkit.MsiInstallParams ??= string.Empty;
        project.Toolkit.MsiSilentParams ??= string.Empty;
        project.Toolkit.MsiUninstallParams ??= string.Empty;
        project.Toolkit.MsiLoggingOptions ??= string.Empty;
        project.Toolkit.MsiLogPath ??= string.Empty;
        project.Toolkit.MsiLogPathNoAdminRights ??= string.Empty;
        project.Toolkit.CachePath ??= string.Empty;
        project.Toolkit.CachePathNoAdminRights ??= string.Empty;
        project.Toolkit.TempPath ??= string.Empty;
        project.Toolkit.TempPathNoAdminRights ??= string.Empty;
        project.Toolkit.RegPath ??= string.Empty;
        project.Toolkit.RegPathNoAdminRights ??= string.Empty;
        project.Toolkit.LanguageOverride ??= string.Empty;
        project.Toolkit.CustomLogName ??= string.Empty;
        project.Toolkit.BannerPath ??= string.Empty;
        project.Toolkit.Extensions ??= [];
        RemoveNulls(project.Toolkit.Extensions);
        project.Signing ??= new SigningSettings();
        project.Signing.Thumbprint ??= string.Empty;
        project.Signing.TimestampServer ??= string.Empty;
        project.Notes ??= string.Empty;
        project.Status ??= new ProjectStatus();
        project.Status.LastBuildFingerprint ??= string.Empty;
        project.Status.LastBuildOutput ??= string.Empty;
        project.Status.PreviousPackage ??= string.Empty;
        if (project.Status.LastTest is { } lastTest)
        {
            lastTest.Scenario ??= string.Empty;
            lastTest.Fingerprint ??= string.Empty;
        }

        if (project.Status.LastUpgradeTest is { } lastUpgrade)
        {
            lastUpgrade.Previous ??= string.Empty;
            lastUpgrade.PreviousFingerprint ??= string.Empty;
            lastUpgrade.Target ??= string.Empty;
        }
        project.Publishing ??= new PublishingSettings();
        project.Publishing.History ??= [];
        RemoveNulls(project.Publishing.History);
        foreach (var app in project.Publishing.History)
        {
            app.TenantId ??= string.Empty;
            app.AppId ??= string.Empty;
            app.DisplayName ??= string.Empty;
            app.Version ??= string.Empty;
            app.SupersededAppId ??= string.Empty;
            app.SupersededDisplayName ??= string.Empty;
            app.SupersededVersion ??= string.Empty;
            app.SupersededTypeFix();
        }

        project.Publishing.Remediations ??= [];
        RemoveNulls(project.Publishing.Remediations);
        foreach (var rem in project.Publishing.Remediations)
        {
            rem.TenantId ??= string.Empty;
            rem.ScriptId ??= string.Empty;
            rem.DisplayName ??= string.Empty;
            rem.ScriptsHash ??= string.Empty;
            rem.Scope ??= string.Empty;
        }
    }

    private static void SanitizeFlow(DeploymentFlow flow)
    {
        flow.Pre ??= [];
        flow.Main ??= [];
        flow.Post ??= [];
        RemoveNulls(flow.Pre);
        RemoveNulls(flow.Main);
        RemoveNulls(flow.Post);
        foreach (var step in flow.Pre.Concat(flow.Main).Concat(flow.Post))
        {
            step.Type ??= string.Empty;
            step.Note ??= string.Empty;
            step.Condition ??= new StepCondition();
            step.Condition.Value ??= string.Empty;
            step.Condition.Value2 ??= string.Empty;
            foreach (var key in step.Values.Keys.Where(k => step.Values[k] is null).ToList())
            {
                step.Values[key] = string.Empty;
            }
        }
    }

    private static void RemoveNulls<T>(IList<T> list)
        where T : class
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i] is null)
            {
                list.RemoveAt(i);
            }
        }
    }

    public static PackageProject Load(string path)
    {
        var content = File.ReadAllBytes(path);
        using var reader = new StreamReader(new MemoryStream(content));
        var project = Deserialize(reader.ReadToEnd());
        project.FilePath = Path.GetFullPath(path);
        project.FileHash = HashOf(content);
        return project;
    }

    private static string HashOf(byte[] content) => Convert.ToHexString(SHA256.HashData(content));

    /// <summary>Throws unless the file at <paramref name="path"/> is still exactly what the project was last read from or saved as.</summary>
    private static void EnsureUnchanged(PackageProject project, string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (project.FileHash is null || Convert.ToHexString(SHA256.HashData(stream)) != project.FileHash)
        {
            throw new IOException("The project file was changed since it was opened.");
        }
    }

    /// <summary>Take an independent copy while retaining the base for relative paths.</summary>
    public static PackageProject Snapshot(PackageProject project)
    {
        var copy = Deserialize(Serialize(project));
        copy.FilePath = project.FilePath;
        return copy;
    }

    /// <summary>Saves the project. Files inside the project folder are stored with relative paths.</summary>
    /// <param name="onlyIfUnchanged">True to throw, and write nothing, when the file isn't what this project last read or saved.</param>
    public static void Save(PackageProject project, string path, bool onlyIfUnchanged = false)
    {
        var full = Path.GetFullPath(path);
        if (onlyIfUnchanged)
        {
            EnsureUnchanged(project, full);
        }

        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);

        // Resolve against the old project directory. Keep the live objects (including the
        // paths bound to the UI) untouched until the new file is safely in place.
        string Rebase(string source) => MakeRelative(dir, project.ResolvePath(source));
        var saved = Snapshot(project);
        foreach (var file in saved.Files)
        {
            file.SourcePath = Rebase(file.SourcePath);
        }

        saved.App.IconPath = Rebase(saved.App.IconPath);
        saved.App.DarkIconPath = Rebase(saved.App.DarkIconPath);
        saved.App.TaskbarIconPath = Rebase(saved.App.TaskbarIconPath);
        saved.Toolkit.BannerPath = Rebase(saved.Toolkit.BannerPath);
        for (var i = 0; i < saved.Toolkit.Extensions.Count; i++)
        {
            var entry = saved.Toolkit.Extensions[i].Trim();
            if (entry.Contains('\\') || entry.Contains('/'))
            {
                var rebased = Rebase(Path.TrimEndingDirectorySeparator(entry));
                if (!string.IsNullOrWhiteSpace(rebased) && !rebased.Contains('\\') && !rebased.Contains('/'))
                {
                    rebased = "." + Path.DirectorySeparatorChar + rebased;
                }

                saved.Toolkit.Extensions[i] = rebased;
            }
        }

        var text = Serialize(saved);
        AtomicFile.WriteAllText(full, text, beforeReplacing: onlyIfUnchanged ? () => EnsureUnchanged(project, full) : null);

        project.FilePath = full;
        project.FileHash = HashOf(Encoding.UTF8.GetBytes(text));
        for (var i = 0; i < project.Files.Count; i++)
        {
            project.Files[i].SourcePath = saved.Files[i].SourcePath;
        }

        project.App.IconPath = saved.App.IconPath;
        project.App.DarkIconPath = saved.App.DarkIconPath;
        project.App.TaskbarIconPath = saved.App.TaskbarIconPath;
        project.Toolkit.BannerPath = saved.Toolkit.BannerPath;
        for (var i = 0; i < project.Toolkit.Extensions.Count && i < saved.Toolkit.Extensions.Count; i++)
        {
            project.Toolkit.Extensions[i] = saved.Toolkit.Extensions[i];
        }
    }

    private static string? ReadLegacyString(JsonElement root, string section, string property) =>
        root.TryGetProperty(section, out var obj) && obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static void SanitizeAnalysis(InstallerAnalysis analysis)
    {
        analysis.FileName ??= string.Empty;
        analysis.ProductName ??= string.Empty;
        analysis.ProductVersion ??= string.Empty;
        analysis.Manufacturer ??= string.Empty;
        analysis.Architecture ??= string.Empty;
        analysis.Language ??= string.Empty;
        analysis.ProductCode ??= string.Empty;
        analysis.UpgradeCode ??= string.Empty;
        analysis.PackageCode ??= string.Empty;
        analysis.AllUsers ??= string.Empty;
        if (analysis.PatchTargets is not null)
        {
            RemoveNulls(analysis.PatchTargets);
        }

        analysis.FileDescription ??= string.Empty;
        analysis.FileVersion ??= string.Empty;
        analysis.CompanyName ??= string.Empty;
        analysis.PackageIdentityName ??= string.Empty;
        analysis.PackagePublisher ??= string.Empty;
        analysis.SilentInstallArgs ??= string.Empty;
        analysis.SilentUninstallArgs ??= string.Empty;
        analysis.KnownApp ??= string.Empty;
        analysis.KnownUninstallType ??= string.Empty;

        analysis.Notes ??= [];
        RemoveNulls(analysis.Notes);
        analysis.Evidence ??= [];
        RemoveNulls(analysis.Evidence);
        analysis.MentionedSwitches ??= [];
        RemoveNulls(analysis.MentionedSwitches);
        if (analysis.ShortcutPrograms is not null)
        {
            RemoveNulls(analysis.ShortcutPrograms);
        }

        analysis.SwitchCandidates ??= [];
        RemoveNulls(analysis.SwitchCandidates);
        foreach (var candidate in analysis.SwitchCandidates)
        {
            candidate.Label ??= string.Empty;
            candidate.Install ??= string.Empty;
            candidate.Uninstall ??= string.Empty;
            candidate.Reason ??= string.Empty;
        }

        analysis.Properties ??= new(StringComparer.OrdinalIgnoreCase);
        foreach (var key in analysis.Properties.Keys.ToList())
        {
            analysis.Properties[key] ??= string.Empty;
        }

        if (analysis.Winget is { } winget)
        {
            winget.Id ??= string.Empty;
            winget.Version ??= string.Empty;
            winget.InstallerType ??= string.Empty;
            winget.Scope ??= string.Empty;
            winget.Silent ??= string.Empty;
            winget.ManifestUrl ??= string.Empty;
            winget.Problem ??= string.Empty;
            winget.ProductCode ??= string.Empty;
            winget.EntryInstallerType ??= string.Empty;
            winget.DisplayName ??= string.Empty;
            winget.DisplayVersion ??= string.Empty;
            winget.Publisher ??= string.Empty;
        }

        if (analysis.Help is { } help)
        {
            help.Argument ??= string.Empty;
            help.Text ??= string.Empty;
            help.Problem ??= string.Empty;
            help.Switches ??= [];
            RemoveNulls(help.Switches);
        }

        if (analysis.Options is { } options)
        {
            options.Problem ??= string.Empty;
            options.SwitchesFrom ??= string.Empty;
            options.FilesRead ??= [];
            RemoveNulls(options.FilesRead);
            options.Switches ??= [];
            RemoveNulls(options.Switches);
            options.Options ??= [];
            RemoveNulls(options.Options);
            foreach (var opt in options.Options)
            {
                opt.Name ??= string.Empty;
                opt.Prefix ??= string.Empty;
                opt.Label ??= string.Empty;
                opt.Description ??= string.Empty;
                opt.Default ??= string.Empty;
                opt.Example ??= string.Empty;
                opt.FoundIn ??= [];
                RemoveNulls(opt.FoundIn);
                opt.Choices ??= [];
                RemoveNulls(opt.Choices);
                foreach (var choice in opt.Choices)
                {
                    choice.Value ??= string.Empty;
                    choice.Label ??= string.Empty;
                }
            }

            options.Msis ??= [];
            RemoveNulls(options.Msis);
            foreach (var msi in options.Msis)
            {
                msi.File ??= string.Empty;
                msi.ProductName ??= string.Empty;
                msi.ProductVersion ??= string.Empty;
                msi.Manufacturer ??= string.Empty;
                msi.ProductCode ??= string.Empty;
                msi.UpgradeCode ??= string.Empty;
            }
        }

        if (analysis.InstalledApp is { } installed)
        {
            installed.Key ??= string.Empty;
            installed.DisplayName ??= string.Empty;
            installed.DisplayVersion ??= string.Empty;
            installed.Publisher ??= string.Empty;
            installed.InstallLocation ??= string.Empty;
            installed.MainFile ??= string.Empty;
            installed.MainFileVersion ??= string.Empty;
            installed.ProductCode ??= string.Empty;
        }

        if (analysis.Entry is { } entry)
        {
            entry.Key ??= string.Empty;
            entry.DisplayName ??= string.Empty;
            entry.DisplayVersion ??= string.Empty;
            entry.Publisher ??= string.Empty;
            entry.Scope ??= string.Empty;
            entry.Source ??= string.Empty;
        }
    }

    public static string MakeRelative(string baseDir, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(baseDir))
        {
            return path;
        }

        var trimmed = path.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
        {
            return path;
        }

        var relative = Path.GetRelativePath(baseDir.Trim(), trimmed);
        return relative is "." or ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative) ? trimmed : relative;
    }
}
