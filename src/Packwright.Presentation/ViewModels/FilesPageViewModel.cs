using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core;
using Packwright.Core.Analysis;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

public sealed partial class FilesPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;

    public FilesPageViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        Session = session;
        Reload();
    }

    public override string Title => "Files";

    public override string Subtitle => "Installers and supporting files copied into the package.";

    public override string Icon => "folder";

    public ProjectSession Session { get; }

    public ObservableCollection<PackageFileViewModel> Files { get; } = [];

    [ObservableProperty] public partial PackageFileViewModel? SelectedFile { get; set; }

    [ObservableProperty] public partial bool IsDropTarget { get; set; }

    public bool IsEmpty => Files.Count == 0;

    public int ItemCount => Files.Count;

    public string ItemCountText => Files.Count switch
    {
        0 => "No items",
        1 => "1 item",
        var n => $"{n} items",
    };

    public bool HasMissing => Files.Any(f => !f.Exists);

    private void Reload()
    {
        foreach (var existing in Files)
        {
            existing.Detach();
        }

        Files.Clear();
        foreach (var file in Session.Project.Files)
        {
            Files.Add(new PackageFileViewModel(file, Session));
        }

        SelectedFile ??= Files.FirstOrDefault();
        RaiseCountProperties();
    }

    public override void Dispose()
    {
        foreach (var existing in Files)
        {
            existing.Detach();
        }
    }

    private void RaiseCountProperties()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ItemCount));
        OnPropertyChanged(nameof(ItemCountText));
        OnPropertyChanged(nameof(HasMissing));
    }

    public override void OnShown() => RefreshFiles();

    public override void OnProjectChanged() => RefreshFiles();

    private void RefreshFiles()
    {
        if (!Files.Select(f => f.File).SequenceEqual(Session.Project.Files))
        {
            var selectedModel = SelectedFile?.File;
            var existingByModel = new Dictionary<PackageFile, PackageFileViewModel>(Files.Count);
            foreach (var existing in Files)
            {
                existingByModel[existing.File] = existing;
            }

            var kept = new HashSet<PackageFile>(Session.Project.Files);
            foreach (var stale in Files.Where(f => !kept.Contains(f.File)).ToList())
            {
                stale.Detach();
            }

            Files.Clear();
            foreach (var file in Session.Project.Files)
            {
                if (existingByModel.TryGetValue(file, out var vm))
                {
                    vm.RefreshExists();
                    Files.Add(vm);
                }
                else
                {
                    Files.Add(new PackageFileViewModel(file, Session));
                }
            }

            SelectedFile = (selectedModel is null ? null : Files.FirstOrDefault(f => f.File == selectedModel))
                ?? Files.FirstOrDefault();
            RaiseCountProperties();
            return;
        }

        foreach (var file in Files)
        {
            file.RefreshExists();
        }

        OnPropertyChanged(nameof(HasMissing));
    }

    [RelayCommand]
    private void Recheck()
    {
        RefreshFiles();
        _main.RefreshSession(force: true);
        _main.CheckSourcesInBackground(Session);
    }

    [RelayCommand]
    private async Task Locate(PackageFileViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var title = $"Locate {item.Name}";
        var path = item.File.IsDirectory
            ? await _main.Dialogs.PickFolderAsync(title)
            : await _main.Dialogs.OpenFileAsync(title, FileTypes.AllFiles);
        if (path is null)
        {
            return;
        }

        var sources = SourceRelocation.Capture(Session.Project);
        string? problem;
        IReadOnlyList<SourceLocation> moved = [];
        try
        {
            problem = await Task.Run(() => ProjectValidator.CheckRelocation(item.File, path));
            if (problem is null)
            {
                moved = await Task.Run(() => SourceRelocation.FindMoved(sources, item.File, path));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = ex.Message;
        }

        if (_main.Session != Session || !Files.Contains(item))
        {
            return;
        }

        if (problem is not null)
        {
            await _main.Dialogs.AskAsync("Couldn't reconnect the source", problem, "OK");
            return;
        }

        item.SetSource(path);
        var others = 0;
        foreach (var (file, newPath) in moved)
        {
            // It can have been removed or located by hand while the others were looked for.
            if (Files.FirstOrDefault(f => f.File == file) is { } other && other.SourcePath == sources.First(s => s.File == file).Path)
            {
                other.SetSource(newPath);
                others++;
            }
        }

        Recheck();
        var text = others == 0 ? $"Located {item.Name}." : $"Located {item.Name} and {PackageWorkflow.Plural(others, "other item")}.";
        var missing = Files.Count(f => !f.Exists);
        _main.ShowToast(missing == 0 ? text : $"{text} {missing} {(missing == 1 ? "is" : "are")} still missing.");
    }

    [RelayCommand]
    private async Task AddFiles()
    {
        var path = await _main.Dialogs.OpenFileAsync("Add a file", FileTypes.AllFiles);
        if (path is not null && _main.Session == Session)
        {
            await AddPathsAsync([path]);
        }
    }

    [RelayCommand]
    private async Task AddFolder()
    {
        var path = await _main.Dialogs.PickFolderAsync("Add a folder");
        if (path is not null && _main.Session == Session)
        {
            await AddPathsAsync([path]);
        }
    }

    public async Task AddPathsAsync(IEnumerable<string> paths)
    {
        if (_main.Session != Session)
        {
            return;
        }

        var added = false;
        foreach (var raw in paths)
        {
            if (_main.Session != Session)
            {
                return;
            }

            var path = NormalizeCandidatePath(raw);
            if (path.Length == 0 || HasPath(path))
            {
                continue;
            }

            var file = new PackageFile { SourcePath = path, IsDirectory = Directory.Exists(path) };
            if (!file.IsDirectory && IsInstaller(path))
            {
                file.Analysis = await Task.Run(() =>
                {
                    try
                    {
                        return InstallerAnalyzer.Analyze(path);
                    }
                    catch (Exception)
                    {
                        return null;
                    }
                });
                if (_main.Session != Session || HasPath(path))
                {
                    continue;
                }
            }
            else if (!file.IsDirectory)
            {
                file.Folder = Path.GetExtension(path).ToLowerInvariant() is ".mst" or ".msp" or ".cab" ? PackageFolder.Files : PackageFolder.SupportFiles;
            }

            Session.Project.Files.Add(file);
            var vm = new PackageFileViewModel(file, Session);
            Files.Add(vm);
            SelectedFile = vm;
            added = true;
        }

        RaiseCountProperties();
        if (added)
        {
            _main.RefreshSession();
        }
    }

    private static string NormalizeCandidatePath(string raw)
    {
        var trimmed = Path.TrimEndingDirectorySeparator((raw ?? string.Empty).Trim());
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            return Path.IsPathRooted(trimmed) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed)) : trimmed;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return trimmed;
        }
    }

    private bool HasPath(string path) =>
        Session.Project.Files.Any(f => string.Equals(
            NormalizeCandidatePath(Session.Project.ResolvePath(f.SourcePath)),
            path,
            StringComparison.OrdinalIgnoreCase));

    private static bool IsInstaller(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".msi" or ".exe" or ".msp" or ".msix" or ".msixbundle" or ".appx" or ".appxbundle";

    [RelayCommand]
    private void Remove(PackageFileViewModel? file)
    {
        file ??= SelectedFile;
        if (file is null)
        {
            return;
        }

        var index = Files.IndexOf(file);
        if (index < 0)
        {
            return;
        }

        var wasSelected = file == SelectedFile;
        Session.Project.Files.Remove(file.File);
        Files.RemoveAt(index);
        file.Detach();
        if (wasSelected)
        {
            SelectedFile = Files.Count == 0 ? null : Files[Math.Clamp(index, 0, Files.Count - 1)];
        }

        RaiseCountProperties();
        _main.RefreshSession();
    }

    [RelayCommand]
    private void UseAsMainInstaller(PackageFileViewModel? file)
    {
        file ??= SelectedFile;
        if (file?.File.Analysis is not { } analysis || _main.IsHeldUpByBuild())
        {
            return;
        }

        var project = Session.Project;
        var app = project.App;
        if (string.IsNullOrWhiteSpace(app.Name))
        {
            var vendor = ProjectFactory.CleanVendor(analysis.BestPublisher);
            app.Vendor = string.IsNullOrWhiteSpace(app.Vendor) ? vendor : app.Vendor;
            app.Name = ProjectFactory.CleanProductName(analysis.BestName, vendor, analysis.BestVersion);
            app.Version = string.IsNullOrWhiteSpace(app.Version) ? analysis.BestVersion : app.Version;
        }

        // Only for the installer the package is built around, not for another one that gets steps of its own.
        if (project.Install.Main.Count == 0 && analysis.Icon is not null && InstallerSwitches.MainInstaller(project) == file.File)
        {
            ProjectFactory.TakeIcon(project, analysis);
        }
        ProjectFactory.AddDefaultSteps(project, file.File, analysis);
        ProjectFactory.AddRepairs(project, file.File);
        if (project.Detection.Rules.Count == 0)
        {
            ProjectFactory.AddDefaultDetection(project, analysis);
        }

        _main.RefreshPagesAfterBulkChange();
        _main.ShowToast($"Added default deployment steps for {file.Name}.");
    }
}

public sealed partial class PackageFileViewModel : ObservableObject
{
    private long _cachedBytes;

    public PackageFileViewModel(PackageFile file, ProjectSession session)
    {
        File = file;
        Session = session;
        File.PropertyChanged += OnFilePropertyChanged;
        RefreshExists();
    }

    internal void Detach() => File.PropertyChanged -= OnFilePropertyChanged;

    private void OnFilePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PackageFile.SourcePath):
                OnPropertyChanged(nameof(SourcePath));
                OnPropertyChanged(nameof(Name));
                OnPropertyChanged(nameof(Destination));
                OnPropertyChanged(nameof(HasValidTarget));
                break;
            case nameof(PackageFile.Folder):
                OnPropertyChanged(nameof(Folder));
                OnPropertyChanged(nameof(FolderBadge));
                OnPropertyChanged(nameof(Destination));
                OnPropertyChanged(nameof(HasValidTarget));
                OnPropertyChanged(nameof(Description));
                break;
            case nameof(PackageFile.SubFolder):
                OnPropertyChanged(nameof(SubFolder));
                OnPropertyChanged(nameof(Destination));
                OnPropertyChanged(nameof(HasValidTarget));
                break;
            case nameof(PackageFile.IsDirectory):
                OnPropertyChanged(nameof(Icon));
                OnPropertyChanged(nameof(LocateLabel));
                OnPropertyChanged(nameof(Kind));
                OnPropertyChanged(nameof(Description));
                OnPropertyChanged(nameof(Size));
                break;
        }
    }

    public PackageFile File { get; }

    public ProjectSession Session { get; }

    public string Name => File.FileName;

    /// <summary>What a screen reader says for the file in its list.</summary>
    public override string ToString() => $"{Name}, {FolderBadge}";

    public string SourcePath => Session.Project.ResolvePath(File.SourcePath);

    public string Icon => File.IsDirectory ? "folder" : File.Analysis is null ? "file-text" : File.Analysis.Kind switch
    {
        InstallerKind.Msi or InstallerKind.Msp => "package",
        InstallerKind.Msix => "box",
        _ => "play",
    };

    public PackageFolder Folder
    {
        get => File.Folder;
        set
        {
            if (File.Folder == value)
            {
                return;
            }

            File.Folder = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FolderBadge));
            OnPropertyChanged(nameof(Destination));
            OnPropertyChanged(nameof(HasValidTarget));
            OnPropertyChanged(nameof(Description));
        }
    }

    public string FolderBadge => Folder == PackageFolder.Files ? "Files" : "SupportFiles";

    public string SubFolder
    {
        get => File.SubFolder;
        set
        {
            var normalized = value ?? string.Empty;
            if (File.SubFolder == normalized)
            {
                return;
            }

            File.SubFolder = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Destination));
            OnPropertyChanged(nameof(HasValidTarget));
        }
    }

    public string Destination => $"{File.Folder}\\{File.RelativeTarget}";

    public bool HasValidTarget => PackageBuilder.IsValidTarget(File);

    public string Size => !Exists || File.IsDirectory ? string.Empty
        : FormatSize(File.Analysis?.FileSize ?? _cachedBytes);

    public string LocateLabel => File.IsDirectory ? "Locate folder" : "Locate file";

    public bool IsInstaller => File.Analysis is not null;

    public string Kind => File.Analysis is { } a ? $"{a.FrameworkDisplayName}" : File.IsDirectory ? "Folder" : "File";

    public string Description => $"{Folder}  ·  {Kind}";

    public IReadOnlyList<DetailItem> Details
    {
        get
        {
            if (File.Analysis is not { } a)
            {
                return [];
            }

            var list = new List<DetailItem>();
            void Add(string label, string value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    list.Add(new DetailItem(label, value));
                }
            }

            Add("Installer type", a.FrameworkDisplayName);
            Add("Recognised with", a.Confidence.ToString().ToLowerInvariant() + " confidence");
            Add("Product", a.BestName);
            Add("Version", a.BestVersion);
            Add("Publisher", a.BestPublisher);
            Add("Architecture", a.Architecture);
            Add("Language", a.Language);
            Add("Product code", a.ProductCode);
            Add("Upgrade code", a.UpgradeCode);
            Add("Package name", a.PackageIdentityName);
            Add("Silent install", a.SilentInstallArgs);
            Add("Silent uninstall", a.SilentUninstallArgs);
            return list;
        }
    }

    public IReadOnlyList<string> Notes => File.Analysis?.Notes ?? [];

    [ObservableProperty] public partial bool Exists { get; set; }

    public void RefreshExists()
    {
        var resolved = SourcePath;
        OnPropertyChanged(nameof(SourcePath));
        var exists = File.ExistsAt(resolved);
        long bytes = 0;
        if (exists && !File.IsDirectory && File.Analysis is null)
        {
            try
            {
                var info = new FileInfo(resolved);
                if (info.Exists)
                {
                    bytes = info.Length;
                }
                else
                {
                    exists = false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                exists = false;
            }
        }

        _cachedBytes = bytes;
        Exists = exists;
        OnPropertyChanged(nameof(Size));
    }

    public void SetSource(string path)
    {
        File.SourcePath = path;
        OnPropertyChanged(nameof(SourcePath));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Destination));
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} bytes",
    };
}

public sealed record DetailItem(string Label, string Value);
