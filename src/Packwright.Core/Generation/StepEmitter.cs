using System.Management.Automation.Language;
using System.Text.RegularExpressions;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Generation;

/// <summary>Turns a single step into PowerShell lines (comment, optional condition and error handling).</summary>
public static partial class StepEmitter
{
    /// <summary>Lines longer than this are written with a splatted hashtable instead.</summary>
    public const int MaxInlineLength = 150;

    /// <summary>
    /// The toolkit keeps the exit code of a process that failed for the whole deployment. A step that may fail, or is tried
    /// again, puts back the code from before it. Otherwise Intune would call an install that worked a failed one. A code
    /// that asks for a restart stays, because the restart is still needed.
    /// </summary>
    internal const string SaveExitCode = "$exitCodeBefore = $adtSession.GetExitCode()";

    internal const string RestoreExitCode = "if ($adtSession.AppRebootExitCodes -notcontains $adtSession.GetExitCode()) { $adtSession.SetExitCode($exitCodeBefore) }";

    public static IReadOnlyList<string> Emit(
        Step step,
        bool includeComment = true,
        string? commandOverride = null,
        IReadOnlyList<(string Name, string Value)>? extraParameters = null)
    {
        step = step.WithLineFeeds();
        var def = StepCatalog.Find(step.Type);
        var lines = new List<string>();
        if (def is null)
        {
            lines.Add($"## Unknown step type '{Ps.Comment(step.Type)}' was skipped.");
            return lines;
        }

        if (includeComment)
        {
            var summary = def.GetSummary(step);
            lines.Add($"## {Ps.Comment(summary)}");
            if (!string.IsNullOrWhiteSpace(step.Note))
            {
                foreach (var noteLine in step.Note.ReplaceLineEndings("\n").Split('\n'))
                {
                    lines.Add($"## {Ps.Comment(noteLine)}");
                }
            }
        }

        var body = Body(def, step, commandOverride, extraParameters).ToList();
        var label = Ps.DoubleQuote(def.GetSummary(step), literal: true)[1..^1];
        var setsExitCode = step.Type == "custom" || body.Any(l => ProcessCommand().IsMatch(l));
        string[] save = setsExitCode ? [SaveExitCode] : [];
        string[] restore = setsExitCode ? [RestoreExitCode] : [];
        if (step.RetryCount > 0)
        {
            var maxRetries = Math.Clamp(step.RetryCount, 1, 20);
            var delaySeconds = Math.Clamp(step.RetryDelaySeconds, 0, 3600);
            List<string> retryLines =
            [
                "$retryAttempt = 0",
                "while ($true)",
                "{",
                "    try",
                "    {",
                .. Ps.Indent(save, 2),
                .. Ps.Indent(body, 2),
                "        break",
                "    }",
                "    catch",
                "    {",
                "        $retryAttempt++",
                $"        if ($retryAttempt -gt {maxRetries})",
                "        {",
                "            throw",
                "        }",
                .. Ps.Indent(restore, 2),
                delaySeconds > 0
                    ? $"        Write-ADTLogEntry -Message \"Step [{label}] failed (retry $retryAttempt of {maxRetries} in {delaySeconds}s): $($_.Exception.Message)\" -Severity 2"
                    : $"        Write-ADTLogEntry -Message \"Step [{label}] failed (retry $retryAttempt of {maxRetries}): $($_.Exception.Message)\" -Severity 2",
            ];
            if (delaySeconds > 0)
            {
                retryLines.Add($"        Start-Sleep -Seconds {delaySeconds}");
            }

            retryLines.Add("    }");
            retryLines.Add("}");
            body = retryLines;
        }

        if (step.ContinueOnError)
        {
            // The summary goes inside a double-quoted message, so it's escaped to stay exactly as written.
            body =
            [
                "try",
                "{",
                .. Ps.Indent(save),
                .. Ps.Indent(body),
                "}",
                "catch",
                "{",
                .. Ps.Indent(restore),
                $"    Write-ADTLogEntry -Message \"Step [{label}] failed and was skipped: $($_.Exception.Message)\" -Severity 2",
                "}",
            ];
        }

        if (step.Condition.IsActive)
        {
            var expression = ConditionExpression(step.Condition);
            body =
            [
                .. ScriptLines.Split($"if ({expression})"),
                "{",
                .. Ps.Indent(body),
                "}",
            ];
        }

        lines.AddRange(body);
        return lines;
    }

    [GeneratedRegex(@"\b(?:Start-ADTMs[ip]Process|Start-ADTProcess|Uninstall-ADTApplication|Invoke-PackwrightMsi|Invoke-PackwrightProcess)(?:AsUser)?\b", RegexOptions.IgnoreCase)]
    internal static partial Regex ProcessCommand();

    /// <summary>The command and parameters a standard step passes, for validation.</summary>
    public static (string Command, List<(string Name, string Value)> Parameters)? GetInvocation(Step step)
    {
        step = step.WithLineFeeds();
        var def = StepCatalog.Find(step.Type);
        if (def?.Command is null)
        {
            return null;
        }

        var parameters = def.BuildParameters is not null
            ? def.BuildParameters(step)
            : StepCatalog.DefaultParameters(def, step);
        return (def.Command, parameters);
    }

    private static IEnumerable<string> Body(
        StepDefinition def,
        Step step,
        string? commandOverride,
        IReadOnlyList<(string Name, string Value)>? extraParameters)
    {
        if (commandOverride is not null)
        {
            var parameters = StepCatalog.DefaultParameters(def, step);
            if (extraParameters is not null)
            {
                parameters.AddRange(extraParameters);
            }

            return FormatCall(commandOverride, parameters);
        }

        if (def.Emit is not null)
        {
            return def.Emit(step);
        }

        if (def.Command is null)
        {
            return [];
        }

        return [.. FormatCall(def.Command, StepCatalog.DefaultParameters(def, step)), .. def.Follow?.Invoke(step) ?? []];
    }

    public static IReadOnlyList<string> FormatCall(string command, IReadOnlyList<(string Name, string Value)> parameters, string splatName = "params")
    {
        var inline = StepCatalog.CommandLine(command, parameters);
        if (inline.Length <= MaxInlineLength && !inline.Contains('\n') && !inline.Contains('\r'))
        {
            return [inline];
        }

        var lines = new List<string> { $"${splatName} = @{{" };
        foreach (var (name, value) in parameters)
        {
            var v = value.Length == 0 ? "$true" : value;
            if (v.Contains(", ", StringComparison.Ordinal) && !v.StartsWith("@(", StringComparison.Ordinal) && !v.StartsWith('{') && !v.StartsWith('(') && LooksLikeList(v))
            {
                v = $"@({v})";
            }

            if ((v.Contains('\n') || v.Contains('\r')) && TryUnwrapSingleQuotedLiteral(v, out var rawText))
            {
                v = Ps.DoubleQuote(rawText, literal: true);
            }

            var valueLines = v.Contains('\n') || v.Contains('\r') ? ScriptLines.Split(v) : [v];
            lines.Add($"    {name} = {valueLines[0]}");
            lines.AddRange(valueLines.Skip(1).Select(l => "    " + l));
        }

        lines.Add("}");
        lines.Add($"{command} @{splatName}");
        return lines;
    }

    private static bool LooksLikeList(string v) =>
        ScriptSyntax.Parse(v, remember: false) is { Errors.Count: 0 } parsed
        && parsed.Tree.EndBlock?.Statements is [PipelineAst { PipelineElements: [CommandExpressionAst { Expression: ArrayLiteralAst }] }];

    private static bool TryUnwrapSingleQuotedLiteral(string token, out string text)
    {
        text = string.Empty;
        if (token.Length < 2 || token[0] != '\'' || token[^1] != '\'')
        {
            return false;
        }

        var sb = new System.Text.StringBuilder(token.Length - 2);
        for (var i = 1; i < token.Length - 1; i++)
        {
            var c = token[i];
            if (c is '\'' or '‘' or '’' or '‚' or '‛')
            {
                if (i + 1 < token.Length - 1 && token[i + 1] == c)
                {
                    sb.Append(c);
                    i++;
                    continue;
                }

                return false;
            }

            sb.Append(c);
        }

        text = sb.ToString();
        return true;
    }

    public static string ConditionExpression(StepCondition c)
    {
        var expr = c.Kind switch
        {
            ConditionKind.ApplicationInstalled => $"Get-ADTApplication -Name {Ps.Quote(c.Value)}" + (string.IsNullOrWhiteSpace(c.Value2) ? string.Empty : $" -NameMatch {Ps.Quote(c.Value2)}"),
            ConditionKind.FileExists => $"Test-Path -LiteralPath {Ps.Quote(c.Value)} -PathType Leaf",
            ConditionKind.FolderExists => $"Test-Path -LiteralPath {Ps.Quote(c.Value)} -PathType Container",
            ConditionKind.RegistryKeyExists => $"Test-Path -LiteralPath {Ps.Quote(NormalizeRegistryProviderPath(c.Value))}",
            ConditionKind.RegistryValueExists => $"Test-ADTRegistryValue -Key {Ps.Quote(c.Value)} -Name {Ps.Quote(c.Value2)}",
            ConditionKind.ProcessRunning => $"Get-Process -Name {Ps.Quote(ScriptGenerator.NormalizeProcessName(c.Value))} -ErrorAction Ignore",
            ConditionKind.ServiceExists => $"Test-ADTServiceExists -Name {Ps.Quote(c.Value)}",
            ConditionKind.OperatingSystem64Bit => "$Is64Bit",
            ConditionKind.UserLoggedOn => "$RunAsActiveUser",
            ConditionKind.PendingRestart => "(Get-ADTPendingReboot).IsSystemRebootPending",
            ConditionKind.OnAcPower => "Test-ADTBattery",
            ConditionKind.NetworkConnected => "Test-ADTNetworkConnection",
            ConditionKind.UserIsBusy => "Test-ADTUserIsBusy",
            ConditionKind.AutopilotEspActive => "Test-ADTEspActive",
            ConditionKind.OobeCompleted => "Test-ADTOobeCompleted",
            ConditionKind.PowerPointRunning => "Test-ADTPowerPoint",
            ConditionKind.MicrophoneInUse => "Test-ADTMicrophoneInUse",
            ConditionKind.UserInFocusMode => "Test-ADTUserInFocusMode",
            ConditionKind.CallerIsAdmin => "Test-ADTCallerIsAdmin",
            ConditionKind.Expression => FormatExpressionCondition(c.Value),
            _ => "$true",
        };

        return c.Negate ? $"!({expr})" : expr;
    }

    private static string FormatExpressionCondition(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "$true";
        }

        var trimmed = raw.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        var endsWithComment = ScriptSyntax.Parse(trimmed, remember: false).Tokens
            .LastOrDefault(t => t.Kind != TokenKind.EndOfInput)?.Kind == TokenKind.Comment;
        return endsWithComment ? trimmed + "\n" : trimmed;
    }

    /// <summary>Converts HKLM\... style paths into PowerShell provider paths (HKLM:\...).</summary>
    public static string NormalizeRegistryProviderPath(string path)
    {
        var p = path.Trim();
        foreach (var prefix in new[] { @"Computer\", @"Microsoft.PowerShell.Core\" })
        {
            if (p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                p = p[prefix.Length..];
            }
        }

        if (p.StartsWith("Registry::", StringComparison.OrdinalIgnoreCase))
        {
            var afterRegistry = p["Registry::".Length..];
            foreach (var shortHive in new[] { "HKEY_LOCAL_MACHINE:", "HKEY_CURRENT_USER:", "HKEY_CLASSES_ROOT:", "HKEY_USERS:", "HKEY_CURRENT_CONFIG:", "HKLM:", "HKCU:", "HKCR:", "HKU:", "HKCC:", "HKLM", "HKCU", "HKCR", "HKU", "HKCC" })
            {
                if (afterRegistry.StartsWith(shortHive + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    p = afterRegistry;
                    break;
                }
            }
        }

        string[] hives = ["HKEY_LOCAL_MACHINE:", "HKEY_CURRENT_USER:", "HKEY_CLASSES_ROOT:", "HKEY_USERS:", "HKEY_CURRENT_CONFIG:", "HKEY_LOCAL_MACHINE", "HKEY_CURRENT_USER", "HKEY_CLASSES_ROOT", "HKEY_USERS", "HKEY_CURRENT_CONFIG", "HKLM:", "HKCU:", "HKCR:", "HKU:", "HKCC:", "HKLM", "HKCU", "HKCR", "HKU", "HKCC"];
        foreach (var hive in hives)
        {
            if (p.StartsWith(hive + "\\", StringComparison.OrdinalIgnoreCase))
            {
                var normalized = hive.TrimEnd(':').ToUpperInvariant();
                var rest = p[(hive.Length + 1)..];
                return normalized switch
                {
                    "HKEY_LOCAL_MACHINE" or "HKLM" => $"HKLM:\\{rest}",
                    "HKEY_CURRENT_USER" or "HKCU" => $"HKCU:\\{rest}",
                    "HKEY_CLASSES_ROOT" or "HKCR" => $"Registry::HKEY_CLASSES_ROOT\\{rest}",
                    "HKEY_USERS" or "HKU" => $"Registry::HKEY_USERS\\{rest}",
                    "HKEY_CURRENT_CONFIG" or "HKCC" => $"Registry::HKEY_CURRENT_CONFIG\\{rest}",
                    _ => p,
                };
            }
        }

        return p;
    }
}
