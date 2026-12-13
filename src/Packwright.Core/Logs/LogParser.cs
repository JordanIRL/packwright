using System.Globalization;
using System.Text.RegularExpressions;

namespace Packwright.Core.Logs;

public enum LogSeverity
{
    Info = 1,
    Warning = 2,
    Error = 3,
    Success = 0,
}

public sealed record LogEntry(int Index, DateTime? Time, string Component, string Message, LogSeverity Severity, string Context, string Thread, string Source)
{
    public string TimeText => Time?.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) ?? string.Empty;

    public string FirstLine => Message.Split('\n')[0].TrimEnd('\r');
}

/// <summary>Reads PSAppDeployToolkit logs in CMTrace or legacy text format.</summary>
public static partial class LogParser
{
    [GeneratedRegex(@"<!\[LOG\[(?<msg>.*?)\]LOG\]!><time=""(?<time>[^""]*)"" date=""(?<date>[^""]*)"" component=""(?<comp>[^""]*)"" context=""(?<ctx>[^""]*)"" type=""(?<type>\d*)"" thread=""(?<thread>[^""]*)"" file=""(?<file>[^""]*)"">", RegexOptions.Singleline)]
    private static partial Regex CmTrace();

    // [2025-01-31 10:15:22.123] [Pre-Install] [Show-ADTInstallationWelcome] [Info] :: Message
    [GeneratedRegex(@"^\[(?<ts>[^\]]+)\]\s+\[(?<section>[^\]]*)\]\s+\[(?<source>[^\]]*)\]\s+\[(?<sev>[^\]]*)\]\s+::\s?(?<msg>.*)$")]
    private static partial Regex Legacy();

    public static List<LogEntry> Parse(string text)
    {
        var entries = new List<LogEntry>();
        if (text.Contains("<![LOG[", StringComparison.Ordinal))
        {
            foreach (Match m in CmTrace().Matches(text))
            {
                var severity = m.Groups["type"].Value switch
                {
                    "0" => LogSeverity.Success,
                    "2" => LogSeverity.Warning,
                    "3" => LogSeverity.Error,
                    _ => LogSeverity.Info,
                };
                entries.Add(new LogEntry(
                    entries.Count,
                    ParseCmTraceTime(m.Groups["date"].Value, m.Groups["time"].Value),
                    m.Groups["comp"].Value,
                    m.Groups["msg"].Value.Replace("\r\n", "\n").TrimEnd(),
                    severity,
                    m.Groups["ctx"].Value,
                    m.Groups["thread"].Value,
                    m.Groups["file"].Value));
            }

            return entries;
        }

        LogEntry? current = null;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var m = Legacy().Match(raw);
            if (m.Success)
            {
                if (current is not null)
                {
                    entries.Add(current);
                }

                var sev = m.Groups["sev"].Value.Trim().ToLowerInvariant() switch
                {
                    "warning" => LogSeverity.Warning,
                    "error" => LogSeverity.Error,
                    "success" => LogSeverity.Success,
                    _ => LogSeverity.Info,
                };
                DateTime? ts = DateTime.TryParse(m.Groups["ts"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t) ? t : null;
                current = new LogEntry(entries.Count, ts, m.Groups["source"].Value, m.Groups["msg"].Value, sev, m.Groups["section"].Value, string.Empty, string.Empty);
            }
            else if (current is not null && raw.Length > 0)
            {
                current = current with { Message = current.Message + "\n" + raw };
            }
            else if (raw.Trim().Length > 0)
            {
                entries.Add(new LogEntry(entries.Count, null, string.Empty, raw, raw.Contains("error", StringComparison.OrdinalIgnoreCase) ? LogSeverity.Error : LogSeverity.Info, string.Empty, string.Empty, string.Empty));
            }
        }

        if (current is not null)
        {
            entries.Add(current);
        }

        return entries;
    }

    private static DateTime? ParseCmTraceTime(string date, string time)
    {
        // time: 10:15:22.123+000 or 10:15:22.1234567-60, date: 01-31-2025
        var t = time;
        var cut = t.IndexOfAny(['+', '-'], 1);
        if (cut > 0)
        {
            t = t[..cut];
        }

        if (DateTime.TryParseExact($"{date} {t}", ["MM-dd-yyyy HH:mm:ss.fff", "M-d-yyyy HH:mm:ss.fff", "MM-dd-yyyy HH:mm:ss.fffffff", "MM-dd-yyyy HH:mm:ss.ffffff", "MM-dd-yyyy HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            return dt;
        }

        return DateTime.TryParse($"{date} {t}", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt) ? dt : null;
    }

    /// <summary>Reads a log file that may still be open for writing by the toolkit.</summary>
    public static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
