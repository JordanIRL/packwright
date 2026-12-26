using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>The generated deployment script and the other files the build writes, read-only.</summary>
public sealed partial class ScriptPageViewModel : PageViewModel
{
    private const int BackgroundAnalysisThreshold = 2_000;

    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;
    private CancellationTokenSource? _analysisCts;
    private int _analysisGeneration;
    private (string Text, CommandSource Source)? _lastAnalyzedKey;
    private (string Text, CommandSource Source)? _inFlightAnalysisKey;
    private bool _disposed;

    public ScriptPageViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
        SelectedFile = Files[0];
    }

    internal Task Analyzing { get; private set; } = Task.CompletedTask;

    /// <summary>Checks a generated script in tests that need to see or hold up what happens.</summary>
    internal Func<string, PsadtCommandCatalog, IReadOnlySet<string>, CancellationToken, IReadOnlyList<ScriptProblem>> Analyze { get; set; } =
        static (script, catalog, extensions, ct) => ScriptAnalyzer.Analyze(script, catalog, extensions, ct);

    public override string Title => "Script";

    public override string Subtitle => "The PowerShell Packwright writes. It updates as you edit the package.";

    public override string Icon => "file-code";

    public IReadOnlyList<GeneratedFile> Files { get; } =
    [
        new("Invoke-AppDeployToolkit.ps1", "The deployment script in the package root.", GeneratedFileKind.Script),
        new("Detection.ps1", "The Intune detection script, when detection uses a script.", GeneratedFileKind.Detection),
        new("Toolkit settings", "Values changed in config.psd1 and strings.psd1.", GeneratedFileKind.Settings),
    ];

    [ObservableProperty] public partial GeneratedFile SelectedFile { get; set; }

    /// <summary>The selected file, with \n line endings.</summary>
    [ObservableProperty] public partial string Text { get; set; } = string.Empty;

    [ObservableProperty] public partial IReadOnlyList<ScriptProblemViewModel> Problems { get; set; } = [];

    [ObservableProperty] public partial string Summary { get; set; } = string.Empty;

    public bool HasProblems => Problems.Count > 0;

    public string ToolkitVersion => _main.SettingsPage.DefaultToolkit?.Version ?? ScriptGeneratorOptions.DefaultToolkitVersion;

    /// <summary>Raised when the view should scroll the editor to a line.</summary>
    public event EventHandler<int>? LineRequested;

    partial void OnSelectedFileChanged(GeneratedFile value) => Regenerate();

    partial void OnProblemsChanged(IReadOnlyList<ScriptProblemViewModel> value) => OnPropertyChanged(nameof(HasProblems));

    public override void OnShown() => Regenerate();

    public override void OnHidden() => CancelAnalysis();

    public override void OnProjectChanged() => Regenerate();

    public override void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelAnalysis();
        base.Dispose();
    }

    private void Regenerate()
    {
        if (_disposed)
        {
            return;
        }

        string text;
        var generated = true;
        try
        {
            text = SelectedFile.Kind switch
            {
                GeneratedFileKind.Script => ScriptGenerator.Generate(_session.Project, new ScriptGeneratorOptions { ToolkitVersion = ToolkitVersion }),
                GeneratedFileKind.Detection => DetectionScriptGenerator.ForProject(_session.Project) ?? "# This package uses detection rules that Intune checks itself, so there's no detection script.\r\n",
                _ => SettingsText(_session.Project),
            };
        }
        catch (Exception ex)
        {
            text = $"# The script couldn't be generated: {ex.Message}";
            generated = false;
        }

        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        Text = text;

        var lines = text.Count(c => c == '\n') + 1;
        Summary = SelectedFile.Kind == GeneratedFileKind.Settings
            ? SelectedFile.Description
            : $"{lines} lines, for PSAppDeployToolkit {ToolkitVersion}";
        OnPropertyChanged(nameof(ToolkitVersion));

        if (!generated || SelectedFile.Kind == GeneratedFileKind.Settings)
        {
            CancelAnalysis();
            _lastAnalyzedKey = null;
            Problems = [];
            Analyzing = Task.CompletedTask;
            return;
        }

        var source = _session.CommandSource;
        var key = (text, source);
        if (_lastAnalyzedKey == key || _inFlightAnalysisKey == key)
        {
            return;
        }

        CancelAnalysis();

        if (text.Length < BackgroundAnalysisThreshold)
        {
            var commands = source.Load();
            Problems = Analyze(text, commands.Catalog, commands.Extensions, CancellationToken.None)
                .Select(p => new ScriptProblemViewModel(p.Line, p.Column, p.Message))
                .ToList();
            _lastAnalyzedKey = key;
            Analyzing = Task.CompletedTask;
            return;
        }

        var generation = _analysisGeneration;
        var cts = new CancellationTokenSource();
        _analysisCts = cts;
        _lastAnalyzedKey = null;
        _inFlightAnalysisKey = key;
        Problems = [];
        Analyzing = AnalyzeInBackgroundAsync(text, source, generation, cts);
    }

    private async Task AnalyzeInBackgroundAsync(string text, CommandSource source, int generation, CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var found = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var commands = source.Load();
                return Analyze(text, commands.Catalog, commands.Extensions, token);
            }, token);

            if (_disposed || token.IsCancellationRequested || _analysisGeneration != generation || Text != text)
            {
                return;
            }

            Problems = found.Select(p => new ScriptProblemViewModel(p.Line, p.Column, p.Message)).ToList();
            _lastAnalyzedKey = (text, source);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!_disposed && !token.IsCancellationRequested && _analysisGeneration == generation && Text == text)
            {
                Problems = [];
            }
        }
        finally
        {
            if (_analysisCts == cts)
            {
                _analysisCts = null;
                _inFlightAnalysisKey = null;
            }

            cts.Dispose();
        }
    }

    private void CancelAnalysis()
    {
        _analysisGeneration++;
        _inFlightAnalysisKey = null;
        var cts = _analysisCts;
        _analysisCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private string SettingsText(PackageProject project)
    {
        var (assets, optionalAssets) = AssetNames(
            project,
            _main.Settings.DefaultLogoPath,
            _main.Settings.DefaultDarkLogoPath,
            _main.Settings.DefaultTaskbarIconPath);
        var config = Psd1Patcher.ConfigPatches(project.Toolkit, assets);
        if (_session.SupportsToolkit42)
        {
            foreach (var (key, value) in Psd1Patcher.OptionalConfigPatches(project.Toolkit, optionalAssets))
            {
                config.TryAdd(key, value);
            }
        }

        var strings = new Dictionary<string, string>(Psd1Patcher.StringsPatches(project.Experience), StringComparer.OrdinalIgnoreCase);
        var wording = project.Experience.Wording;
        if (!string.IsNullOrWhiteSpace(wording.WelcomeCloseMessage))
        {
            strings["CloseAppsPrompt.Fluent.DialogMessage.*"] = Ps.DataString(wording.WelcomeCloseMessage.Trim());
        }

        if (!string.IsNullOrWhiteSpace(wording.WelcomeNoProcessesMessage))
        {
            strings["CloseAppsPrompt.Fluent.DialogMessageNoProcesses.*"] = Ps.DataString(wording.WelcomeNoProcessesMessage.Trim());
        }

        if (!string.IsNullOrWhiteSpace(wording.RestartMessage))
        {
            strings["RestartPrompt.Message.*"] = Ps.DataString(wording.RestartMessage.Trim());
        }

        if (!string.IsNullOrWhiteSpace(wording.BlockExecutionMessage))
        {
            strings["BlockExecutionText.Message.*"] = Ps.DataString(wording.BlockExecutionMessage.Trim());
        }

        var sb = new StringBuilder();
        sb.Append("# Config\\config.psd1\n");
        if (config.Count == 0)
        {
            sb.Append("# Toolkit defaults, no changes.\n");
        }

        foreach (var (key, value) in config.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(key).Append(" = ").Append(value).Append('\n');
        }

        sb.Append("\n# Strings\\strings.psd1\n");
        if (strings.Count == 0)
        {
            sb.Append("# Toolkit defaults, no changes.\n");
        }

        foreach (var (key, value) in strings)
        {
            sb.Append(key).Append(" = ").Append(value).Append('\n');
        }

        if (project.Toolkit.Extensions.Count > 0)
        {
            sb.Append("\n# Bundled PSADT extensions\n");
            foreach (var ext in project.Toolkit.Extensions)
            {
                sb.Append("# + ").Append(ext).Append('\n');
            }
        }

        return sb.ToString();
    }

    private static (Dictionary<string, string> Assets, Dictionary<string, string> OptionalAssets) AssetNames(
        PackageProject project,
        string? defaultLogoPath,
        string? defaultDarkLogoPath,
        string? defaultTaskbarIconPath)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var optional = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hasOwnLight = project.App.HasIcon;
        var iconPath = project.App.UsesInstallerIcon ? AppIcon.InstallerIconName
            : hasOwnLight ? project.App.IconPath.Trim()
            : (defaultLogoPath ?? string.Empty).Trim();
        if (AppIcon.IsSupportedPath(iconPath))
        {
            var logo = "Logo" + Path.GetExtension(iconPath).ToLowerInvariant();
            names["Logo"] = logo;
            names["LogoDark"] = logo;
        }

        var darkPath = !string.IsNullOrWhiteSpace(project.App.DarkIconPath)
            ? project.App.DarkIconPath.Trim()
            : (!hasOwnLight ? (defaultDarkLogoPath ?? string.Empty).Trim() : string.Empty);
        if (AppIcon.IsSupportedPath(darkPath))
        {
            names["LogoDark"] = "LogoDark" + Path.GetExtension(darkPath).ToLowerInvariant();
        }

        var taskbarPath = !string.IsNullOrWhiteSpace(project.App.TaskbarIconPath)
            ? project.App.TaskbarIconPath.Trim()
            : (defaultTaskbarIconPath ?? string.Empty).Trim();
        if (AppIcon.IsSupportedTaskbarIconPath(taskbarPath))
        {
            optional["TaskbarIcon"] = "TaskbarIcon" + Path.GetExtension(taskbarPath).ToLowerInvariant();
        }

        return (names, optional);
    }

    [RelayCommand]
    private void GoToLine(ScriptProblemViewModel problem) => LineRequested?.Invoke(this, problem.Line);

    [RelayCommand]
    private async Task Copy()
    {
        await _main.Dialogs.CopyTextAsync(Text.Replace("\n", "\r\n"));
        _main.ShowToast($"Copied {SelectedFile.Name}.");
    }

    [RelayCommand]
    private async Task Export()
    {
        var content = Text;
        var isSettings = SelectedFile.Kind == GeneratedFileKind.Settings;
        var name = isSettings ? "Toolkit-settings.txt" : SelectedFile.Name;
        var primaryType = isSettings ? new FileType("Text files", "*.txt") : FileTypes.PowerShell;
        var path = await _main.Dialogs.SaveFileAsync($"Save {SelectedFile.Name}", name, Path.GetExtension(name).TrimStart('.'), primaryType, FileTypes.AllFiles);
        if (path is null)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(path, content.Replace("\n", "\r\n"), new UTF8Encoding(true));
            _main.ShowToast($"Saved {Path.GetFileName(path)}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            await _main.Dialogs.AskAsync("Couldn't save the file", ex.Message, "OK");
        }
    }
}

public enum GeneratedFileKind
{
    Script,
    Detection,
    Settings,
}

public sealed record GeneratedFile(string Name, string Description, GeneratedFileKind Kind);

public sealed record ScriptProblemViewModel(int Line, int Column, string Message)
{
    public string Location => $"Line {Line}";

    /// <summary>What a screen reader says for the problem in its list.</summary>
    public override string ToString() => $"{Location}, {Message}";
}
