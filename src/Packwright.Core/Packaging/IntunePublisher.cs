using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>What Publish-IntuneApp.ps1 reports when it finishes: the new app, what it superseded, or why it stopped.</summary>
public sealed class PublishResult
{
    public Guid? BuildId { get; init; }
    public string TenantId { get; init; } = string.Empty;
    public string AppId { get; init; } = string.Empty;

    /// <summary>The removal remediation's ID in Intune, when the remediation was published.</summary>
    public string ScriptId { get; init; } = string.Empty;

    /// <summary>True when the remediation published before was updated rather than a new one added.</summary>
    public bool Updated { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public DateTimeOffset? Published { get; init; }
    public string SupersededAppId { get; init; } = string.Empty;
    public string SupersededDisplayName { get; init; } = string.Empty;
    public string SupersededVersion { get; init; } = string.Empty;
    public string SupersedenceType { get; init; } = string.Empty;
    public int AssignmentsCopied { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public string? Error { get; init; }

    public bool Succeeded => string.IsNullOrEmpty(Error) && (AppId.Length > 0 || ScriptId.Length > 0);

    public PublishedRemediation ToPublishedRemediation(RemovalScope? scope = null) => new()
    {
        TenantId = TenantId,
        ScriptId = ScriptId,
        DisplayName = DisplayName,
        Scope = scope?.ToString() ?? (DisplayName.EndsWith(" installed by users", StringComparison.OrdinalIgnoreCase)
            ? nameof(RemovalScope.InstalledByUsers)
            : DisplayName.Length > 0 ? nameof(RemovalScope.Everywhere) : string.Empty),
        PublishedAt = Published ?? DateTimeOffset.Now,
        Updated = Updated,
    };

    public PublishedApp ToPublishedApp() => new()
    {
        TenantId = TenantId,
        AppId = AppId,
        DisplayName = DisplayName,
        Version = Version,
        BuildId = BuildId,
        PublishedAt = Published ?? DateTimeOffset.Now,
        SupersededAppId = SupersededAppId,
        SupersededDisplayName = SupersededDisplayName,
        SupersededVersion = SupersededVersion,
        SupersedenceType = SupersedenceType,
        AssignmentsCopied = AssignmentsCopied,
    };

    /// <summary>Reads a result file, or returns null when there is none or it can't be read.</summary>
    public static PublishResult? Read(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path).TrimStart('\uFEFF'));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? From(doc.RootElement, new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static PublishResult From(JsonElement root, DateTimeOffset fallbackPublished)
    {
        string Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : string.Empty;

        var warnings = root.TryGetProperty("warnings", out var w) ? w.ValueKind switch
        {
            JsonValueKind.Array => w.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList(),
            JsonValueKind.String => [w.GetString()!],
            _ => [],
        } : [];

        return new PublishResult
        {
            BuildId = Guid.TryParse(Text("buildId"), out var build) ? build : null,
            TenantId = Text("tenantId"),
            AppId = Text("appId"),
            ScriptId = Text("scriptId"),
            Updated = root.TryGetProperty("updated", out var updated) && updated.ValueKind == JsonValueKind.True,
            DisplayName = Text("displayName"),
            Version = Text("version"),
            Published = DateTimeOffset.TryParse(Text("published"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var when)
                ? when
                : fallbackPublished,
            SupersededAppId = Text("supersededAppId"),
            SupersededDisplayName = Text("supersededDisplayName"),
            SupersededVersion = Text("supersededVersion"),
            SupersedenceType = Text("supersedenceType"),
            AssignmentsCopied = root.TryGetProperty("assignmentsCopied", out var copied) && copied.ValueKind == JsonValueKind.Number && copied.TryGetInt32(out var count) ? count : 0,
            Warnings = warnings,
            Error = Text("error") is { Length: > 0 } error ? error : null,
        };
    }
}

/// <summary>How Packwright starts Publish-IntuneApp.ps1, and where the script writes its result.</summary>
public sealed record PublishLaunch(ProcessStartInfo Start, string ScriptPath, string ResultPath, string Command);

/// <summary>Runs Publish-IntuneApp.ps1 for a project and reads what it published.</summary>
public static class IntunePublisher
{
    public const string ScriptName = "Publish-IntuneApp.ps1";

    /// <summary>Where the script writes its result when someone runs it from PowerShell.</summary>
    public const string ResultName = "Publish-Result.json";

    /// <summary>
    /// How both publish scripts declare their result file. Scripts built by Packwright before it published from the
    /// app don't have it, or the parameters that supersede or update earlier versions.
    /// </summary>
    internal const string ResultPathParameter = "[System.String]$ResultPath = ";

    /// <summary>True when the script at <paramref name="scriptPath"/> can report what it publishes to Packwright.</summary>
    public static bool CanReportResult(string scriptPath)
    {
        try
        {
            return File.Exists(scriptPath) && File.ReadAllText(scriptPath).Contains(ResultPathParameter, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The script's parameters for the next publish of the project. A switch has no value.</summary>
    public static IReadOnlyList<(string Name, string? Value)> Parameters(PackageProject project)
    {
        var parameters = new List<(string, string?)>();
        var publishing = project.Publishing;
        if (publishing.SupersedePrevious && publishing.PreviousVersions(project.Status.LastBuildId) is { Count: > 0 } previous)
        {
            var ids = previous.Select(p => p.AppId.Trim()).Where(id => id.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (ids.Count > 0)
            {
                parameters.Add(("SupersedeAppId", string.Join(",", ids)));
                if (publishing.UninstallPrevious)
                {
                    parameters.Add(("UninstallPreviousVersion", null));
                }

                if (publishing.CopyAssignments)
                {
                    parameters.Add(("CopyAssignments", null));
                }
            }
        }

        return parameters;
    }

    /// <summary>The command to run from the Intune folder, such as <c>.\Publish-IntuneApp.ps1 -SupersedeAppId '…'</c>.</summary>
    public static string CommandText(PackageProject project) => ".\\" + ScriptName + Arguments(Parameters(project));

    /// <summary>The parameters of Publish-Remediation.ps1 for the next publish of the project's removal remediation.</summary>
    public static IReadOnlyList<(string Name, string? Value)> RemediationParameters(PackageProject project) =>
        project.Publishing.UpdateRemediation
            ? RemediationParameters(project.Publishing.Remediations.Where(r => r.MatchesScope(project.Intune.RemovalScope)))
            : [];

    /// <summary>The parameters that update the latest remediation in each tenant of <paramref name="published"/>.</summary>
    public static IReadOnlyList<(string Name, string? Value)> RemediationParameters(IEnumerable<PublishedRemediation> published) =>
        PublishingSettings.LatestPerTenant(published) is { Count: > 0 } previous
            && previous.Select(r => r.ScriptId.Trim()).Where(id => id.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } ids
                ? [("UpdateScriptId", string.Join(",", ids))]
                : [];

    /// <summary>The command to run from the remediation's folder.</summary>
    public static string RemediationCommandText(PackageProject project) =>
        ".\\" + RemovalRemediation.PublishFile + Arguments(RemediationParameters(project));

    private static string Arguments(IEnumerable<(string Name, string? Value)> parameters) =>
        string.Concat(parameters.Select(p => " -" + p.Name + (p.Value is null ? string.Empty : " " + Ps.SingleQuote(p.Value))));

    /// <summary>
    /// Starts Windows PowerShell in a window of its own, so the administrator signs in and follows the upload there.
    /// The Microsoft.Graph.Authentication module is loaded first, and installed if this PC has no copy. If the script can't
    /// start, the error still reaches <paramref name="resultPath"/>.
    /// </summary>
    public static PublishLaunch CreateLaunch(string intuneFolder, PackageProject project, string resultPath) =>
        CreateLaunch(intuneFolder, ScriptName, Parameters(project), AppTitle(project), resultPath);

    /// <summary>Like <see cref="CreateLaunch(string, PackageProject, string)"/>, for the script in a remediation's folder.</summary>
    public static PublishLaunch CreateRemediationLaunch(string remediationFolder, PackageProject project, string resultPath) =>
        CreateRemediationLaunch(remediationFolder, RemediationParameters(project), resultPath);

    private static PublishLaunch CreateRemediationLaunch(string remediationFolder, IReadOnlyList<(string Name, string? Value)> parameters, string resultPath) =>
        CreateLaunch(remediationFolder, RemovalRemediation.PublishFile, parameters, RemediationTitle, resultPath);

    private static string AppTitle(PackageProject project) =>
        $"Publishing {IntuneArtifacts.DisplayName(project)} {project.App.Version.Trim()} to Intune".Trim();

    private const string RemediationTitle = "Publishing the removal remediation to Intune";

    private static PublishLaunch CreateLaunch(string folder, string scriptName, IReadOnlyList<(string Name, string? Value)> parameters, string title, string resultPath)
    {
        var script = Path.Combine(folder, scriptName);
        var command = WrapperScript(script, resultPath, parameters, title);
        var start = new ProcessStartInfo(Validation.WindowsPowerShell.ExePath())
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = folder,
        };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) })
        {
            start.ArgumentList.Add(argument);
        }

        // Started from PowerShell 7, Packwright has that version's module folders, and Windows PowerShell can't load those modules.
        start.Environment.Remove("PSModulePath");
        return new PublishLaunch(start, script, resultPath, command);
    }

    internal static string WrapperScript(string scriptPath, string resultPath, IEnumerable<(string Name, string? Value)> parameters, string title) => $$"""
        $ErrorActionPreference = 'Stop'
        $global:LASTEXITCODE = 0
        $resultPath = {{Ps.SingleQuote(resultPath)}}
        try { $Host.UI.RawUI.WindowTitle = {{Ps.SingleQuote(title)}} } catch { }

        {{GraphSignIn.ImportModuleFunction}}

        try
        {
            Import-PackwrightGraphModule
            & {{Ps.SingleQuote(scriptPath)}} -ResultPath $resultPath{{Arguments(parameters)}}
            if ($LASTEXITCODE) { exit $LASTEXITCODE }
        }
        catch
        {
            Write-Host ''
            Write-Host $_.Exception.Message -ForegroundColor Red
            if (!(Test-Path -LiteralPath $resultPath))
            {
                $resultDir = Split-Path -Path $resultPath -Parent
                if ($resultDir) { $null = [System.IO.Directory]::CreateDirectory($resultDir) }
                $failure = [ordered]@{ error = $_.Exception.Message }
                [System.IO.File]::WriteAllText($resultPath, (ConvertTo-Json -InputObject $failure), [System.Text.UTF8Encoding]::new($false))
            }

            exit 1
        }
        """;

    /// <summary>
    /// Publishes the built package with <paramref name="run"/> starting PowerShell, and returns what it reported.
    /// The script writes its result to the Intune folder, as when someone runs it themselves, so a publish that
    /// outlives Packwright is still recorded the next time the project opens.
    /// </summary>
    public static Task<PublishResult> RunAsync(string intuneFolder, PackageProject project, Func<PublishLaunch, CancellationToken, Task<int>> run, CancellationToken ct = default) =>
        RunAsync(intuneFolder, path => CreateLaunch(intuneFolder, project, path), run, ct);

    /// <summary>Publishes the removal remediation in <paramref name="remediationFolder"/>, as <see cref="RunAsync(string, PackageProject, Func{PublishLaunch, CancellationToken, Task{int}}, CancellationToken)"/> does the app.</summary>
    public static Task<PublishResult> RunRemediationAsync(string remediationFolder, PackageProject project, Func<PublishLaunch, CancellationToken, Task<int>> run, CancellationToken ct = default) =>
        RunAsync(remediationFolder, path => CreateRemediationLaunch(remediationFolder, project, path), run, ct);

    /// <summary>Publishes a remediation in the library, updating the latest one in each tenant of <paramref name="published"/>.</summary>
    public static Task<PublishResult> RunRemediationAsync(string remediationFolder, IEnumerable<PublishedRemediation> published, Func<PublishLaunch, CancellationToken, Task<int>> run, CancellationToken ct = default)
    {
        var parameters = RemediationParameters(published);
        return RunAsync(remediationFolder, path => CreateRemediationLaunch(remediationFolder, parameters, path), run, ct);
    }

    /// <summary>The command to run from a remediation's folder in the library.</summary>
    public static string RemediationCommandText(IEnumerable<PublishedRemediation> published) =>
        ".\\" + RemovalRemediation.PublishFile + Arguments(RemediationParameters(published));

    private static async Task<PublishResult> RunAsync(string folder, Func<string, PublishLaunch> launch, Func<PublishLaunch, CancellationToken, Task<int>> run, CancellationToken ct)
    {
        var resultPath = Path.Combine(folder, ResultName);
        var usingTemp = false;
        if (!TryDelete(resultPath))
        {
            resultPath = Path.Combine(Path.GetTempPath(), $"packwright-publish-{Guid.NewGuid():N}.json");
            usingTemp = true;
        }

        try
        {
            var exitCode = await run(launch(resultPath), ct).ConfigureAwait(false);
            return PublishResult.Read(resultPath) ?? new PublishResult
            {
                Error = exitCode == 0
                    ? "Publishing finished without saying which app it created. Check Intune for the new app."
                    : "The PowerShell window closed before publishing finished. If Intune shows an unfinished app, delete it.",
            };
        }
        finally
        {
            if (usingTemp)
            {
                TryDelete(resultPath);
            }
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Starts PowerShell in its own window and waits until it closes.</summary>
    public static async Task<int> RunInWindowAsync(PublishLaunch launch, CancellationToken ct)
    {
        using var process = Process.Start(launch.Start) ?? throw new InvalidOperationException("Couldn't start Windows PowerShell.");
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return process.ExitCode;
    }

    /// <summary>The result someone's own run of a publish script left in its folder, if any.</summary>
    public static PublishResult? ReadManualResult(string folder) => PublishResult.Read(Path.Combine(folder, ResultName));
}
