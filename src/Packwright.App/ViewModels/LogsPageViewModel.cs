using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Logs;

namespace Packwright.App.ViewModels;

/// <summary>Reads toolkit and installer logs, with filters and live following.</summary>
public sealed partial class LogsPageViewModel : PageViewModel
{
    private const string AllComponents = "All sources";
    private readonly MainWindowViewModel _main;
    private readonly DispatcherTimer _followTimer;
    private List<LogEntry> _entries = [];
    private long _lastLength;

    public LogsPageViewModel(MainWindowViewModel main)
    {
        _main = main;
        _followTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _followTimer.Tick += (_, _) => ReloadIfChanged();
        RefreshRecent();
    }

    public override string Title => "Logs";

    public override string Subtitle => "Read toolkit and installer logs. Open one, or drop it here.";

    public override string Icon => "scroll-text";

    [ObservableProperty] public partial string? FilePath { get; set; }

    [ObservableProperty] public partial IReadOnlyList<LogRow> Visible { get; set; } = [];

    [ObservableProperty] public partial LogRow? SelectedEntry { get; set; }

    [ObservableProperty] public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty] public partial bool ShowInfo { get; set; } = true;

    [ObservableProperty] public partial bool ShowWarnings { get; set; } = true;

    [ObservableProperty] public partial bool ShowErrors { get; set; } = true;

    [ObservableProperty] public partial bool Follow { get; set; }

    [ObservableProperty] public partial string SelectedComponent { get; set; } = AllComponents;

    [ObservableProperty] public partial IReadOnlyList<string> Components { get; set; } = [AllComponents];

    [ObservableProperty] public partial string Outcome { get; set; } = string.Empty;

    [ObservableProperty] public partial bool OutcomeIsError { get; set; }

    [ObservableProperty] public partial bool IsDropTarget { get; set; }

    public ObservableCollection<string> RecentLogs { get; } = [];

    public bool HasRecent => RecentLogs.Count > 0;

    public bool HasFile => FilePath is not null;

    public string FileName => FilePath is null ? string.Empty : Path.GetFileName(FilePath);

    public string FileFolder => FilePath is null ? string.Empty : Path.GetDirectoryName(FilePath) ?? string.Empty;

    public int ErrorCount => _entries.Count(e => e.Severity == LogSeverity.Error);

    public int WarningCount => _entries.Count(e => e.Severity == LogSeverity.Warning);

    public string ErrorCountText => ErrorCount == 1 ? "1 error" : $"{ErrorCount} errors";

    public string WarningCountText => WarningCount == 1 ? "1 warning" : $"{WarningCount} warnings";

    public int TotalCount => _entries.Count;

    public string CountsText => Visible.Count == _entries.Count
        ? $"{_entries.Count:N0} entries"
        : $"{Visible.Count:N0} of {_entries.Count:N0} entries";

    public string Duration
    {
        get
        {
            var times = _entries.Where(e => e.Time is not null).Select(e => e.Time!.Value).ToList();
            if (times.Count < 2)
            {
                return string.Empty;
            }

            var span = times.Max() - times.Min();
            return span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} min {span.Seconds} s" : $"{span.TotalSeconds:0.0} s";
        }
    }

    public bool HasOutcome => Outcome.Length > 0;

    public bool HasSelection => SelectedEntry is not null;

    /// <summary>Raised when the view should scroll an entry into view.</summary>
    public event EventHandler<LogRow>? ScrollRequested;

    partial void OnFilePathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasFile));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(FileFolder));
    }

    partial void OnSelectedEntryChanged(LogRow? value) => OnPropertyChanged(nameof(HasSelection));

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnShowInfoChanged(bool value) => ApplyFilter();

    partial void OnShowWarningsChanged(bool value) => ApplyFilter();

    partial void OnShowErrorsChanged(bool value) => ApplyFilter();

    partial void OnSelectedComponentChanged(string value)
    {
        if (value is null)
        {
            SelectedComponent = AllComponents;
            return;
        }

        ApplyFilter();
    }

    partial void OnOutcomeChanged(string value) => OnPropertyChanged(nameof(HasOutcome));

    partial void OnFollowChanged(bool value)
    {
        if (value && FilePath is not null)
        {
            _followTimer.Start();
            ScrollToEnd();
        }
        else
        {
            _followTimer.Stop();
        }
    }

    public override void OnShown() => RefreshRecent();

    public async Task OpenAsync(string path)
    {
        try
        {
            var text = await Task.Run(() => LogParser.ReadShared(path));
            FilePath = path;
            _lastLength = new FileInfo(path).Length;
            Load(text);
            _main.Settings.AddRecentLog(path);
            RefreshRecent();
            if (Follow)
            {
                _followTimer.Start();
            }
        }
        catch (Exception ex)
        {
            await _main.Dialogs.AskAsync("Couldn't open the log", $"{Path.GetFileName(path)}: {ex.Message}", "OK");
        }
    }

    private void Load(string text)
    {
        _entries = LogParser.Parse(text);
        var components = _entries.Select(e => e.Component).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
        components.Insert(0, AllComponents);
        Components = components;
        if (!Components.Contains(SelectedComponent))
        {
            SelectedComponent = AllComponents;
        }

        FindOutcome();
        ApplyFilter();
        OnPropertyChanged(nameof(ErrorCount));
        OnPropertyChanged(nameof(WarningCount));
        OnPropertyChanged(nameof(ErrorCountText));
        OnPropertyChanged(nameof(WarningCountText));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(Duration));
    }

    private void FindOutcome()
    {
        var match = _entries
            .Select(e => ExitCodePattern().Match(e.Message))
            .LastOrDefault(m => m.Success);
        if (match is null)
        {
            Outcome = string.Empty;
            OutcomeIsError = false;
            return;
        }

        var code = int.Parse(match.Groups["code"].Value, System.Globalization.CultureInfo.InvariantCulture);
        Outcome = $"Exit code {code}. {BuildPageViewModel.ExitCodeMeaning(code)}";
        OutcomeIsError = code is not (0 or 3010 or 1641 or 1602);
    }

    private void ApplyFilter()
    {
        var search = SearchText.Trim();
        var component = SelectedComponent;
        Visible = _entries.Where(e =>
                (e.Severity switch
                {
                    LogSeverity.Error => ShowErrors,
                    LogSeverity.Warning => ShowWarnings,
                    _ => ShowInfo,
                })
                && (component == AllComponents || string.Equals(e.Component, component, StringComparison.OrdinalIgnoreCase))
                && (search.Length == 0 || e.Message.Contains(search, StringComparison.OrdinalIgnoreCase) || e.Component.Contains(search, StringComparison.OrdinalIgnoreCase)))
            .Select(e => new LogRow(e))
            .ToList();
        OnPropertyChanged(nameof(CountsText));
    }

    private void ReloadIfChanged()
    {
        if (FilePath is null || !File.Exists(FilePath))
        {
            return;
        }

        var length = new FileInfo(FilePath).Length;
        if (length == _lastLength)
        {
            return;
        }

        _lastLength = length;
        try
        {
            Load(LogParser.ReadShared(FilePath));
            ScrollToEnd();
        }
        catch (IOException)
        {
            // The toolkit may be rolling the log over; try again on the next tick.
        }
    }

    private void ScrollToEnd()
    {
        if (Visible.Count > 0)
        {
            ScrollRequested?.Invoke(this, Visible[^1]);
        }
    }

    private void RefreshRecent()
    {
        RecentLogs.Clear();
        foreach (var path in _main.Settings.RecentLogs.Where(File.Exists).Take(6))
        {
            RecentLogs.Add(path);
        }

        OnPropertyChanged(nameof(HasRecent));
    }

    [RelayCommand]
    private async Task Open()
    {
        var path = await _main.Dialogs.OpenFileAsync("Open a log", Services.Dialogs.Logs, Services.Dialogs.AllFiles);
        if (path is not null)
        {
            await OpenAsync(path);
        }
    }

    [RelayCommand]
    private async Task OpenRecent(string path) => await OpenAsync(path);

    [RelayCommand]
    private async Task Reload()
    {
        if (FilePath is not null)
        {
            await OpenAsync(FilePath);
        }
    }

    [RelayCommand]
    private void NextProblem()
    {
        if (Visible.Count == 0)
        {
            return;
        }

        var start = SelectedEntry is null ? -1 : Visible.ToList().IndexOf(SelectedEntry);
        for (var i = 1; i <= Visible.Count; i++)
        {
            var entry = Visible[(start + i) % Visible.Count];
            if (entry.Entry.Severity is LogSeverity.Error or LogSeverity.Warning)
            {
                SelectedEntry = entry;
                ScrollRequested?.Invoke(this, entry);
                return;
            }
        }
    }

    [RelayCommand]
    private void OnlyProblems()
    {
        ShowInfo = false;
        ShowWarnings = true;
        ShowErrors = true;
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SearchText = string.Empty;
        ShowInfo = ShowWarnings = ShowErrors = true;
        SelectedComponent = AllComponents;
    }

    [RelayCommand]
    private async Task CopyEntry()
    {
        if (SelectedEntry?.Entry is { } e)
        {
            await _main.Dialogs.CopyTextAsync($"{e.Time:yyyy-MM-dd HH:mm:ss.fff} [{e.Component}] {e.Message}");
            _main.ShowToast("Copied the log entry.");
        }
    }

    [RelayCommand]
    private void ShowInFolder()
    {
        if (FilePath is not null)
        {
            Services.Shell.OpenFolder(FilePath);
        }
    }

    [GeneratedRegex(@"completed(?: in \[[^\]]*\] seconds)? with exit code \[(?<code>-?\d+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex ExitCodePattern();
}

/// <summary>A log entry as shown in the list.</summary>
public sealed record LogRow(LogEntry Entry)
{
    public string Time => Entry.TimeText;

    public string Component => Entry.Component;

    public string Message => Entry.FirstLine;

    public string FullMessage => Entry.Message;

    public bool IsError => Entry.Severity == LogSeverity.Error;

    public bool IsWarning => Entry.Severity == LogSeverity.Warning;

    public bool IsSuccess => Entry.Severity == LogSeverity.Success;

    public bool IsInfo => Entry.Severity == LogSeverity.Info;

    public string Icon => Entry.Severity switch
    {
        LogSeverity.Error => "circle-x",
        LogSeverity.Warning => "triangle-alert",
        LogSeverity.Success => "circle-check",
        _ => "circle-dot",
    };

    public string SeverityName => Entry.Severity switch
    {
        LogSeverity.Error => "Error",
        LogSeverity.Warning => "Warning",
        LogSeverity.Success => "Success",
        _ => "Information",
    };

    public string DateText => Entry.Time?.ToString("d MMM yyyy, HH:mm:ss.fff", System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty;

    public string Source => Entry.Source;

    public string Context => Entry.Context;
}
