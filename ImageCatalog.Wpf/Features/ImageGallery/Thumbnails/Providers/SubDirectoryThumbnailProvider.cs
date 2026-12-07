using System.IO;
using ImageCatalog.Core;

namespace ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Providers;

/// <summary>Reads bounded previews exclusively from the indexed thumbnail directory.</summary>
public sealed class SubDirectoryThumbnailProvider<T>(
    string directory, ThumbnailSubDirectory definition,
    Func<Stream, string, ThumbnailRequest, SourceStamp, CancellationToken, ThumbnailResult<T>> decode,
    IReadOnlyList<string>? originals = null, TimeProvider? timeProvider = null, bool watchChanges = true)
    : IThumbnailProvider<T>, IThumbnailPreviewValidator<T>, IDisposable where T : class
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private static long nextRevision;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object gate = new();
    private IndexSnapshot? index;
    private FileSystemWatcher? watcher;
    private FileSystemWatcher? parentWatcher;
    private long revision = Interlocked.Increment(ref nextRevision);
    private DateTimeOffset quietUntil;
    private bool disposed;

    /// <summary>Disposes the directory watcher on the caller's worker thread.</summary>
    public void Dispose()
    {
        FileSystemWatcher? retired;
        FileSystemWatcher? retiredParent;
        lock (gate)
        {
            disposed = true;
            retired = watcher;
            watcher = null;
            retiredParent = parentWatcher;
            parentWatcher = null;
            index = null;
        }
        retired?.Dispose();
        retiredParent?.Dispose();
    }

    /// <summary>Shares the current listing and retries missing or inaccessible caches after a short cooldown.</summary>
    private (SubDirectoryThumbnailIndex? Index, long Revision) GetIndex()
    {
        IndexSnapshot current;
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (disposed || now < quietUntil) return (null, revision);
            if (index is null || (index.Build.IsValueCreated && index.Build.Value is null &&
                now - index.Started >= TimeSpan.FromSeconds(1)) ||
                !watchChanges && now - index.Started >= TimeSpan.FromSeconds(15))
                index = new(new(BuildIndex), now, revision);
            current = index;
        }

        var listing = current.Build.Value;
        lock (gate) return !disposed && current.Revision == revision ? (listing, revision) : (null, revision);
    }

    /// <summary>Enumerates immediate entries and watches the configured cache when possible.</summary>
    private SubDirectoryThumbnailIndex? BuildIndex()
    {
        if (watchChanges) StartWatching(directory, parent: true);
        var folder = Path.Combine(directory, definition.Name);
        try
        {
            var attributes = File.GetAttributes(folder);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                return null;
            if (watchChanges) StartWatching(folder);
            return new(Directory.EnumerateFiles(folder, "*", new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
            }), definition, originals);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StopWatching();
            return null;
        }
    }

    /// <summary>Attaches a nonrecursive watcher, retaining manual refresh as a fallback.</summary>
    private void StartWatching(string folder, bool parent = false)
    {
        lock (gate)
        {
            if (disposed || (parent ? parentWatcher : watcher) is not null) return;
        }

        FileSystemWatcher? candidate = null;
        try
        {
            candidate = new FileSystemWatcher(folder)
            {
                NotifyFilter = parent ? NotifyFilters.DirectoryName :
                    NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            if (parent) candidate.Filter = definition.Name;
            candidate.Changed += OnChange;
            candidate.Created += OnChange;
            candidate.Deleted += OnChange;
            candidate.Renamed += OnChange;
            candidate.Error += (sender, _) =>
            {
                StopWatching((FileSystemWatcher)sender!, parent);
                Invalidate();
            };
            candidate.EnableRaisingEvents = true;
            lock (gate)
            {
                if (disposed || (parent ? parentWatcher : watcher) is not null) return;
                if (parent) parentWatcher = candidate;
                else watcher = candidate;
                candidate = null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or
            ArgumentException or System.ComponentModel.Win32Exception) { }
        finally { candidate?.Dispose(); }

        /// <summary>Invalidates the index and detaches the cache watcher after a directory replacement.</summary>
        void OnChange(object sender, FileSystemEventArgs args)
        {
            if (parent) StopWatching();
            Invalidate();
        }
    }

    /// <summary>Detaches a failed watcher without waiting while holding the provider lock.</summary>
    private void StopWatching(FileSystemWatcher? expected = null, bool parent = false)
    {
        FileSystemWatcher? retired;
        lock (gate)
        {
            retired = parent ? parentWatcher : watcher;
            if (expected is not null && retired != expected) return;
            if (parent) parentWatcher = null;
            else watcher = null;
        }
        retired?.Dispose();
    }

    /// <summary>Expires both the listing and previously read pixels, coalescing bursts of notifications.</summary>
    internal void Invalidate()
    {
        lock (gate)
        {
            if (disposed) return;
            revision = Interlocked.Increment(ref nextRevision);
            index = null;
            quietUntil = clock.GetUtcNow().AddMilliseconds(75);
        }
    }

    /// <summary>Resolves an exact cache path and captures the index revision used for it.</summary>
    private (string? Path, long Revision) Find(string original)
    {
        if (!string.Equals(Path.GetDirectoryName(original), directory, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return default;
        var (listing, version) = GetIndex();
        var path = listing?.Find(original);
        if (path is null) return (null, version);
        try
        {
            var attributes = File.GetAttributes(Path.GetDirectoryName(path)!);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
                return (path, version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        StopWatching();
        Invalidate();
        return (null, version);
    }

    /// <inheritdoc />
    public bool IsCurrent(ThumbnailResult<T> result)
    {
        try
        {
            var (path, version) = Find(result.Request.Path);
            return path is not null && version == result.ExternalRevision &&
                string.Equals(path, result.ExternalPath, StringComparison.Ordinal) &&
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 &&
                SourceStamp.Read(path) == result.ExternalStamp && IsCurrent(version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <inheritdoc />
    public ThumbnailResult<T>? Read(ThumbnailRequest request, CancellationToken token)
    {
        var (path, version) = Find(request.Path);
        token.ThrowIfCancellationRequested();
        if (path is null || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
        var stamp = SourceStamp.Read(path);
        if (stamp.Length is <= 0 or > MaxBytes || stamp.ModifiedTicks < request.Stamp.ModifiedTicks) return null;
        using var input = File.OpenRead(path);
        return DecodeBounded(input, request, path, stamp, version, token);
    }

    /// <summary>Reads only the stamped byte count and publishes only against the same index version.</summary>
    private ThumbnailResult<T>? DecodeBounded(Stream input, ThumbnailRequest request, string path,
        SourceStamp stamp, long version, CancellationToken token)
    {
        var bytes = new byte[(int)stamp.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1 || SourceStamp.Read(path) != stamp) return null;
        using var bounded = new MemoryStream(bytes, writable: false);
        var result = decode(bounded, path, request, stamp, token);
        return IsCurrent(version) ? result with { ExternalPath = path, ExternalRevision = version, ExternalStamp = stamp } : null;
    }

    /// <summary>Rejects reads invalidated by a concurrent cache change or scope disposal.</summary>
    private bool IsCurrent(long version)
    {
        lock (gate) return !disposed && revision == version;
    }

    /// <summary>Associates one lazy index build with its version and retry time.</summary>
    private sealed record IndexSnapshot(Lazy<SubDirectoryThumbnailIndex?> Build, DateTimeOffset Started, long Revision);
}
