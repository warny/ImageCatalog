using System.IO;
using ImageCatalog.Core;

namespace ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Providers;

/// <summary>Resolves catalog previews across folders without directory watchers per catalog entry.</summary>
internal sealed class CrossDirectoryThumbnailProvider<T>(ThumbnailSubDirectory definition,
    Func<Stream, string, ThumbnailRequest, SourceStamp, CancellationToken, ThumbnailResult<T>> decode)
    : IThumbnailProvider<T>, IThumbnailPreviewValidator<T>, IDisposable where T : class
{
    private const int FolderLimit = 12;
    private readonly object gate = new();
    private readonly Dictionary<string, SubDirectoryThumbnailProvider<T>> folders = new(StringComparer.Ordinal);
    private readonly LinkedList<string> recent = new();
    private bool disposed;

    public ThumbnailResult<T>? Read(ThumbnailRequest request, CancellationToken token) =>
        ForPath(request.Path)?.Read(request, token);

    public bool IsCurrent(ThumbnailResult<T> result) =>
        ForPath(result.Request.Path)?.IsCurrent(result) == true;

    private SubDirectoryThumbnailProvider<T>? ForPath(string path)
    {
        if (Path.GetDirectoryName(path) is not { } directory) return null;
        lock (gate)
        {
            if (disposed) return null;
            recent.Remove(directory);
            recent.AddFirst(directory);
            if (folders.TryGetValue(directory, out var existing)) return existing;
            if (recent.Count > FolderLimit && recent.Last is { Value: var oldest })
            {
                recent.RemoveLast();
                folders.Remove(oldest, out var retired);
                retired?.Dispose();
            }
            return folders[directory] = new(directory, definition, decode, watchChanges: false);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            foreach (var provider in folders.Values) provider.Dispose();
            recent.Clear();
            folders.Clear();
        }
    }
}
