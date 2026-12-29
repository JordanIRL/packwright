using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>Which compiled PSAppDeployToolkit UI layout a toolkit folder ships.</summary>
public enum ToolkitUiLayout
{
    Unsupported,
    V41,
    V42,
}

public sealed record PreviewProcessItem(string Name, string Description);

public sealed record WelcomePreviewSpec(
    IReadOnlyList<PreviewProcessItem> Processes,
    int? DeferralsRemaining,
    DateTime? DeferralDeadline,
    bool UnlimitedDeferrals,
    int? CountdownSeconds,
    bool ForcedCountdown,
    bool HideCloseButton,
    bool AllowMinimize,
    string CustomMessage,
    Dictionary<string, object?> Strings);

public sealed record ProgressPreviewSpec(
    string StatusMessage,
    string StatusMessageDetail,
    double? ProgressPercent);

public sealed record CompletionPreviewSpec(
    string Message,
    string ButtonText);

public sealed record RestartPreviewSpec(
    int? CountdownSeconds,
    int? CountdownNoHideSeconds,
    bool NoCountdown,
    bool AllowCancel,
    bool NoForceCloseApps,
    string ShutdownReasonText,
    Dictionary<string, object?> Strings);

/// <summary>Everything needed to render the real PSAppDeployToolkit Fluent dialogs for a project.</summary>
public sealed record DialogPreviewRequest
{
    public required string ToolkitPath { get; init; }
    public string ToolkitVersion { get; init; } = string.Empty;
    public required DeploymentType DeploymentType { get; init; }
    public required bool DarkMode { get; init; }
    public required string Language { get; init; }
    public required string AppTitle { get; init; }
    public required string Subtitle { get; init; }
    public required string AppIconPath { get; init; }
    public required string AppDarkIconPath { get; init; }
    public required string AppTaskbarIconPath { get; init; }
    public required string AppBannerPath { get; init; }
    public int? AccentColor { get; init; }
    public int? DarkAccentColor { get; init; }
    public WelcomePreviewSpec? Welcome { get; init; }
    public ProgressPreviewSpec? Progress { get; init; }
    public CompletionPreviewSpec? Completion { get; init; }
    public RestartPreviewSpec? Restart { get; init; }

    public bool HasAnyDialog => Welcome is not null || Progress is not null || Completion is not null || Restart is not null;

    /// <summary>Builds a preview request matching the exact assets, colours, wording and localisation a built package uses.</summary>
    public static DialogPreviewRequest FromProject(
        PackageProject project,
        DeploymentType type,
        bool darkMode,
        string toolkitPath,
        string? defaultLogoPath = null,
        string? defaultDarkLogoPath = null,
        string? defaultTaskbarIconPath = null)
    {
        var toolkit = ToolkitLibrary.Inspect(toolkitPath);
        var ux = project.Experience;
        var welcome = ux.GetWelcome(type);
        var processes = ux.ProcessesToClose
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .Select(p => new PreviewProcessItem(
                ScriptGenerator.NormalizeProcessName(p.Name),
                string.IsNullOrWhiteSpace(p.Description) ? ScriptGenerator.NormalizeProcessName(p.Name) : p.Description.Trim()))
            .ToList();

        var (effectiveCulture, stringsData) = LoadEffectiveStrings(toolkitPath, project);
        var companyName = project.Toolkit.CompanyName.Trim();

        var subtitle = Psd1Reader.GetString(stringsData, $"ProgressPrompt.Subtitle.{type}")
            ?? Psd1Reader.GetString(stringsData, $"CloseAppsPrompt.Fluent.Subtitle.{type}")
            ?? Psd1Patcher.DialogSubtitle(companyName, project.App.Version, type, useConfigToken: false);

        var title = project.App.EffectiveInstallTitle;
        if (string.IsNullOrWhiteSpace(title))
        {
            title = "Application name";
        }

        // Resolve assets using the same precedence as PackageBuilder.
        var defaultToolkitIcon = Path.Combine(toolkitPath, "Assets", "AppIcon.png");
        var defaultToolkitBanner = Path.Combine(toolkitPath, "Assets", "Banner.Classic.png");

        var hasOwnLight = project.App.HasIcon;
        var appIcon = FirstExistingImage(
            project.App.UsesInstallerIcon ? AppIcon.FileFor(project.App.InstallerIcon!) : hasOwnLight ? project.ResolvePath(project.App.IconPath) : null,
            !hasOwnLight ? defaultLogoPath : null,
            defaultToolkitIcon,
            AppIcon.IsSupportedPath);

        var hasOwnDark = !string.IsNullOrWhiteSpace(project.App.DarkIconPath);
        var appDarkIcon = FirstExistingImage(
            hasOwnDark ? project.ResolvePath(project.App.DarkIconPath) : null,
            (!hasOwnDark && !hasOwnLight) ? defaultDarkLogoPath : null,
            appIcon,
            AppIcon.IsSupportedPath);

        var hasOwnTaskbar = !string.IsNullOrWhiteSpace(project.App.TaskbarIconPath);
        var appTaskbarIcon = FirstExistingImage(
            hasOwnTaskbar ? project.ResolvePath(project.App.TaskbarIconPath) : null,
            !hasOwnTaskbar ? defaultTaskbarIconPath : null,
            appIcon,
            AppIcon.IsSupportedTaskbarIconPath);

        var appBanner = FirstExistingImage(
            !string.IsNullOrWhiteSpace(project.Toolkit.BannerPath) ? project.ResolvePath(project.Toolkit.BannerPath) : null,
            null,
            defaultToolkitBanner,
            _ => true);

        var accent = ParseAccentInt(project.Toolkit.FluentAccentColor);
        var darkAccent = ParseAccentInt(project.Toolkit.FluentAccentColorDark) ?? accent;

        // Welcome dialog spec
        WelcomePreviewSpec? welcomeSpec = null;
        var showWelcome = !welcome.Silent && (welcome.Mode == WelcomeMode.Always || (welcome.Mode == WelcomeMode.WhenAppsToClose && processes.Count > 0));
        if (showWelcome)
        {
            var canDefer = welcome.AllowDefer || (welcome.AllowDeferOnlyWhenAppsOpen && processes.Count > 0);
            int? deferTimes = canDefer && welcome.DeferTimes is > 0 ? welcome.DeferTimes.Value : null;
            DateTime? deferDeadline = null;
            if (canDefer && welcome.DeferDeadline is { } explicitDeadline)
            {
                deferDeadline = explicitDeadline;
            }
            else if (canDefer && welcome.DeferDays is { } days && double.IsFinite(days) && days > 0)
            {
                // Round to the current minute so cache keys stay stable while editing other fields.
                var now = DateTime.Now;
                var roundedNow = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Kind);
                try
                {
                    deferDeadline = roundedNow.AddDays(days);
                }
                catch (ArgumentOutOfRangeException)
                {
                    deferDeadline = null;
                }
            }

            var unlimitedDeferrals = canDefer && deferTimes is null && deferDeadline is null;
            var countdown = welcome.ForceCloseProcessesCountdown is > 0 && processes.Count > 0 ? welcome.ForceCloseProcessesCountdown
                : welcome.CloseProcessesCountdown is > 0 && processes.Count > 0 ? welcome.CloseProcessesCountdown
                : canDefer && welcome.ForceCountdown is > 0 ? welcome.ForceCountdown
                : null;
            var forcedCountdown = (welcome.ForceCloseProcessesCountdown is > 0 && processes.Count > 0)
                || (canDefer && welcome.ForceCountdown is > 0 && !(welcome.CloseProcessesCountdown is > 0 && processes.Count > 0));

            var closeStrings = ExtractDictionary(stringsData, "CloseAppsPrompt");
            welcomeSpec = new WelcomePreviewSpec(
                Processes: processes,
                DeferralsRemaining: deferTimes,
                DeferralDeadline: deferDeadline,
                UnlimitedDeferrals: unlimitedDeferrals,
                CountdownSeconds: countdown,
                ForcedCountdown: forcedCountdown,
                HideCloseButton: welcome.HideCloseButton,
                AllowMinimize: welcome.AllowMinimize,
                CustomMessage: ux.WelcomeCustomMessage.Trim(),
                Strings: closeStrings);
        }

        // Progress dialog spec
        ProgressPreviewSpec? progressSpec = null;
        var progress = ux.GetProgress(type);
        if (progress.Enabled)
        {
            var plan = LiveProgress.PlanFor(project, type);
            var defaultProgMsg = Psd1Reader.GetString(stringsData, $"ProgressPrompt.Message.{type}")
                ?? Psd1Patcher.DefaultProgressMessage(type);
            var defaultProgDetail = Psd1Reader.GetString(stringsData, $"ProgressPrompt.MessageDetail.{type}")
                ?? Psd1Patcher.DefaultProgressDetail;
            var baseMessage = string.IsNullOrWhiteSpace(progress.StatusMessage) ? defaultProgMsg : progress.StatusMessage.Trim();
            var baseDetail = string.IsNullOrWhiteSpace(progress.StatusMessageDetail) ? defaultProgDetail : progress.StatusMessageDetail.Trim();

            string statusMsg;
            string statusDetail;
            double? pct;
            if (plan.UsesPercentage)
            {
                pct = 64.0;
                statusMsg = LiveProgress.FormatPercentMessage(baseMessage, 64);
                statusDetail = type switch
                {
                    DeploymentType.Uninstall => "Removing files",
                    DeploymentType.Repair => "Updating files",
                    _ => "Copying new files",
                };
            }
            else if (plan.UsesProcessTimer)
            {
                pct = null;
                statusMsg = baseMessage;
                statusDetail = string.IsNullOrWhiteSpace(progress.StatusMessageDetail)
                    ? "Elapsed time: 0:25"
                    : $"{baseDetail} · 0:25";
            }
            else
            {
                pct = null;
                statusMsg = baseMessage;
                statusDetail = baseDetail;
            }

            progressSpec = new ProgressPreviewSpec(statusMsg, statusDetail, pct);
        }

        // Completion prompt spec (Install only)
        CompletionPreviewSpec? completionSpec = null;
        var completion = ux.CompletionPrompt;
        if (type == DeploymentType.Install && completion.Enabled && !string.IsNullOrWhiteSpace(completion.Message))
        {
            var button = string.IsNullOrWhiteSpace(completion.ButtonText) ? "OK" : completion.ButtonText.Trim();
            completionSpec = new CompletionPreviewSpec(completion.Message.Trim(), button);
        }

        // Restart prompt spec (Install only)
        RestartPreviewSpec? restartSpec = null;
        var restart = ux.RestartPrompt;
        if (type == DeploymentType.Install && restart.Enabled)
        {
            var restartStrings = ExtractDictionary(stringsData, "RestartPrompt");
            restartSpec = new RestartPreviewSpec(
                CountdownSeconds: restart.NoCountdown ? null : (restart.CountdownSeconds ?? 60),
                CountdownNoHideSeconds: restart.NoCountdown ? null : restart.CountdownNoHideSeconds,
                NoCountdown: restart.NoCountdown,
                AllowCancel: restart.AllowCancel,
                NoForceCloseApps: restart.NoForceCloseApps,
                ShutdownReasonText: restart.ShutdownReasonText.Trim(),
                Strings: restartStrings);
        }

        return new DialogPreviewRequest
        {
            ToolkitPath = toolkitPath,
            ToolkitVersion = toolkit?.Version ?? string.Empty,
            DeploymentType = type,
            DarkMode = darkMode,
            Language = effectiveCulture,
            AppTitle = title,
            Subtitle = subtitle,
            AppIconPath = appIcon,
            AppDarkIconPath = appDarkIcon,
            AppTaskbarIconPath = appTaskbarIcon,
            AppBannerPath = appBanner,
            AccentColor = accent,
            DarkAccentColor = darkAccent,
            Welcome = welcomeSpec,
            Progress = progressSpec,
            Completion = completionSpec,
            Restart = restartSpec,
        };
    }

    internal static (string CultureName, Dictionary<string, object?> Data) LoadEffectiveStrings(string toolkitPath, PackageProject project)
    {
        var overrideLang = project.Toolkit.LanguageOverride.Trim();
        var effectiveCulture = overrideLang.Length > 0 ? overrideLang : CultureInfo.CurrentUICulture.Name;
        var stringsRoot = Path.Combine(toolkitPath, "Strings");
        var defaultFile = Path.Combine(stringsRoot, "strings.psd1");

        string? localizedFile = null;
        if (Directory.Exists(stringsRoot))
        {
            foreach (var candidate in CandidateLocaleFolders(effectiveCulture))
            {
                if (candidate.Equals("en", StringComparison.OrdinalIgnoreCase)
                    || candidate.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                var path = Path.Combine(stringsRoot, candidate, "strings.psd1");
                if (File.Exists(path))
                {
                    localizedFile = path;
                    break;
                }
            }
        }

        var sourceFile = localizedFile ?? defaultFile;
        if (!File.Exists(sourceFile))
        {
            return (effectiveCulture, new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase));
        }

        var raw = File.ReadAllText(sourceFile);
        var patches = localizedFile is not null
            ? Psd1Patcher.LocalizedStringsPatches(raw, project)
            : Psd1Patcher.StringsPatches(project);
        var patched = patches.Count > 0 ? Psd1Patcher.Apply(raw, patches, out _) : raw;
        var parsed = Psd1Reader.Read(patched);
        var company = project.Toolkit.CompanyName.Trim();
        ResolveTokensInPlace(parsed, company);
        return (effectiveCulture, parsed);
    }

    private static IEnumerable<string> CandidateLocaleFolders(string cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            yield break;
        }

        var trimmed = cultureName.Trim();
        if (trimmed is "." or ".." || trimmed.IndexOfAny(['\\', '/', ':']) >= 0 || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            yield break;
        }

        yield return trimmed;
        var dash = trimmed.IndexOf('-');
        if (dash > 0)
        {
            yield return trimmed[..dash];
        }
    }

    private static void ResolveTokensInPlace(Dictionary<string, object?> dict, string companyName)
    {
        foreach (var key in dict.Keys.ToList())
        {
            var value = dict[key];
            if (value is Dictionary<string, object?> child)
            {
                ResolveTokensInPlace(child, companyName);
            }
            else if (value is string text && text.Contains(@"{Toolkit\CompanyName}", StringComparison.Ordinal))
            {
                var replaced = text.Replace(@"{Toolkit\CompanyName}", companyName, StringComparison.Ordinal);
                if (companyName.Length == 0)
                {
                    replaced = replaced.TrimStart(' ', '-', '·', '–', '—');
                }

                dict[key] = replaced;
            }
        }
    }

    private static Dictionary<string, object?> ExtractDictionary(Dictionary<string, object?> root, string key) =>
        root.TryGetValue(key, out var value) && value is Dictionary<string, object?> dict
            ? dict
            : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    private static string FirstExistingImage(string? primary, string? secondary, string fallback, Func<string?, bool> isSupported)
    {
        foreach (var candidate in new[] { primary, secondary, fallback })
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var trimmed = candidate.Trim();
            if (isSupported(trimmed) && File.Exists(trimmed))
            {
                return trimmed;
            }
        }

        return File.Exists(fallback) ? fallback : string.Empty;
    }

    internal static int? ParseAccentInt(string? value)
    {
        var normalized = Psd1Patcher.NormalizeAccent(value ?? string.Empty);
        if (normalized is null || normalized.Length != 10)
        {
            return null;
        }

        return uint.TryParse(normalized.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb)
            ? unchecked((int)argb)
            : null;
    }
}

/// <summary>Rendered PNG bytes for the visible dialogs in a <see cref="DialogPreviewRequest"/>.</summary>
public sealed record DialogPreviewResult
{
    public byte[]? WelcomePng { get; init; }
    public byte[]? ProgressPng { get; init; }
    public byte[]? CompletionPng { get; init; }
    public byte[]? RestartPng { get; init; }
    public string ToolkitVersion { get; init; } = string.Empty;
    public string? Error { get; init; }

    public bool HasAnyImage => WelcomePng is not null || ProgressPng is not null || CompletionPng is not null || RestartPng is not null;
}

/// <summary>
/// Manages a persistent out-of-process Windows PowerShell 5.1 / WPF worker that renders real
/// PSAppDeployToolkit 4.1 and 4.2 Fluent dialogs into PNG bytes, with per-dialog LRU caching.
/// </summary>
public sealed class PsadtDialogPreviewRenderer : IDisposable
{
    private const int MaxCacheEntries = 64;
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(20);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, byte[] Png)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, byte[] Png)> _lru = [];
    private readonly Queue<string> _stderrTail = new();
    private readonly object _stderrLock = new();
    private readonly object _workerLock = new();

    private Process? _worker;
    private string? _workerToolkitPath;
    private ToolkitUiLayout _workerLayout;
    private int? _workerV41AccentColor;
    private string? _scriptPath;
    private int _nextRequestId;
    private int _activeUsers = 1;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Checks whether <paramref name="toolkitPath"/> ships real compiled PSADT 4.1 or 4.2 dialog assemblies.</summary>
    public static ToolkitUiLayout DetectLayout(string? toolkitPath)
    {
        if (string.IsNullOrWhiteSpace(toolkitPath) || !Directory.Exists(toolkitPath))
        {
            return ToolkitUiLayout.Unsupported;
        }

        var v42Dir = Path.Combine(toolkitPath, "PSAppDeployToolkit", "lib", "net472");
        if (File.Exists(Path.Combine(v42Dir, "PSADT.UserInterface.Interfaces.dll"))
            && File.Exists(Path.Combine(v42Dir, "PSADT.UserInterface.dll"))
            && File.Exists(Path.Combine(v42Dir, "Fluence.Wpf.dll")))
        {
            return ToolkitUiLayout.V42;
        }

        var v41Dir = Path.Combine(toolkitPath, "PSAppDeployToolkit", "lib");
        if (File.Exists(Path.Combine(v41Dir, "PSADT.UserInterface.dll"))
            && File.Exists(Path.Combine(v41Dir, "iNKORE.UI.WPF.Modern.dll")))
        {
            return ToolkitUiLayout.V41;
        }

        return ToolkitUiLayout.Unsupported;
    }

    public static bool CanRenderToolkit(string? toolkitPath) => DetectLayout(toolkitPath) != ToolkitUiLayout.Unsupported;

    /// <summary>
    /// Renders the requested dialogs (serving unchanged dialogs straight from the in-memory cache).
    /// Cancelling stops a request that is still waiting for the worker. Once rendering has started it runs to
    /// the end, bounded by the startup and render timeouts, so the worker stays warm for the next edit and the
    /// finished dialogs are cached.
    /// </summary>
    public async Task<DialogPreviewResult> RenderAsync(DialogPreviewRequest request, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _activeUsers);
        var gateAcquired = false;
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            var layout = DetectLayout(request.ToolkitPath);
            if (layout == ToolkitUiLayout.Unsupported)
            {
                return new DialogPreviewResult
                {
                    ToolkitVersion = request.ToolkitVersion,
                    Error = "The selected toolkit doesn't include compiled Fluent dialog assemblies.",
                };
            }

            if (!request.HasAnyDialog)
            {
                return new DialogPreviewResult
                {
                    ToolkitVersion = request.ToolkitVersion,
                };
            }

            var sharedHash = ComputeSharedFingerprint(request);
            var welcomeKey = request.Welcome is null ? null : DialogCacheKey("welcome", sharedHash, request.Welcome);
            var progressKey = request.Progress is null ? null : DialogCacheKey("progress", sharedHash, request.Progress);
            var completionKey = request.Completion is null ? null : DialogCacheKey("completion", sharedHash, request.Completion);
            var restartKey = request.Restart is null ? null : DialogCacheKey("restart", sharedHash, request.Restart);

            using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token))
            {
                try
                {
                    await _gate.WaitAsync(waitCts.Token).ConfigureAwait(false);
                    gateAcquired = true;
                }
                catch (OperationCanceledException) when (IsDisposed && !ct.IsCancellationRequested)
                {
                    throw new ObjectDisposedException(nameof(PsadtDialogPreviewRenderer));
                }
            }

            try
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);

                byte[]? welcomePng = welcomeKey is not null ? TryGetCached(welcomeKey) : null;
                byte[]? progressPng = progressKey is not null ? TryGetCached(progressKey) : null;
                byte[]? completionPng = completionKey is not null ? TryGetCached(completionKey) : null;
                byte[]? restartPng = restartKey is not null ? TryGetCached(restartKey) : null;

                var needWelcome = request.Welcome is not null && welcomePng is null;
                var needProgress = request.Progress is not null && progressPng is null;
                var needCompletion = request.Completion is not null && completionPng is null;
                var needRestart = request.Restart is not null && restartPng is null;

                if (!needWelcome && !needProgress && !needCompletion && !needRestart)
                {
                    return new DialogPreviewResult
                    {
                        WelcomePng = welcomePng,
                        ProgressPng = progressPng,
                        CompletionPng = completionPng,
                        RestartPng = restartPng,
                        ToolkitVersion = request.ToolkitVersion,
                    };
                }

                // A newer edit may have replaced this request while it waited for the worker.
                ct.ThrowIfCancellationRequested();

                // Stopping mid-render would mean restarting Windows PowerShell and compiling the worker again.
                await EnsureWorkerAsync(request.ToolkitPath, layout, request.AccentColor).ConfigureAwait(false);

                var requestId = ++_nextRequestId;
                var payload = new Dictionary<string, object?>
                {
                    ["id"] = requestId,
                    ["deploymentType"] = request.DeploymentType.ToString(),
                    ["darkMode"] = request.DarkMode,
                    ["language"] = request.Language,
                    ["appTitle"] = request.AppTitle,
                    ["subtitle"] = request.Subtitle,
                    ["appIconPath"] = request.AppIconPath,
                    ["appDarkIconPath"] = request.AppDarkIconPath,
                    ["appTaskbarIconPath"] = request.AppTaskbarIconPath,
                    ["appBannerPath"] = request.AppBannerPath,
                    ["accentColor"] = request.AccentColor,
                    ["darkAccentColor"] = request.DarkAccentColor,
                };

                if (needWelcome)
                {
                    payload["welcome"] = SerializeWelcome(request.Welcome!);
                }

                if (needProgress)
                {
                    payload["progress"] = request.Progress;
                }

                if (needCompletion)
                {
                    payload["completion"] = request.Completion;
                }

                if (needRestart)
                {
                    payload["restart"] = SerializeRestart(request.Restart!);
                }

                var jsonLine = JsonSerializer.Serialize(payload, JsonOptions);
                using var responseDoc = await SendAndReadAsync(jsonLine, requestId).ConfigureAwait(false);
                var root = responseDoc.RootElement;

                if (needWelcome && TryDecodeBase64(root, "welcome", out var wBytes))
                {
                    welcomePng = wBytes;
                    PutCached(welcomeKey!, wBytes);
                }

                if (needProgress && TryDecodeBase64(root, "progress", out var pBytes))
                {
                    progressPng = pBytes;
                    PutCached(progressKey!, pBytes);
                }

                if (needCompletion && TryDecodeBase64(root, "completion", out var cBytes))
                {
                    completionPng = cBytes;
                    PutCached(completionKey!, cBytes);
                }

                if (needRestart && TryDecodeBase64(root, "restart", out var rBytes))
                {
                    restartPng = rBytes;
                    PutCached(restartKey!, rBytes);
                }

                var error = root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
                    ? errProp.GetString()
                    : null;

                return new DialogPreviewResult
                {
                    WelcomePng = welcomePng,
                    ProgressPng = progressPng,
                    CompletionPng = completionPng,
                    RestartPng = restartPng,
                    ToolkitVersion = request.ToolkitVersion,
                    Error = error,
                };
            }
            catch (OperationCanceledException) when (IsDisposed && !ct.IsCancellationRequested)
            {
                throw new ObjectDisposedException(nameof(PsadtDialogPreviewRenderer));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                StopWorker(forceKill: true);
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                return new DialogPreviewResult
                {
                    ToolkitVersion = request.ToolkitVersion,
                    Error = ex.Message,
                };
            }
        }
        finally
        {
            if (gateAcquired)
            {
                _gate.Release();
            }

            ReleaseUser();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();
        StopWorker(forceKill: false);
        string? script;
        lock (_workerLock)
        {
            script = _scriptPath;
            _scriptPath = null;
        }

        TryDeleteFile(script);
        ReleaseUser();
    }

    private void ReleaseUser()
    {
        if (Interlocked.Decrement(ref _activeUsers) == 0)
        {
            _disposeCts.Dispose();
            _gate.Dispose();
        }
    }

    /// <summary>
    /// How the worker starts. It compiles a helper, and the compiler looks for .NET Framework's assemblies in the working
    /// folder first. Packwright's own folder has .NET's versions of some, so the worker never works there.
    /// </summary>
    internal static ProcessStartInfo WorkerStart(string scriptPath, string fullToolkit, ToolkitUiLayout layout)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Validation.WindowsPowerShell.ExePath(),
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-STA", "-InputFormat", "None", "-ExecutionPolicy", "Bypass", "-File", scriptPath, "-ToolkitPath", fullToolkit, "-Layout", layout.ToString() })
        {
            psi.ArgumentList.Add(arg);
        }

        // Started from PowerShell 7, Packwright has that version's module folders, and Windows PowerShell can't load those modules.
        psi.Environment.Remove("PSModulePath");
        return psi;
    }

    private async Task EnsureWorkerAsync(string toolkitPath, ToolkitUiLayout layout, int? accentColor)
    {
        var fullToolkit = Path.TrimEndingDirectorySeparator(Path.GetFullPath(toolkitPath));
        // PSADT 4.1 uses iNKORE.UI.WPF.Modern StaticColorExtension which caches the first accent colour
        // per process; recycle the worker only when the accent colour changes on 4.1.
        var v41AccentChanged = layout == ToolkitUiLayout.V41 && _workerV41AccentColor != accentColor;
        lock (_workerLock)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (_worker is { HasExited: false }
                && string.Equals(_workerToolkitPath, fullToolkit, StringComparison.OrdinalIgnoreCase)
                && _workerLayout == layout
                && !v41AccentChanged)
            {
                return;
            }
        }

        StopWorker(forceKill: false);

        string scriptPath;
        lock (_workerLock)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            _scriptPath ??= WriteWorkerScript();
            scriptPath = _scriptPath;
        }

        var psi = WorkerStart(scriptPath, fullToolkit, layout);
        lock (_stderrLock)
        {
            _stderrTail.Clear();
        }

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data))
            {
                return;
            }

            lock (_stderrLock)
            {
                if (_stderrTail.Count >= 16)
                {
                    _stderrTail.Dequeue();
                }

                _stderrTail.Enqueue(e.Data);
            }
        };

        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException("Couldn't start Windows PowerShell to render the dialog preview.");
        }

        proc.BeginErrorReadLine();
        lock (_workerLock)
        {
            if (IsDisposed)
            {
                KillAndDisposeProcess(proc, forceKill: true);
                throw new ObjectDisposedException(nameof(PsadtDialogPreviewRenderer));
            }

            _worker = proc;
            _workerToolkitPath = fullToolkit;
            _workerLayout = layout;
            _workerV41AccentColor = layout == ToolkitUiLayout.V41 ? accentColor : null;
        }

        using var readyDoc = await ReadFromWorkerAsync(proc, StartupTimeout, expectedId: null).ConfigureAwait(false);
        var root = readyDoc.RootElement;
        var ready = root.TryGetProperty("ready", out var rProp) && rProp.ValueKind == JsonValueKind.True;
        if (!ready)
        {
            var err = root.TryGetProperty("error", out var eProp) ? eProp.GetString() : "Preview worker failed to start.";
            StopWorker(forceKill: true);
            throw new InvalidOperationException(err ?? "Preview worker failed to start.");
        }
    }

    private async Task<JsonDocument> SendAndReadAsync(string jsonLine, int requestId)
    {
        Process? proc;
        lock (_workerLock)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            proc = _worker;
        }

        if (proc is null)
        {
            throw new InvalidOperationException("Preview worker isn't running.");
        }

        using (var timeoutCts = new CancellationTokenSource(RenderTimeout))
        using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, _disposeCts.Token))
        {
            try
            {
                await proc.StandardInput.WriteLineAsync(jsonLine.AsMemory(), linkedCts.Token).ConfigureAwait(false);
                await proc.StandardInput.FlushAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!IsDisposed)
            {
                StopWorker(forceKill: true);
                throw new TimeoutException("Timed out sending the dialog preview request to PSAppDeployToolkit.");
            }
        }

        return await ReadFromWorkerAsync(proc, RenderTimeout, requestId).ConfigureAwait(false);
    }

    private async Task<JsonDocument> ReadFromWorkerAsync(Process proc, TimeSpan timeout, int? expectedId)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, _disposeCts.Token);
        JsonDocument? doc;
        try
        {
            doc = await ReadResponseAsync(proc.StandardOutput, expectedId, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!IsDisposed)
        {
            StopWorker(forceKill: true);
            throw new TimeoutException("Timed out waiting for PSAppDeployToolkit to render the dialog preview.");
        }

        if (doc is null)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var stderr = GetStderrSummary();
            StopWorker(forceKill: true);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr)
                ? "The dialog preview worker exited unexpectedly."
                : $"The dialog preview worker exited: {stderr}");
        }

        return doc;
    }

    /// <summary>
    /// Reads worker output until the line that answers request <paramref name="expectedId"/>, or the ready
    /// message when it is null. Returns null when the worker closes its output first.
    /// </summary>
    internal static async Task<JsonDocument?> ReadResponseAsync(TextReader output, int? expectedId, CancellationToken ct)
    {
        while (true)
        {
            var line = await output.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                return null;
            }

            if (!line.StartsWith(PsadtDialogPreviewWorker.ResponsePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var doc = JsonDocument.Parse(line[PsadtDialogPreviewWorker.ResponsePrefix.Length..]);
            if (Answers(doc.RootElement, expectedId))
            {
                return doc;
            }

            doc.Dispose();
        }
    }

    private static bool Answers(JsonElement root, int? expectedId)
    {
        var isReady = root.TryGetProperty("ready", out _);
        if (expectedId is not { } id)
        {
            return isReady;
        }

        // A ready message or an answer to an earlier request is never this request's result.
        if (isReady)
        {
            return false;
        }

        return !root.TryGetProperty("id", out var idProp)
            || (idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt32(out var gotId) && gotId == id);
    }

    private void StopWorker(bool forceKill)
    {
        Process? proc;
        lock (_workerLock)
        {
            proc = _worker;
            _worker = null;
            _workerToolkitPath = null;
            _workerLayout = ToolkitUiLayout.Unsupported;
            _workerV41AccentColor = null;
        }

        if (proc is not null)
        {
            KillAndDisposeProcess(proc, forceKill);
        }
    }

    private static void KillAndDisposeProcess(Process proc, bool forceKill)
    {
        try
        {
            try
            {
                proc.CancelErrorRead();
            }
            catch (InvalidOperationException)
            {
            }

            if (!proc.HasExited)
            {
                if (!forceKill)
                {
                    try
                    {
                        proc.StandardInput.BaseStream.Close();
                    }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
                    {
                    }
                }

                if (forceKill || !proc.WaitForExit(500))
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException or SystemException)
        {
        }
        finally
        {
            proc.Dispose();
        }
    }

    private string GetStderrSummary()
    {
        lock (_stderrLock)
        {
            return string.Join(" | ", _stderrTail);
        }
    }

    private byte[]? TryGetCached(string key)
    {
        if (!_cache.TryGetValue(key, out var node))
        {
            return null;
        }

        _lru.Remove(node);
        _lru.AddFirst(node);
        return node.Value.Png;
    }

    private void PutCached(string key, byte[] png)
    {
        if (_cache.TryGetValue(key, out var existing))
        {
            _lru.Remove(existing);
            existing.Value = (key, png);
            _lru.AddFirst(existing);
            return;
        }

        var node = _lru.AddFirst((key, png));
        _cache[key] = node;
        while (_cache.Count > MaxCacheEntries && _lru.Last is { } oldest)
        {
            _lru.RemoveLast();
            _cache.Remove(oldest.Value.Key);
        }
    }

    private static Dictionary<string, object?> SerializeWelcome(WelcomePreviewSpec w) => new()
    {
        ["processes"] = w.Processes.Select(p => new Dictionary<string, string>
        {
            ["name"] = p.Name,
            ["description"] = p.Description,
        }).ToList(),
        ["deferralsRemaining"] = w.DeferralsRemaining,
        ["deferralDeadline"] = w.DeferralDeadline?.ToString("O", CultureInfo.InvariantCulture),
        ["unlimitedDeferrals"] = w.UnlimitedDeferrals,
        ["countdownSeconds"] = w.CountdownSeconds,
        ["forcedCountdown"] = w.ForcedCountdown,
        ["hideCloseButton"] = w.HideCloseButton,
        ["allowMinimize"] = w.AllowMinimize,
        ["customMessage"] = w.CustomMessage,
        ["strings"] = w.Strings,
    };

    private static Dictionary<string, object?> SerializeRestart(RestartPreviewSpec r) => new()
    {
        ["countdownSeconds"] = r.CountdownSeconds,
        ["countdownNoHideSeconds"] = r.CountdownNoHideSeconds,
        ["noCountdown"] = r.NoCountdown,
        ["allowCancel"] = r.AllowCancel,
        ["noForceCloseApps"] = r.NoForceCloseApps,
        ["shutdownReasonText"] = r.ShutdownReasonText,
        ["strings"] = r.Strings,
    };

    private static bool TryDecodeBase64(JsonElement root, string property, out byte[] bytes)
    {
        if (root.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var text = prop.GetString();
            if (!string.IsNullOrEmpty(text))
            {
                bytes = Convert.FromBase64String(text);
                return bytes.Length > 0;
            }
        }

        bytes = [];
        return false;
    }

    private static string ComputeSharedFingerprint(DialogPreviewRequest r)
    {
        var shared = new
        {
            Toolkit = Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.ToolkitPath)).ToLowerInvariant(),
            r.DeploymentType,
            r.DarkMode,
            r.Language,
            r.AppTitle,
            r.Subtitle,
            Icon = FileStamp(r.AppIconPath),
            DarkIcon = FileStamp(r.AppDarkIconPath),
            TaskbarIcon = FileStamp(r.AppTaskbarIconPath),
            Banner = FileStamp(r.AppBannerPath),
            r.AccentColor,
            r.DarkAccentColor,
        };
        return Sha256Hex(JsonSerializer.Serialize(shared, JsonOptions));
    }

    private static string DialogCacheKey(string kind, string sharedHash, object spec) =>
        kind + ":" + sharedHash + ":" + Sha256Hex(JsonSerializer.Serialize(spec, JsonOptions));

    private static string FileStamp(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return string.Empty;
        }

        try
        {
            var info = new FileInfo(path);
            return $"{info.FullName.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return path;
        }
    }

    private static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string WriteWorkerScript()
    {
        var path = Path.Combine(Path.GetTempPath(), $"packwright-preview-{Environment.ProcessId}-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(path, PsadtDialogPreviewWorker.Script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return path;
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
