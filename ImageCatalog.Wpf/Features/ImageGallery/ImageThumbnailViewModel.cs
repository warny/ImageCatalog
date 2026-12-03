using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Owns the thumbnail request for one realized gallery tile.</summary>
public sealed class ImageThumbnailViewModel(string path, IThumbnailLoader loader) : ViewModel
{
    private CancellationTokenSource? active;
    private readonly string fullPath = path;
    public string Name => Path.GetFileName(fullPath);
    public BitmapSource? Preview { get; private set; }
    public string Hint { get; private set; } = path;

    /// <summary>Requests a thumbnail and takes ownership of the result if the tile is still realized.</summary>
    public async Task LoadAsync()
    {
        if (active is not null || Preview is not null) return;
        using var request = new CancellationTokenSource();
        active = request;
        try
        {
            var preview = await loader.LoadAsync(fullPath, request.Token);
            if (request.IsCancellationRequested) return;
            Preview = preview;
            Hint = fullPath;
            Notify(nameof(Preview));
            Notify(nameof(Hint));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (DirectorySession.IsFileError(ex) || ex is FileFormatException or COMException or InvalidOperationException)
        {
            if (request.IsCancellationRequested) return;
            Hint = $"Aperçu indisponible. {ex.Message}";
            Notify(nameof(Hint));
        }
        finally
        {
            if (ReferenceEquals(active, request)) active = null;
        }
    }

    /// <summary>Cancels a request and releases the tile's decoded image.</summary>
    public void Release()
    {
        active?.Cancel();
        active = null;
        Preview = null;
        Notify(nameof(Preview));
    }
}
