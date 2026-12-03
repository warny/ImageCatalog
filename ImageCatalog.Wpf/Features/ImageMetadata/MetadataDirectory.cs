using System.Collections.Concurrent;
using System.IO;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.ImageMetadata;

/// <summary>Tracks a directory's companion index and batches invalidations for realized photographs.</summary>
public sealed class MetadataDirectory(
    IImageMetadataService service, Func<bool> preferAppend, SynchronizationContext ui, IErrorPresenter? errors = null) : IDisposable
{
    private readonly SemaphoreSlim indexLane = new(1);
    private readonly ConcurrentDictionary<string, byte> dirty = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, ImageMetadataViewModel> images = new(StringComparer.Ordinal);
    private FileSystemWatcher? watcher;
    private CancellationTokenSource? pending;
    private string? directory;
    private int notificationPosted;
    private bool disposed;
    private bool repeat;

    /// <summary>Replaces directory membership without reading individual image or XMP metadata.</summary>
    public void Open(DirectorySelection? selection)
    {
        foreach (var image in images.Values) image.Retire();
        var next = selection?.Path;
        if (!string.Equals(directory, next, StringComparison.Ordinal))
        {
            watcher?.Dispose();
            watcher = null;
            directory = next;
        }
        images = selection?.Files.ToDictionary(path => path, path => new ImageMetadataViewModel(path, service, errors),
            StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
        Schedule(immediate: true);
    }

    /// <summary>Returns the shared per-photo model for the current selection.</summary>
    public ImageMetadataViewModel For(string path) => images[path];

    /// <summary>Reconsiders the current index after a naming preference change.</summary>
    public void PreferencesChanged() => Schedule(immediate: true);

    /// <summary>Queues a companion refresh for a successful write affecting the displayed directory.</summary>
    public void CompanionWritten(string path)
    {
        if (string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase))
        {
            MarkDirty(path);
            Schedule(immediate: false);
        }
    }

    /// <summary>Stops watches and invalidates outstanding work.</summary>
    public void Dispose()
    {
        disposed = true;
        pending?.Cancel();
        watcher?.Dispose();
        foreach (var image in images.Values) image.Retire();
    }

    /// <summary>Coalesces filesystem notifications onto the UI context.</summary>
    private void PostUpdate(FileSystemWatcher sender)
    {
        string watchedPath = sender.Path;
        if (Interlocked.Exchange(ref notificationPosted, 1) == 1) return;
        ui.Post(_ =>
        {
            Interlocked.Exchange(ref notificationPosted, 0);
            if (string.Equals(watchedPath, directory, StringComparison.OrdinalIgnoreCase)) Schedule(immediate: false);
        }, null);
    }

    /// <summary>Starts a bounded, replaceable index pass.</summary>
    private void Schedule(bool immediate)
    {
        if (disposed) return;
        if (!immediate && pending is not null)
        {
            repeat = true;
            return;
        }
        pending?.Cancel();
        pending = null;
        repeat = false;
        if (directory is null) return;
        var request = new CancellationTokenSource();
        pending = request;
        var snapshot = images;
        string folder = directory;
        bool append = preferAppend();
        bool watch = watcher is null;
        UiTasks.Start(() => RefreshAsync(folder, snapshot, append, immediate, watch, request), errors);
    }

    /// <summary>Rebuilds the filename index off the dispatcher and rejects results from retired requests.</summary>
    private async Task RefreshAsync(string folder, Dictionary<string, ImageMetadataViewModel> snapshot, bool append,
        bool immediate, bool watch, CancellationTokenSource request)
    {
        using (request)
        {
            var token = request.Token;
            FileSystemWatcher? created = null;
            try
            {
                if (!immediate) await Task.Delay(180, token);
                var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in dirty.Keys)
                    if (dirty.TryRemove(path, out _)) changed.Add(path);
                await indexLane.WaitAsync(token);
                IReadOnlyDictionary<string, XmpCompanion> index;
                try
                {
                    index = await Task.Run(() =>
                    {
                        if (watch) created = CreateWatcher(folder);
                        var files = new List<string>();
                        foreach (var file in Directory.EnumerateFiles(folder))
                        {
                            token.ThrowIfCancellationRequested();
                            files.Add(file);
                        }
                        return XmpSidecarResolver.Index(snapshot.Keys, files, append);
                    }, token);
                }
                finally { indexLane.Release(); }
                if (!ReferenceEquals(pending, request) || token.IsCancellationRequested) return;
                if (created is not null)
                {
                    watcher?.Dispose();
                    watcher = created;
                    created = null;
                }
                foreach (var (path, image) in snapshot)
                {
                    var companion = index[path];
                    bool refresh = immediate || changed.Contains("") || changed.Contains(path) ||
                        companion.Selected is { } selected && changed.Contains(selected);
                    image.SetCompanion(companion, refresh);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (DirectorySession.IsFileError(ex))
            {
                System.Diagnostics.Trace.TraceWarning("Index XMP indisponible : {0}", ex.Message);
            }
            finally
            {
                created?.Dispose();
                if (ReferenceEquals(pending, request))
                {
                    pending = null;
                    if (repeat)
                    {
                        repeat = false;
                        Schedule(immediate: false);
                    }
                }
            }
        }
    }

    /// <summary>Starts a best-effort filesystem watch without blocking the UI.</summary>
    private FileSystemWatcher? CreateWatcher(string folder)
    {
        FileSystemWatcher? created = null;
        try
        {
            created = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            created.Changed += OnFileChanged;
            created.Created += OnFileChanged;
            created.Deleted += OnFileChanged;
            created.Renamed += OnFileChanged;
            created.Error += (_, _) =>
            {
                MarkDirty("");
                PostUpdate(created);
            };
            created.EnableRaisingEvents = true;
            return created;
        }
        catch (Exception ex) when (DirectorySession.IsFileError(ex))
        {
            created?.Dispose();
            System.Diagnostics.Trace.TraceWarning("Surveillance XMP indisponible : {0}", ex.Message);
            return null;
        }
    }

    /// <summary>Schedules an index pass for an image or XMP change, ignoring temporary state files.</summary>
    private void OnFileChanged(object sender, FileSystemEventArgs args)
    {
        bool relevant = IsRelevant(args.FullPath);
        if (relevant) MarkDirty(args.FullPath);
        if (args is RenamedEventArgs renamed && IsRelevant(renamed.OldFullPath))
        {
            MarkDirty(renamed.OldFullPath);
            relevant = true;
        }
        if (relevant) PostUpdate((FileSystemWatcher)sender);
    }

    /// <summary>Bounds queued path invalidations, falling back to rechecking visible images on overflow.</summary>
    private void MarkDirty(string path)
    {
        if (dirty.Count > 1024) dirty.TryAdd("", 0);
        else dirty.TryAdd(path, 0);
    }

    /// <summary>Recognizes observable files involved in metadata consultation.</summary>
    private static bool IsRelevant(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".xmp", StringComparison.OrdinalIgnoreCase) ||
            ImageCatalog.Formats.ImageSelection.ExtensionsForStateValidation.Contains(extension.TrimStart('.'), StringComparer.OrdinalIgnoreCase);
    }
}
