using System.IO;
using ImageCatalog.Core;

namespace ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Providers;

/// <summary>Reads bounded previews exclusively from the indexed thumbnail directory.</summary>
public sealed class NasThumbnailProvider<T>(
    string directory, Func<Stream, ThumbnailRequest, SourceStamp, CancellationToken, ThumbnailResult<T>> decode)
    : IThumbnailProvider<T>, IThumbnailPreviewValidator<T>, IDisposable where T : class
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private readonly object gate = new();
    private Lazy<NasThumbnailIndex>? index;
    private FileSystemWatcher? watcher;
    private bool disposed;

    /// <summary>Disposes the watcher when the directory scope is replaced.</summary>
    public void Dispose()
    {
        FileSystemWatcher? retired;
        lock (gate)
        {
            disposed = true;
            retired = watcher;
            watcher = null;
        }
        retired?.Dispose();
    }

    /// <summary>Defers the read-only index to a NAS worker and shares the current indexing operation.</summary>
    private NasThumbnailIndex GetIndex()
    {
        Lazy<NasThumbnailIndex> current;
        lock (gate)
        {
            if (disposed) return new([]);
            current = index ??= new(BuildIndex);
        }
        return current.Value;
    }

    /// <summary>Enumerates the thumbnail directory once without descending or following reparse entries.</summary>
    private NasThumbnailIndex BuildIndex()
    {
        try
        {
            var folder = Path.Combine(directory, ThumbnailCachePath.DirectoryName);
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return new([]);
            StartWatching(folder);
            return new(Directory.EnumerateFiles(folder, "*", new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
            }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new([]); }
    }

    /// <summary>Best-effort observation of NAS entries created, replaced or removed after indexing.</summary>
    private void StartWatching(string folder)
    {
        lock (gate)
        {
            if (disposed || watcher is not null) return;
        }

        FileSystemWatcher? candidate = null;
        try
        {
            // Initialize the watcher off the dispatcher and outside the scope lock.
            candidate = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            candidate.Changed += (_, _) => Invalidate();
            candidate.Created += (_, _) => Invalidate();
            candidate.Deleted += (_, _) => Invalidate();
            candidate.Renamed += (_, _) => Invalidate();
            candidate.Error += (_, _) => Invalidate();
            candidate.EnableRaisingEvents = true;
            lock (gate)
            {
                if (disposed || watcher is not null) return;
                watcher = candidate;
                candidate = null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            // Explicit refresh and stamp validation remain available if notifications are unavailable.
        }
        finally { candidate?.Dispose(); }
    }

    /// <summary>Invalidates the index for the next visible request without scanning from an event callback.</summary>
    private void Invalidate()
    {
        lock (gate) index = null;
    }

    /// <summary>Keeps each index scoped to originals from its own directory.</summary>
    private string? Find(string original)
    {
        if (!string.Equals(Path.GetDirectoryName(original), directory, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return null;
        var path = GetIndex().Find(original);
        return path is not null && (File.GetAttributes(Path.GetDirectoryName(path)!) & FileAttributes.ReparsePoint) == 0
            ? path : null;
    }

    /// <inheritdoc />
    public bool IsCurrent(ThumbnailResult<T> result)
    {
        try
        {
            var path = Find(result.Request.Path);
            return path is not null && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 &&
                SourceStamp.Read(path) == result.ExternalStamp;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <inheritdoc />
    public ThumbnailResult<T>? Read(ThumbnailRequest request, CancellationToken token)
    {
        var path = Find(request.Path);
        token.ThrowIfCancellationRequested();
        if (path is null || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
        var stamp = SourceStamp.Read(path);
        if (stamp.Length is <= 0 or > MaxBytes || stamp.ModifiedTicks < request.Stamp.ModifiedTicks) return null;
        // Bound the bytes passed to the codec even if the cache file grows during the read.
        using var input = File.OpenRead(path);
        var bytes = new byte[(int)stamp.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1 || SourceStamp.Read(path) != stamp) return null;
        using var bounded = new MemoryStream(bytes, writable: false);
        return decode(bounded, request, stamp, token);
    }
}
