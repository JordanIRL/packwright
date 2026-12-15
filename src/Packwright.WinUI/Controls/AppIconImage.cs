using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace Packwright.WinUI.Controls;

/// <summary>Displays an image file from memory so the source file is never locked and edits on disk refresh cleanly.</summary>
public sealed partial class AppIconImage : UserControl
{
    private const long MaxBytes = 20 * 1024 * 1024;
    private const int MaxDecodeDimension = 128;

    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private string _loadedPath = string.Empty;
    private long _loadedRevision = -1;
    private int _loadGeneration;
    private bool _reloadQueued;
    private bool _isLoaded;

    public static readonly DependencyProperty SourcePathProperty =
        DependencyProperty.Register(nameof(SourcePath), typeof(string), typeof(AppIconImage), new PropertyMetadata(string.Empty, OnSourceChanged));

    public static readonly DependencyProperty RevisionProperty =
        DependencyProperty.Register(nameof(Revision), typeof(long), typeof(AppIconImage), new PropertyMetadata(0L, OnSourceChanged));

    public AppIconImage()
    {
        IsTabStop = false;
        Content = _image;
        _image.ImageFailed += OnImageFailed;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public string SourcePath
    {
        get => (string)GetValue(SourcePathProperty);
        set => SetValue(SourcePathProperty, value);
    }

    public long Revision
    {
        get => (long)GetValue(RevisionProperty);
        set => SetValue(RevisionProperty, value);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        ScheduleReload();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _reloadQueued = false;
        _loadGeneration++;
    }

    private void OnImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        ResetLoadedKey();
        _image.Source = null;
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((AppIconImage)d).ScheduleReload();

    private void ResetLoadedKey()
    {
        _loadedPath = string.Empty;
        _loadedRevision = -1;
    }

    /// <summary>Coalesces simultaneous SourcePath and Revision updates into a single off-thread read.</summary>
    private void ScheduleReload()
    {
        if (!_isLoaded || _reloadQueued)
        {
            return;
        }

        _reloadQueued = true;
        if (DispatcherQueue is { } queue)
        {
            queue.TryEnqueue(() =>
            {
                _reloadQueued = false;
                if (_isLoaded)
                {
                    _ = ReloadAsync();
                }
            });
        }
        else
        {
            _reloadQueued = false;
            _ = ReloadAsync();
        }
    }

    private async Task ReloadAsync()
    {
        var path = (SourcePath ?? string.Empty).Trim();
        var revision = Revision;
        if (string.Equals(path, _loadedPath, StringComparison.OrdinalIgnoreCase) && revision == _loadedRevision)
        {
            return;
        }

        var generation = ++_loadGeneration;
        if (string.IsNullOrWhiteSpace(path))
        {
            _loadedPath = string.Empty;
            _loadedRevision = revision;
            _image.Source = null;
            return;
        }

        try
        {
            var bytes = await Task.Run(() => ReadBoundedBytes(path));
            if (generation != _loadGeneration || !_isLoaded)
            {
                return;
            }

            if (bytes is null)
            {
                ResetLoadedKey();
                _image.Source = null;
                return;
            }

            using var memory = new MemoryStream(bytes, writable: false);
            using var stream = memory.AsRandomAccessStream();
            var (capWidth, capHeight) = await ResolveDecodeCapAsync(stream);
            if (generation != _loadGeneration || !_isLoaded)
            {
                return;
            }

            stream.Seek(0);
            var bitmap = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Physical,
            };
            if (capWidth > 0)
            {
                bitmap.DecodePixelWidth = capWidth;
            }
            else
            {
                bitmap.DecodePixelHeight = capHeight;
            }

            await bitmap.SetSourceAsync(stream);
            if (generation == _loadGeneration && _isLoaded)
            {
                _loadedPath = path;
                _loadedRevision = revision;
                _image.Source = bitmap;
            }
        }
        catch (Exception)
        {
            if (generation == _loadGeneration)
            {
                ResetLoadedKey();
                _image.Source = null;
            }
        }
    }

    private static byte[]? ReadBoundedBytes(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        return info.Length is <= 0 or > MaxBytes ? null : File.ReadAllBytes(path);
    }

    private static async Task<(int Width, int Height)> ResolveDecodeCapAsync(Windows.Storage.Streams.IRandomAccessStream stream)
    {
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(stream);
            return decoder.PixelHeight > decoder.PixelWidth
                ? (0, MaxDecodeDimension)
                : (MaxDecodeDimension, 0);
        }
        catch (Exception)
        {
            return (MaxDecodeDimension, 0);
        }
    }
}
