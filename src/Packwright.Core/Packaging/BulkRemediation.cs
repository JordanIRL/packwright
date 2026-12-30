using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>The stage a bulk remediation run is currently in.</summary>
public enum BulkRemediationStage
{
    Discovering,
    Analysing,
    Generating,
}

/// <summary>What happened for one remediation target or skipped/failed input during a bulk run.</summary>
public enum BulkRemediationOutcome
{
    Created,
    Updated,
    Unchanged,
    Skipped,
    Failed,
}

/// <summary>Options controlling a bulk removal remediation run.</summary>
public sealed class BulkRemediationOptions
{
    /// <summary>Which copies of each app the generated remediations remove.</summary>
    public RemovalScope Scope { get; init; } = RemovalScope.Everywhere;

    /// <summary>When true, input folders are scanned recursively (skipping linked folders).</summary>
    public bool IncludeSubfolders { get; init; }

    /// <summary>When true, Remediate.ps1 schedules a delayed Intune Management Extension check-in after verified removal.</summary>
    public bool RestartIntuneAfterRemoval { get; init; }

    /// <summary>When true, EXE installers are also looked up in the winget community catalogue for silent switches.</summary>
    public bool UseWingetLookup { get; init; }

    /// <summary>When true, EXE installers that may contain an MSI or lack recognised switches are unpacked to read options and embedded MSI codes.</summary>
    public bool ScanPackedContents { get; init; }

    /// <summary>When true, remediations built or exported from a project are replaced too. Otherwise they stay as they are.</summary>
    public bool ReplaceProjectRemediations { get; init; }

    /// <summary>Script author written to projects used during generation.</summary>
    public string Author { get; init; } = string.Empty;

    /// <summary>Company name used as the publisher in Publish-Remediation.ps1.</summary>
    public string Company { get; init; } = string.Empty;

    /// <summary>Optional Intune scope tag names (comma-separated) written to Publish-Remediation.ps1.</summary>
    public string ScopeTags { get; init; } = string.Empty;

    /// <summary>Optional signing settings applied to every generated remediation.</summary>
    public SigningSettings? Signing { get; init; }

    /// <summary>Signs the scripts when <see cref="Signing"/> is enabled. Defaults to <see cref="WindowsScriptSigner"/>.</summary>
    public IScriptSigner? Signer { get; init; }

    /// <summary>Looks up EXE switches in winget when <see cref="UseWingetLookup"/> is true. Defaults to <see cref="WingetLookup.Default"/>.</summary>
    public WingetLookup? Winget { get; init; }
}

/// <summary>Progress snapshot reported during <see cref="BulkRemediation.GenerateAsync"/>.</summary>
public sealed record BulkRemediationProgress(
    BulkRemediationStage Stage,
    int Completed,
    int Total,
    string CurrentFile,
    BulkRemediationItemResult? LatestResult = null);

/// <summary>Result for one generated remediation (possibly combined from multiple installers) or one skipped/failed input.</summary>
/// <param name="Publisher">The app's publisher, which tells it from another company's app with the same name.</param>
/// <param name="ProjectPath">The project whose scripts were kept, when there is one to open.</param>
public sealed record BulkRemediationItemResult(
    string SourcePath,
    IReadOnlyList<string> SourcePaths,
    string AppName,
    string DisplayName,
    string? OutputFolder,
    BulkRemediationOutcome Outcome,
    string Message,
    IReadOnlyList<string> Warnings,
    string Publisher = "",
    string? ProjectPath = null);

/// <summary>Preview of installer files found across a set of input files and folders.</summary>
public sealed record BulkRemediationDiscovery(
    IReadOnlyList<string> Installers,
    IReadOnlyList<BulkRemediationItemResult> Skipped,
    int IgnoredFileCount,
    IReadOnlyList<string> Warnings);

/// <summary>Summary of a completed or cancelled bulk remediation run.</summary>
public sealed record BulkRemediationResult(
    string OutputRoot,
    IReadOnlyList<BulkRemediationItemResult> Items,
    int IgnoredFileCount,
    IReadOnlyList<string> Warnings,
    bool Cancelled)
{
    public int CreatedCount => Items.Count(i => i.Outcome == BulkRemediationOutcome.Created);
    public int UpdatedCount => Items.Count(i => i.Outcome == BulkRemediationOutcome.Updated);
    public int UnchangedCount => Items.Count(i => i.Outcome == BulkRemediationOutcome.Unchanged);
    public int SkippedCount => Items.Count(i => i.Outcome == BulkRemediationOutcome.Skipped);
    public int FailedCount => Items.Count(i => i.Outcome == BulkRemediationOutcome.Failed);
}

/// <summary>
/// Discovers installers across files and folders, analyses them, and generates or updates removal remediations
/// in the remediations library in one batch.
/// </summary>
public static partial class BulkRemediation
{
    /// <summary>File extensions that can produce a standalone removal remediation.</summary>
    public static readonly IReadOnlySet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".msi",
        ".exe",
        ".msix",
        ".msixbundle",
        ".appx",
        ".appxbundle",
    };

    private sealed record AnalysedInstaller(
        string Path,
        InstallerAnalysis Analysis,
        PackageProject Project,
        RemovalPlan Plan,
        List<string> Warnings);

    private sealed record InternalDiscovery(
        List<string> Installers,
        List<BulkRemediationItemResult> PreItems,
        int IgnoredFileCount,
        List<string> Warnings);

    /// <summary>
    /// Scans <paramref name="inputPaths"/> (any mix of installer files and folders) and returns the supported installer
    /// paths found, explicitly chosen unsupported files, ignored non-installer file count, and any scan warnings.
    /// </summary>
    public static BulkRemediationDiscovery DiscoverInstallers(IReadOnlyList<string> inputPaths, bool includeSubfolders = false)
    {
        var internalResult = DiscoverInternal(inputPaths, includeSubfolders, includeMissingAsFailed: false, CancellationToken.None);
        return new BulkRemediationDiscovery(
            internalResult.Installers,
            internalResult.PreItems,
            internalResult.IgnoredFileCount,
            internalResult.Warnings);
    }

    /// <summary>
    /// Generates or updates removal remediations in <paramref name="outputRoot"/> for every supported installer in
    /// <paramref name="inputPaths"/>. Existing remediations for the same app and scope are updated in place while
    /// preserving Intune publish history, except ones made from a project, which stay unless the options say otherwise.
    /// </summary>
    public static async Task<BulkRemediationResult> GenerateAsync(
        IReadOnlyList<string> inputPaths,
        string outputRoot,
        BulkRemediationOptions? options = null,
        IProgress<BulkRemediationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new BulkRemediationOptions();
        var fullRoot = ValidateOutputRoot(outputRoot);

        // Validate signing upfront before analysing installers or touching disk.
        var signer = options.Signer ?? new WindowsScriptSigner();
        SigningCertificate? certificate = null;
        SigningSettings? signingSettings = null;
        if (options.Signing is { Enabled: true } rawSigning)
        {
            signingSettings = CloneSigning(rawSigning);
            certificate = ScriptSigning.FindCertificate(signingSettings, signer);
        }

        var batchWarnings = new List<string>();
        if (options.RestartIntuneAfterRemoval && options.Scope == RemovalScope.Everywhere)
        {
            batchWarnings.Add(
                "Triggering an Intune check-in in the removal remediation is intended for 'User profiles only' removals so a Required app reinstalls. With 'Every copy', the remediation removes Intune-managed copies too.");
        }

        progress?.Report(new BulkRemediationProgress(BulkRemediationStage.Discovering, 0, 0, string.Empty));
        var discovery = DiscoverInternal(inputPaths, options.IncludeSubfolders, includeMissingAsFailed: true, cancellationToken);
        batchWarnings.AddRange(discovery.Warnings);

        var items = new List<BulkRemediationItemResult>(discovery.PreItems);
        foreach (var preItem in discovery.PreItems)
        {
            progress?.Report(new BulkRemediationProgress(BulkRemediationStage.Discovering, 0, discovery.Installers.Count, Path.GetFileName(preItem.SourcePath), preItem));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new BulkRemediationResult(fullRoot, items, discovery.IgnoredFileCount, batchWarnings, Cancelled: true);
        }

        // Stage 2: Analyse and optionally enrich each discovered installer.
        var analysed = new List<AnalysedInstaller>();
        var winget = options.Winget ?? WingetLookup.Default;
        var wingetRateLimited = false;
        var totalInstallers = discovery.Installers.Count;

        for (var i = 0; i < totalInstallers; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new BulkRemediationResult(fullRoot, items, discovery.IgnoredFileCount, batchWarnings, Cancelled: true);
            }

            var path = discovery.Installers[i];
            var fileName = Path.GetFileName(path);
            progress?.Report(new BulkRemediationProgress(BulkRemediationStage.Analysing, i, totalInstallers, fileName));

            var (entry, immediateResult, hitRateLimit, cancelled) = await AnalyseInstallerAsync(
                path,
                options,
                winget,
                wingetRateLimited,
                cancellationToken).ConfigureAwait(false);

            if (hitRateLimit && !wingetRateLimited)
            {
                wingetRateLimited = true;
                batchWarnings.Add("GitHub's winget lookup limit was reached; remaining installers were analysed locally.");
            }

            if (cancelled || cancellationToken.IsCancellationRequested)
            {
                return new BulkRemediationResult(fullRoot, items, discovery.IgnoredFileCount, batchWarnings, Cancelled: true);
            }

            if (immediateResult is not null)
            {
                items.Add(immediateResult);
                progress?.Report(new BulkRemediationProgress(BulkRemediationStage.Analysing, i + 1, totalInstallers, fileName, immediateResult));
            }
            else if (entry is not null)
            {
                analysed.Add(entry);
            }
        }

        // Stage 3: Group analysed installers of the same app so they merge cleanly. Two companies' apps can share a name.
        var groups = new List<List<AnalysedInstaller>>();
        var groupsByName = new Dictionary<(string AppName, RemovalScope Scope), List<List<AnalysedInstaller>>>();
        foreach (var entry in analysed)
        {
            var key = (RemediationLibrary.EffectiveAppName(entry.Plan).ToLowerInvariant(), entry.Plan.Scope);
            if (!groupsByName.TryGetValue(key, out var named))
            {
                groupsByName[key] = named = [];
            }

            var matching = named.Where(g => g.Any(e => RemovalPlan.SameApp(e.Plan, entry.Plan))).ToList();
            var group = matching.FirstOrDefault();
            if (group is null)
            {
                group = [];
                named.Add(group);
                groups.Add(group);
            }

            // One installer can show that two groups are the same app, whichever order the files come in.
            foreach (var other in matching.Skip(1))
            {
                group.AddRange(other);
                named.Remove(other);
                groups.Remove(other);
            }

            group.Add(entry);
        }

        // Stage 4: Generate, compare, sign and atomically write each remediation.
        var allocatedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalGroups = groups.Count;

        for (var g = 0; g < totalGroups; g++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new BulkRemediationResult(fullRoot, items, discovery.IgnoredFileCount, batchWarnings, Cancelled: true);
            }

            var group = groups[g];
            var ordered = OrderGroupEntries(group);
            var primary = ordered[0];
            var mergedPlan = ordered.Count == 1
                ? primary.Plan
                : RemovalPlan.Merge(ordered.Select(e => e.Plan).ToList());
            var sourcePaths = ordered.Select(e => e.Path).ToList();
            var combinedWarnings = ordered
                .SelectMany(e => e.Warnings)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var fileName = Path.GetFileName(primary.Path);
            progress?.Report(new BulkRemediationProgress(BulkRemediationStage.Generating, g, totalGroups, fileName));

            BulkRemediationItemResult item;
            try
            {
                item = await Task.Run(
                    () => WriteGroup(
                        fullRoot,
                        primary.Project,
                        mergedPlan,
                        sourcePaths,
                        combinedWarnings,
                        allocatedFolders,
                        options.ReplaceProjectRemediations,
                        certificate,
                        signer,
                        cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new BulkRemediationResult(fullRoot, items, discovery.IgnoredFileCount, batchWarnings, Cancelled: true);
            }

            items.Add(item);
            progress?.Report(new BulkRemediationProgress(BulkRemediationStage.Generating, g + 1, totalGroups, fileName, item));
        }

        return new BulkRemediationResult(fullRoot, items, discovery.IgnoredFileCount, batchWarnings, Cancelled: false);
    }

    // ------------------------------------------------------------------ discovery

    private static string ValidateOutputRoot(string outputRoot)
    {
        if (string.IsNullOrWhiteSpace(outputRoot) || outputRoot.Contains('\0') || !Path.IsPathFullyQualified(outputRoot.Trim()))
        {
            throw new ArgumentException("Enter a full path for the remediations folder.", nameof(outputRoot));
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputRoot.Trim()));
        if (File.Exists(fullRoot))
        {
            throw new IOException($"'{fullRoot}' is a file, not a folder.");
        }

        if (RemediationLibrary.IsReparsePoint(new DirectoryInfo(fullRoot)))
        {
            throw new IOException($"'{fullRoot}' is a link. Choose another remediations folder.");
        }

        return fullRoot;
    }

    private static InternalDiscovery DiscoverInternal(
        IReadOnlyList<string>? inputPaths,
        bool includeSubfolders,
        bool includeMissingAsFailed,
        CancellationToken cancellationToken)
    {
        var installers = new List<string>();
        var preItems = new List<BulkRemediationItemResult>();
        var warnings = new List<string>();
        var ignoredFileCount = 0;

        if (inputPaths is null || inputPaths.Count == 0)
        {
            return new InternalDiscovery(installers, preItems, ignoredFileCount, warnings);
        }

        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenMissing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in inputPaths)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var trimmed = raw.Trim();
            string full;
            try
            {
                full = Path.GetFullPath(trimmed);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                if (includeMissingAsFailed && seenMissing.Add(trimmed))
                {
                    preItems.Add(new BulkRemediationItemResult(
                        trimmed,
                        [trimmed],
                        string.Empty,
                        string.Empty,
                        null,
                        BulkRemediationOutcome.Failed,
                        $"Invalid path: {ex.Message}",
                        []));
                }
                else
                {
                    warnings.Add($"Skipped invalid path '{trimmed}': {ex.Message}");
                }

                continue;
            }

            if (Directory.Exists(full))
            {
                ScanFolder(full, includeSubfolders, seenFiles, installers, ref ignoredFileCount, warnings, cancellationToken);
            }
            else if (File.Exists(full))
            {
                if (!seenFiles.Add(full))
                {
                    continue;
                }

                var ext = Path.GetExtension(full);
                if (SupportedExtensions.Contains(ext))
                {
                    installers.Add(full);
                }
                else
                {
                    preItems.Add(new BulkRemediationItemResult(
                        full,
                        [full],
                        string.Empty,
                        string.Empty,
                        null,
                        BulkRemediationOutcome.Skipped,
                        UnsupportedFileMessage(ext),
                        []));
                }
            }
            else
            {
                if (includeMissingAsFailed)
                {
                    if (seenMissing.Add(full))
                    {
                        preItems.Add(new BulkRemediationItemResult(
                            full,
                            [full],
                            string.Empty,
                            string.Empty,
                            null,
                            BulkRemediationOutcome.Failed,
                            "File or folder wasn't found.",
                            []));
                    }
                }
                else
                {
                    warnings.Add($"Couldn't find '{trimmed}'.");
                }
            }
        }

        return new InternalDiscovery(installers, preItems, ignoredFileCount, warnings);
    }

    private static void ScanFolder(
        string rootFolder,
        bool includeSubfolders,
        HashSet<string> seenFiles,
        List<string> installers,
        ref int ignoredFileCount,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var pending = new Queue<(string Dir, bool IsRoot)>();
        pending.Enqueue((rootFolder, true));

        while (pending.Count > 0)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var (dir, isRoot) = pending.Dequeue();
            DirectoryInfo info;
            try
            {
                info = new DirectoryInfo(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
            {
                warnings.Add($"Couldn't read '{dir}': {ex.Message}");
                continue;
            }

            if (!isRoot && RemediationLibrary.IsReparsePoint(info))
            {
                continue;
            }

            IEnumerable<FileInfo> files;
            try
            {
                files = info.GetFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Couldn't read '{dir}': {ex.Message}");
                continue;
            }

            foreach (var file in files)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                var fullFile = file.FullName;
                if (!seenFiles.Add(fullFile))
                {
                    continue;
                }

                if (SupportedExtensions.Contains(file.Extension))
                {
                    installers.Add(fullFile);
                }
                else
                {
                    ignoredFileCount++;
                }
            }

            if (!includeSubfolders)
            {
                continue;
            }

            IEnumerable<DirectoryInfo> subdirs;
            try
            {
                subdirs = info.GetDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Couldn't list subfolders of '{dir}': {ex.Message}");
                continue;
            }

            foreach (var sub in subdirs)
            {
                if (sub.Name.StartsWith(".packwright-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (RemediationLibrary.IsReparsePoint(sub))
                {
                    continue;
                }

                pending.Enqueue((sub.FullName, false));
            }
        }
    }

    private static string UnsupportedFileMessage(string extension) => extension.ToLowerInvariant() switch
    {
        ".msp" => "Patches (.msp) update an existing MSI and can't generate a standalone removal remediation.",
        ".mst" => "Windows Installer transforms (.mst) can't generate a standalone removal remediation.",
        ".zip" or ".7z" or ".cab" => "Archives aren't installers. Extract the installer first.",
        ".ps1" or ".cmd" or ".bat" or ".vbs" => "Scripts don't identify an installed app on their own.",
        _ => "File type isn't a supported Windows installer.",
    };

    // ------------------------------------------------------------------ analysis

    private static async Task<(AnalysedInstaller? Entry, BulkRemediationItemResult? Immediate, bool HitRateLimit, bool Cancelled)> AnalyseInstallerAsync(
        string path,
        BulkRemediationOptions options,
        WingetLookup winget,
        bool wingetRateLimited,
        CancellationToken cancellationToken)
    {
        var itemWarnings = new List<string>();
        var hitRateLimit = false;

        // Pre-check readability and non-zero length because InstallerAnalyzer catches file errors into Notes.
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length == 0)
            {
                return (null, MakeImmediate(path, BulkRemediationOutcome.Failed, "The file is empty.", itemWarnings), false, false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, MakeImmediate(path, BulkRemediationOutcome.Failed, ex.Message, itemWarnings), false, false);
        }

        InstallerAnalysis analysis;
        try
        {
            analysis = await Task.Run(() => InstallerAnalyzer.Analyze(path), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (null, null, false, true);
        }
        catch (Exception ex)
        {
            return (null, MakeImmediate(path, BulkRemediationOutcome.Failed, $"Couldn't analyse installer: {ex.Message}", itemWarnings), false, false);
        }

        var metadataError = analysis.Notes.FirstOrDefault(n => n.StartsWith("Couldn't read all metadata:", StringComparison.OrdinalIgnoreCase));

        // Catch corrupt/non-PE files renamed to .exe (no PE header, no recognised framework, no extracted metadata).
        if (analysis.Kind == InstallerKind.Exe
            && string.IsNullOrEmpty(analysis.Architecture)
            && analysis.Framework == InstallerFramework.Generic
            && string.IsNullOrEmpty(analysis.ProductName)
            && string.IsNullOrEmpty(analysis.FileDescription)
            && string.IsNullOrEmpty(analysis.CompanyName)
            && analysis.Entry is null
            && string.IsNullOrEmpty(analysis.KnownApp))
        {
            return (null, MakeImmediate(path, BulkRemediationOutcome.Failed, "The file isn't a valid Windows installer executable.", itemWarnings), false, false);
        }

        var project = ProjectFactory.CreateForRemovalFromInstaller(path, analysis, options.Author, options.Company);
        ApplyOptions(project, options);

        var file = project.Files[0];

        if (options.UseWingetLookup && analysis.Kind == InstallerKind.Exe && analysis.Confidence < Confidence.High && !wingetRateLimited)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return (null, null, false, true);
            }

            try
            {
                var before = analysis.SwitchCandidates.FirstOrDefault();
                var finding = await winget.FindAsync(analysis, path, analysis.InstallsForOneUser, cancellationToken).ConfigureAwait(false);
                WingetCatalog.Apply(analysis, finding, analysis.InstallsForOneUser);
                InstallerSwitches.TryAdoptSuggestion(project, file, before);
                if (!finding.Found && !string.IsNullOrWhiteSpace(finding.Problem) && IsWingetRateLimit(finding.Problem))
                {
                    itemWarnings.Add($"Winget lookup skipped: {finding.Problem}");
                    hitRateLimit = true;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (null, null, false, true);
            }
            catch (WingetUnavailableException ex)
            {
                itemWarnings.Add($"Winget lookup skipped: {ex.Message}");
                if (IsWingetRateLimit(ex.Message))
                {
                    hitRateLimit = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                itemWarnings.Add($"Winget lookup skipped: {ex.Message}");
            }
        }

        if (options.ScanPackedContents
            && analysis.Kind == InstallerKind.Exe
            && (analysis.ContainsMsi || analysis.Confidence < Confidence.High))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return (null, null, hitRateLimit, true);
            }

            try
            {
                var before = analysis.SwitchCandidates.FirstOrDefault();
                var finding = await Task.Run(() => InstallerContents.FindOptions(path, analysis, cancellationToken: cancellationToken), cancellationToken).ConfigureAwait(false);
                InstallerContents.Apply(analysis, finding);
                InstallerSwitches.TryAdoptSuggestion(project, file, before);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (null, null, hitRateLimit, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                itemWarnings.Add($"Couldn't inspect packed files: {ex.Message}");
            }
        }

        var plan = RemovalPlan.For(project);
        if (!plan.CanFind)
        {
            if (metadataError is not null)
            {
                return (null, MakeImmediate(path, BulkRemediationOutcome.Failed, metadataError, itemWarnings), hitRateLimit, false);
            }

            return (null, MakeImmediate(path, BulkRemediationOutcome.Skipped, RemovalPlan.CantFindMessage, itemWarnings), hitRateLimit, false);
        }

        if (analysis.Kind == InstallerKind.Exe && analysis.Confidence is Confidence.Low or Confidence.None)
        {
            itemWarnings.Add("Installer framework wasn't recognised; review the silent uninstall switches before publishing.");
        }

        return (new AnalysedInstaller(path, analysis, project, plan, itemWarnings), null, hitRateLimit, false);
    }

    /// <summary>Gives a project made from an installer the scope, Intune and signing choices of a run.</summary>
    public static void ApplyOptions(PackageProject project, BulkRemediationOptions options)
    {
        project.Intune.RemovalScope = options.Scope;
        project.Intune.RestartIntuneAfterRemoval = options.RestartIntuneAfterRemoval;
        project.Intune.ScopeTags = options.ScopeTags ?? string.Empty;
        if (options.Signing is { Enabled: true } signing)
        {
            project.Signing.Enabled = true;
            project.Signing.Thumbprint = signing.Thumbprint;
            project.Signing.TimestampServer = signing.TimestampServer;
            project.Signing.Remediation = true;
            project.Signing.PublishScripts = signing.PublishScripts;
        }
    }

    private static bool IsWingetRateLimit(string message) =>
        message.Contains("limit", StringComparison.OrdinalIgnoreCase)
        || message.Contains("turned the lookup away", StringComparison.OrdinalIgnoreCase)
        || message.Contains("60 lookups an hour", StringComparison.OrdinalIgnoreCase);

    private static BulkRemediationItemResult MakeImmediate(string path, BulkRemediationOutcome outcome, string message, IReadOnlyList<string> warnings) =>
        new(path, [path], string.Empty, string.Empty, null, outcome, message, warnings);

    // ------------------------------------------------------------------ grouping & ordering

    private static List<AnalysedInstaller> OrderGroupEntries(List<AnalysedInstaller> group) =>
        group.Count <= 1
            ? group
            : group
                .OrderByDescending(e => ParseLooseVersion(e.Project.App.Version))
                .ThenByDescending(e => KindRank(e.Analysis))
                .ThenBy(e => Path.GetFileName(e.Path), StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

    private static int KindRank(InstallerAnalysis analysis) => analysis.Kind switch
    {
        InstallerKind.Msi => 3,
        InstallerKind.Msix => 2,
        InstallerKind.Exe when !string.IsNullOrEmpty(analysis.KnownApp) || analysis.Confidence >= Confidence.High => 1,
        _ => 0,
    };

    [GeneratedRegex(@"\d+(?:\.\d+)*")]
    private static partial Regex VersionNumbers();

    private static Version ParseLooseVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new Version(0, 0, 0, 0);
        }

        var match = VersionNumbers().Match(raw);
        if (!match.Success)
        {
            return new Version(0, 0, 0, 0);
        }

        var parts = match.Value.Split('.');
        int Part(int index) => index < parts.Length && int.TryParse(parts[index], out var n) && n >= 0 ? n : 0;
        return new Version(Part(0), Part(1), Part(2), Part(3));
    }

    // ------------------------------------------------------------------ generation & library write

    private static BulkRemediationItemResult WriteGroup(
        string fullRoot,
        PackageProject project,
        RemovalPlan plan,
        IReadOnlyList<string> sourcePaths,
        IReadOnlyList<string> warnings,
        HashSet<string> allocatedFolders,
        bool replaceProjectRemediations,
        SigningCertificate? certificate,
        IScriptSigner signer,
        CancellationToken cancellationToken)
    {
        var primarySource = sourcePaths[0];
        var itemWarnings = warnings.ToList();
        BulkRemediationItemResult Result(BulkRemediationOutcome outcome, string message, string? folder, string? projectPath = null) =>
            new(primarySource, sourcePaths, RemediationLibrary.EffectiveAppName(plan), plan.DisplayName, folder, outcome, message, itemWarnings, plan.Publisher, projectPath);

        string target;
        string firstChoice;
        try
        {
            target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RemediationLibrary.FolderFor(fullRoot, plan, projectPath: null, allocatedFolders)));
            firstChoice = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RemediationLibrary.NumberedFolder(fullRoot, plan)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Result(BulkRemediationOutcome.Failed, ex.Message, null);
        }

        if (!string.Equals(Path.GetDirectoryName(target), fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            return Result(BulkRemediationOutcome.Failed, "The remediation folder must be directly inside the remediations folder.", null);
        }

        if (RemediationLibrary.IsReparsePoint(new DirectoryInfo(target)))
        {
            return Result(BulkRemediationOutcome.Failed, $"'{target}' is a link. Choose another remediations folder.", target);
        }

        allocatedFolders.Add(target);

        var existedBefore = Directory.Exists(target)
            && File.Exists(Path.Combine(target, RemovalRemediation.DetectionFile))
            && File.Exists(Path.Combine(target, RemovalRemediation.RemediationFile));

        var toSign = SigningPlan.InExport(project);
        string? stage = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(fullRoot);
            stage = Directory.CreateDirectory(Path.Combine(fullRoot, $".packwright-{Guid.NewGuid():N}")).FullName;

            RemovalRemediation.WriteTo(stage, project, plan);

            if (existedBefore && IsUnchanged(target, stage, plan, project.Signing, toSign, certificate, signer, cancellationToken))
            {
                RemediationLibrary.UpdateSourcePaths(target, sourcePaths);
                return Result(BulkRemediationOutcome.Unchanged, FormatOutcomeMessage(BulkRemediationOutcome.Unchanged, sourcePaths), target);
            }

            if (existedBefore && RemediationLibrary.ReadSavedRecord(target) is { IsFromProject: true } made)
            {
                if (!replaceProjectRemediations)
                {
                    var projectName = Path.GetFileName(made.ProjectPath);
                    return Result(BulkRemediationOutcome.Skipped,
                        projectName.Length == 0 ? "Kept the scripts exported from a project."
                            : File.Exists(made.ProjectPath) ? $"Kept the scripts from {projectName}. Open the project to change them."
                            : $"Kept the scripts from {projectName}, which was moved or deleted.",
                        target, projectName.Length == 0 ? null : made.ProjectPath);
                }

                itemWarnings.Add("The project's own cleanup, processes and scope tags aren't in the new scripts.");
            }
            else if (!existedBefore && !string.Equals(target, firstChoice, StringComparison.OrdinalIgnoreCase))
            {
                itemWarnings.Add($"Saved in '{Path.GetFileName(target)}', as '{Path.GetFileName(firstChoice)}' isn't known to be for the same app.");
            }

            if (certificate is not null && toSign.Count > 0)
            {
                ScriptSigning.Sign(stage, toSign, certificate, project.Signing, signer, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Read existing record (and any manual Publish-Result.json) before replacing files.
            var record = Directory.Exists(target) ? RemediationLibrary.ReadRecord(target) : new RemediationRecord();

            if (RemediationLibrary.IsReparsePoint(new DirectoryInfo(target)))
            {
                throw new IOException($"'{target}' is a link. Choose another remediations folder.");
            }

            Directory.CreateDirectory(target);
            foreach (var name in RemovalRemediation.OutputFiles)
            {
                var destination = Path.Combine(target, name);
                RemediationLibrary.ClearReadOnlyIfPresent(destination);
                File.Move(Path.Combine(stage, name), destination, overwrite: true);
            }

            // A result from publishing the previous scripts doesn't belong to these scripts.
            FileTree.DeleteFile(Path.Combine(target, IntunePublisher.ResultName));

            // Scripts that were chosen to replace a project's no longer come from it.
            RemediationLibrary.SaveRecord(target, record, plan, projectPath: replaceProjectRemediations ? string.Empty : null, published: null, fromProject: false, sourcePaths);

            var outcome = existedBefore ? BulkRemediationOutcome.Updated : BulkRemediationOutcome.Created;
            return Result(outcome, FormatOutcomeMessage(outcome, sourcePaths), target);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SigningException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Result(BulkRemediationOutcome.Failed, ex.Message, target);
        }
        finally
        {
            if (stage is not null)
            {
                FileTree.TryDelete(stage);
            }
        }
    }

    private static bool IsUnchanged(
        string target,
        string stage,
        RemovalPlan plan,
        SigningSettings signing,
        IReadOnlyList<SigningFile> toSign,
        SigningCertificate? certificate,
        IScriptSigner signer,
        CancellationToken cancellationToken)
    {
        var saved = RemediationLibrary.ReadSavedRecord(target);
        if (saved is null
            || !string.Equals(saved.AppName.Trim(), RemediationLibrary.EffectiveAppName(plan), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(saved.DisplayName, plan.DisplayName, StringComparison.Ordinal)
            || !string.Equals(saved.Scope, RemediationLibrary.ScopeLabel(plan.Scope), StringComparison.Ordinal))
        {
            return false;
        }

        var signedByName = toSign.ToDictionary(f => Path.GetFileName(f.Path), StringComparer.OrdinalIgnoreCase);

        foreach (var name in RemovalRemediation.OutputFiles)
        {
            var existingPath = Path.Combine(target, name);
            if (!File.Exists(existingPath))
            {
                return false;
            }

            var stagedBytes = File.ReadAllBytes(Path.Combine(stage, name));
            var existingBytes = File.ReadAllBytes(existingPath);

            if (!name.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
            {
                if (!existingBytes.AsSpan().SequenceEqual(stagedBytes))
                {
                    return false;
                }

                continue;
            }

            var stagedText = ScriptSigning.EncodingOf(stagedBytes).GetString(stagedBytes);
            var existingText = ScriptSigning.EncodingOf(existingBytes).GetString(existingBytes);
            SigningFile? signingFile = null;
            var shouldBeSigned = certificate is not null && signedByName.TryGetValue(name, out signingFile);
            var hasSignature = ScriptSigning.HasSignature(existingText);

            if (shouldBeSigned != hasSignature)
            {
                return false;
            }

            var existingBare = hasSignature ? ScriptSigning.WithoutSignature(existingText) : existingText;
            if (shouldBeSigned && signingFile is { HasIntuneLimit: false } && existingBare.StartsWith('\uFEFF'))
            {
                // ScriptSigning.Prepare adds a UTF-8 BOM to non-Intune-limited scripts containing non-ASCII characters.
                existingBare = existingBare[1..];
            }

            if (!string.Equals(existingBare, stagedText, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (certificate is not null && toSign.Count > 0)
        {
            var existingSignedPaths = toSign.Select(f => Path.Combine(target, f.Path)).ToList();
            var timestampRequired = !string.IsNullOrWhiteSpace(signing.TimestampServer);
            IReadOnlyList<ScriptSignature> signatures;
            try
            {
                signatures = signer.Read(existingSignedPaths, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is SigningException or IOException or UnauthorizedAccessException)
            {
                return false;
            }

            if (signatures.Count != existingSignedPaths.Count)
            {
                return false;
            }

            foreach (var signature in signatures)
            {
                if (signature.Status != ScriptSignature.Valid
                    || !string.Equals(signature.Thumbprint, certificate.Thumbprint, StringComparison.OrdinalIgnoreCase)
                    || (timestampRequired && !signature.HasTimestamp))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static string FormatOutcomeMessage(BulkRemediationOutcome outcome, IReadOnlyList<string> sourcePaths)
    {
        if (sourcePaths.Count > 1)
        {
            var names = string.Join(", ", sourcePaths.Select(Path.GetFileName));
            return outcome switch
            {
                BulkRemediationOutcome.Created => $"Created from {sourcePaths.Count} installers ({names}).",
                BulkRemediationOutcome.Updated => $"Updated from {sourcePaths.Count} installers ({names}).",
                BulkRemediationOutcome.Unchanged => $"Already up to date ({sourcePaths.Count} installers: {names}).",
                _ => string.Empty,
            };
        }

        return outcome switch
        {
            BulkRemediationOutcome.Created => "Created remediation scripts.",
            BulkRemediationOutcome.Updated => "Updated existing remediation scripts.",
            BulkRemediationOutcome.Unchanged => "Already up to date.",
            _ => string.Empty,
        };
    }

    private static SigningSettings CloneSigning(SigningSettings source) => new()
    {
        Enabled = source.Enabled,
        Thumbprint = source.Thumbprint,
        TimestampServer = source.TimestampServer,
        Remediation = true,
        PublishScripts = source.PublishScripts,
    };
}
