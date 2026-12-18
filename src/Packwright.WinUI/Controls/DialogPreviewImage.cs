using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace Packwright.WinUI.Controls;

/// <summary>Displays an in-memory PNG screenshot of a real rendered PSAppDeployToolkit dialog.</summary>
public sealed partial class DialogPreviewImage : UserControl
{
    private readonly Image _image = new()
    {
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Top,
    };

    private byte[]? _loadedBytes;
    private int _loadGeneration;
    private bool _isLoaded;

    public static readonly DependencyProperty ImageBytesProperty =
        DependencyProperty.Register(nameof(ImageBytes), typeof(byte[]), typeof(DialogPreviewImage), new PropertyMetadata(null, OnImageBytesChanged));

    public DialogPreviewImage()
    {
        IsTabStop = false;
        Content = _image;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public byte[]? ImageBytes
    {
        get => (byte[]?)GetValue(ImageBytesProperty);
        set => SetValue(ImageBytesProperty, value);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        _ = LoadAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _loadGeneration++;
    }

    private static void OnImageBytesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (DialogPreviewImage)d;
        if (control._isLoaded)
        {
            _ = control.LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        var bytes = ImageBytes;
        if (ReferenceEquals(bytes, _loadedBytes))
        {
            // Already showing these bytes: drop any load still decoding an image that was replaced since.
            _loadGeneration++;
            return;
        }

        var generation = ++_loadGeneration;
        if (bytes is not { Length: > 0 })
        {
            _loadedBytes = null;
            _image.Source = null;
            return;
        }

        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }

            stream.Seek(0);
            if (generation != _loadGeneration || !_isLoaded)
            {
                return;
            }

            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            if (generation == _loadGeneration && _isLoaded)
            {
                _loadedBytes = bytes;
                _image.Source = bitmap;
            }
        }
        catch (Exception)
        {
            if (generation == _loadGeneration)
            {
                _loadedBytes = null;
                _image.Source = null;
            }
        }
    }
}
