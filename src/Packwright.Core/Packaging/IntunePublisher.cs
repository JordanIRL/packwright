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

    /// <summary>The hash of the scripts that were sent, when the publish was one of several. The folder can have newer scripts since.</summary>
    public string ScriptsHash { get; init; } = string.Empty;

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
        ScriptsHash = ScriptsHash,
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
            ScriptsHash = Text("scriptsHash"),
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
public sealed record PublishLaunch(ProcessStartInfo Start, string ScriptPath, string ResultPath, string Command)
{
    /// <summary>The remediations of a batch, which each have a script and a result file of their own. Empty for one publish.</summary>
    public IReadOnlyList<RemediationBatchItem> Items { get; init; } = [];
}

/// <summary>One remediation of a batch.</summary>
/// <param name="ScriptPath">The script in the private copy. It leaves its result beside it.</param>
/// <param name="ResultPath">Where the result goes in the library, so it reaches the history even when Packwright closes meanwhile.</param>
/// <param name="UpdateScriptId">The IDs of the remediations to update, one per tenant, separated by commas. Empty adds a new one.</param>
/// <param name="ScriptsHash">The hash of the scripts that are sent.</param>
public sealed record RemediationBatchItem(string Name, string ScriptPath, string ResultPath, string UpdateScriptId, string ScriptsHash);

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
        return new PublishLaunch(StartInfo(command, folder), script, resultPath, command);
    }

    private static ProcessStartInfo StartInfo(string command, string workingDirectory)
    {
        var start = new ProcessStartInfo(Validation.WindowsPowerShell.ExePath())
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = workingDirectory,
        };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) })
        {
            start.ArgumentList.Add(argument);
        }

        // Started from PowerShell 7, Packwright has that version's module folders, and Windows PowerShell can't load those modules.
        start.Environment.Remove("PSModulePath");
        return start;
    }

    internal static string WrapperScript(string scriptPath, string resultPath, IEnumerable<(string Name, string? Value)> parameters, string title, string afterwards = "") => $$"""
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
        }{{afterwards}}
        """;

    /// <summary>
    /// PowerShell that puts the result a copy's script left beside it in the remediations folder too, where it reaches the
    /// history even when Packwright closes meanwhile. The scripts there can be newer by then, so the result says which ones
    /// it's about. Each argument is a PowerShell expression.
    /// </summary>
    private static string KeepResult(string ownResult, string resultPath, string scriptsHash) => $$"""
        try
        {
            $result = ConvertFrom-Json -InputObject ([System.IO.File]::ReadAllText({{ownResult}}))
            Add-Member -InputObject $result -NotePropertyName 'scriptsHash' -NotePropertyValue {{scriptsHash}} -Force
            [System.IO.File]::WriteAllText({{resultPath}}, (ConvertTo-Json -InputObject $result -Depth 5), [System.Text.UTF8Encoding]::new($false))
        }
        catch { Write-Warning "Couldn't write the result to $({{resultPath}}): $($_.Exception.Message)" }
        """;

    /// <summary>
    /// Starts one window that publishes every item in turn and signs in once. <paramref name="listPath"/> holds the items,
    /// as a long list doesn't fit on a command line.
    /// </summary>
    internal static PublishLaunch CreateRemediationBatchLaunch(IReadOnlyList<RemediationBatchItem> items, string listPath)
    {
        var command = BatchWrapperScript(listPath, BatchPermissions(items.Select(i => i.ScriptPath)));
        return new PublishLaunch(StartInfo(command, Environment.SystemDirectory), string.Empty, string.Empty, command) { Items = items };
    }

    /// <summary>What the scripts ask for together. Only those with scope tags need to read them.</summary>
    private static string[] BatchPermissions(IEnumerable<string> scripts)
    {
        bool ReadsScopeTags(string path)
        {
            try
            {
                return File.ReadAllText(path).Contains(Ps.SingleQuote(IntuneArtifacts.ScopeTagPermission), StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        return scripts.Any(ReadsScopeTags) ? [RemovalRemediation.Permission, IntuneArtifacts.ScopeTagPermission] : [RemovalRemediation.Permission];
    }

    internal static string BatchWrapperScript(string listPath, IReadOnlyList<string> permissions) => $$"""
        $ErrorActionPreference = 'Stop'
        try { $Host.UI.RawUI.WindowTitle = 'Publishing removal remediations to Intune' } catch { }

        {{GraphSignIn.ImportModuleFunction}}

        function Write-BatchFailure([System.String]$ResultPath, [System.String]$Message)
        {
            if (Test-Path -LiteralPath $ResultPath) { return }
            try
            {
                $failure = [ordered]@{ error = $Message }
                [System.IO.File]::WriteAllText($ResultPath, (ConvertTo-Json -InputObject $failure), [System.Text.UTF8Encoding]::new($false))
            }
            catch { Write-Warning "Couldn't write the result to ${ResultPath}: $($_.Exception.Message)" }
        }

        $global:packwrightSignedIn = $false
        $batch = @((ConvertFrom-Json -InputObject ([System.IO.File]::ReadAllText({{Ps.SingleQuote(listPath)}}))).items)
        try
        {
            Import-PackwrightGraphModule

            # Each publish script signs in. This function comes before the command of that name, so they share one sign-in.
            function global:Connect-MgGraph
            {
                param ([System.String[]]$Scopes)
                $own = @($args | Where-Object { $_ -is [System.String] -and $_ -like '-*' -and $_.TrimEnd(':') -notin '-ContextScope', '-NoWelcome' }).Count -gt 0
                $context = Get-MgContext
                if (!$own -and $global:packwrightSignedIn -and $context -and !($Scopes | Where-Object { $_ -notin $context.Scopes })) { return }

                # A script that was changed to sign in to another tenant or app doesn't share that with the next one.
                $global:packwrightSignedIn = $false
                if ($Scopes) { Microsoft.Graph.Authentication\Connect-MgGraph -Scopes $Scopes @args } else { Microsoft.Graph.Authentication\Connect-MgGraph @args }
                $global:packwrightSignedIn = !$own
            }

            Connect-MgGraph -Scopes {{string.Join(", ", permissions.Select(Ps.SingleQuote))}} -ContextScope Process -NoWelcome
        }
        catch
        {
            Write-Host ''
            Write-Host $_.Exception.Message -ForegroundColor Red
            foreach ($entry in $batch) { Write-BatchFailure $entry.resultPath $_.Exception.Message }
            exit 1
        }

        $number = 0
        $failed = 0
        foreach ($entry in $batch)
        {
            $number++
            Write-Host ''
            Write-Host "$number of $($batch.Count): $($entry.name)" -ForegroundColor Cyan
            $ownResult = [System.IO.Path]::Combine([System.IO.Path]::GetDirectoryName($entry.scriptPath), '{{ResultName}}')
            try
            {
                $global:LASTEXITCODE = 0
                $parameters = @{ ResultPath = $ownResult }
                if ($entry.updateScriptId) { $parameters.UpdateScriptId = $entry.updateScriptId }
                & $entry.scriptPath @parameters
                if ($LASTEXITCODE) { throw "The publish script stopped with exit code $LASTEXITCODE." }
                if (!(Test-Path -LiteralPath $ownResult)) { throw 'Publishing finished without saying which remediation it created. Check Intune.' }
            }
            catch
            {
                $failed++
                Write-Host $_.Exception.Message -ForegroundColor Red
                Write-BatchFailure $ownResult $_.Exception.Message
            }

            {{KeepResult("$ownResult", "$entry.resultPath", "$entry.scriptsHash")}}
        }

        if ($failed) { exit 1 }
        """;

    /// <summary>
    /// Publishes several remediations from the library in one window with one sign-in, and returns a result for each, in the
    /// same order. It sends the copies, whatever happens to the library meanwhile. One that fails doesn't stop the others.
    /// Each updates the latest one in each tenant of its own history.
    /// </summary>
    public static async Task<IReadOnlyList<PublishResult>> RunRemediationBatchAsync(IReadOnlyList<RemediationSnapshot> remediations, Func<PublishLaunch, CancellationToken, Task<int>> run, CancellationToken ct = default)
    {
        var listPath = Path.Combine(Path.GetTempPath(), $"packwright-publish-{Guid.NewGuid():N}.json");
        var results = remediations.Select(r => ResultFile(r.Folder)).ToList();
        try
        {
            var items = remediations.Select((r, i) => new RemediationBatchItem(
                Path.GetFileName(Path.TrimEndingDirectorySeparator(r.Folder)),
                Path.Combine(r.Copy, RemovalRemediation.PublishFile),
                results[i].Path,
                RemediationParameters(r.Published).FirstOrDefault().Value ?? string.Empty,
                r.ScriptsHash)).ToList();
            await File.WriteAllTextAsync(listPath, JsonSerializer.Serialize(new { items }, BatchListOptions), ct).ConfigureAwait(false);
            var started = DateTimeOffset.UtcNow;
            await run(CreateRemediationBatchLaunch(items, listPath), ct).ConfigureAwait(false);
            return remediations.Select((r, i) => PublishResult.Read(Path.Combine(r.Copy, ResultName)) ?? PublishResult.Read(results[i].Path)
                ?? RecordedSince(r, started) ?? new PublishResult
                {
                    Error = "The PowerShell window closed before this remediation reported a result. Check Intune before you publish it again.",
                }).ToList();
        }
        finally
        {
            TryDelete(listPath);
            foreach (var (path, _) in results.Where(r => r.IsTemporary))
            {
                TryDelete(path);
            }
        }
    }

    /// <summary>A build or export that replaces the scripts in the library moves the result there into the history first.</summary>
    private static PublishResult? RecordedSince(RemediationSnapshot remediation, DateTimeOffset started) =>
        RemediationLibrary.ReadRecord(remediation.Folder).Published
            .Where(p => p.PublishedAt >= started.AddSeconds(-1) && !remediation.Published.Any(earlier => RemediationLibrary.Same(earlier, p)))
            .MaxBy(p => p.PublishedAt) is { } publication
                ? new PublishResult
                {
                    TenantId = publication.TenantId,
                    ScriptId = publication.ScriptId,
                    DisplayName = publication.DisplayName,
                    Updated = publication.Updated,
                    Published = publication.PublishedAt,
                }
                : null;

    private static readonly JsonSerializerOptions BatchListOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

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

    /// <summary>
    /// Publishes a remediation from the library, updating the latest one in each tenant of its history. It sends the copy,
    /// whatever happens to the library meanwhile.
    /// </summary>
    public static async Task<PublishResult> RunRemediationAsync(RemediationSnapshot remediation, Func<PublishLaunch, CancellationToken, Task<int>> run, CancellationToken ct = default)
    {
        // An earlier result in the library isn't this one's.
        var (keptPath, isTemporary) = ResultFile(remediation.Folder);
        try
        {
            return await RunAsync(remediation.Copy, ownPath => CreateRemediationLaunch(remediation, ownPath, keptPath), run, ct).ConfigureAwait(false);
        }
        finally
        {
            if (isTemporary)
            {
                TryDelete(keptPath);
            }
        }
    }

    /// <param name="ownPath">Where the script writes its result, beside the copy.</param>
    /// <param name="keptPath">Where the result goes in the library.</param>
    internal static PublishLaunch CreateRemediationLaunch(RemediationSnapshot remediation, string ownPath, string keptPath)
    {
        var script = Path.Combine(remediation.Copy, RemovalRemediation.PublishFile);
        var command = WrapperScript(script, ownPath, RemediationParameters(remediation.Published), RemediationTitle,
            $" finally {{ {KeepResult("$resultPath", Ps.SingleQuote(keptPath), Ps.SingleQuote(remediation.ScriptsHash))} }}");
        return new PublishLaunch(StartInfo(command, Environment.SystemDirectory), script, ownPath, command);
    }

    /// <summary>The command to run from a remediation's folder in the library.</summary>
    public static string RemediationCommandText(IEnumerable<PublishedRemediation> published) =>
        ".\\" + RemovalRemediation.PublishFile + Arguments(RemediationParameters(published));

    private static async Task<PublishResult> RunAsync(string folder, Func<string, PublishLaunch> launch, Func<PublishLaunch, CancellationToken, Task<int>> run, CancellationToken ct)
    {
        var (resultPath, usingTemp) = ResultFile(folder);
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

    /// <summary>Where a publish from <paramref name="folder"/> writes its result, without an earlier result in it.</summary>
    private static (string Path, bool IsTemporary) ResultFile(string folder)
    {
        var path = Path.Combine(folder, ResultName);
        return TryDelete(path) ? (path, false) : (Path.Combine(Path.GetTempPath(), $"packwright-publish-{Guid.NewGuid():N}.json"), true);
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
