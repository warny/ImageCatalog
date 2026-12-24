using System.IO;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.ImageMetadata;

/// <summary>Tracks a directory's companion index and batches invalidations for realized photographs.</summary>
public sealed class MetadataDirectory(
    IImageMetadataService service, Func<bool> preferAppend, SynchronizationContext ui, IErrorPresenter? errors = null,
    Func<string, CancellationToken, IEnumerable<string>>? listFiles = null, bool watchChanges = true, Action<string, IReadOnlySet<string>?>? originalChanges = null,
    Action<string, IReadOnlySet<string>?>? companionChanges = null) : IDisposable
{
    private readonly SemaphoreSlim indexLane = new(1);
    private Dictionary<string, ImageMetadataViewModel> images = new(StringComparer.Ordinal);
    private FileSystemWatcher? watcher;
    private CancellationTokenSource? pending;
    private FolderChanges? folder;
    private bool disposed;
    private bool repeat;
    private long requested, finished;
    private readonly List<(long Target, TaskCompletionSource<bool> Completion)> fences = [];

    /// <summary>Waits for the pass covering current requests, excluding later independent changes.</summary>
    internal Task<bool> WaitForCurrentAsync()
    {
        if (pending == null || finished >= requested) return Task.FromResult(!IndexFailed);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fences.Add((requested, completion));
        return completion.Task;
    }

    /// <summary>Completes only waiters whose changes were covered by this pass.</summary>
    private void Finish(long revision, bool success)
    {
        finished = revision;
        for (int i = fences.Count - 1; i >= 0; i--)
            if (fences[i].Target <= revision)
            {
                fences[i].Completion.TrySetResult(success);
                fences.RemoveAt(i);
            }
    }

    internal bool IndexFailed { get; private set; }
    internal Task? Indexing { get; private set; }

    /// <summary>Replaces directory membership without reading individual image or XMP metadata.</summary>
    public void Open(DirectorySelection? selection)
    {
        if (disposed) return;
        var next = selection?.Path;
        if (!string.Equals(folder?.Path, next, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            if (folder is { } previous)
            {
                Finish(requested, true);
                var outstanding = previous.Stop();
                ReportOriginalChanges(previous);
                ReportCompanionChanges(previous.Path, outstanding);
                service.Invalidate(images.Keys.Where(path => Affected(path, outstanding)));
            }
            watcher?.Dispose();
            watcher = null;
            folder = next is null ? null : new(next);
        }
        else if (folder is { } current)
        {
            // A new physical selection in the same folder is an explicit refresh.
            service.Invalidate(images.Keys.Concat(selection?.Files ?? []));
            current.Record("");
        }
        foreach (var image in images.Values) image.Retire();
        images = selection?.Files.ToDictionary(path => path, path => new ImageMetadataViewModel(path, service, errors),
            StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
        Schedule(immediate: true);
    }

    /// <summary>Returns the shared per-photo model for the current selection.</summary>
    public ImageMetadataViewModel For(string path) => images[path];

    /// <summary>Reconsiders the current index after a naming preference change.</summary>
    public void PreferencesChanged() => Schedule(immediate: true);

    /// <summary>Invalidates a successful write even if its directory is no longer displayed.</summary>
    public void CompanionWritten(string path)
    {
        if (disposed) return;
        service.Invalidate([path]);
        if (Path.GetDirectoryName(path) is { } directory)
            companionChanges?.Invoke(directory, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { XmpSidecarResolver.PathFor(path, false), XmpSidecarResolver.PathFor(path, true) });
        if (folder is { } current &&
            string.Equals(Path.GetDirectoryName(path), current.Path, StringComparison.OrdinalIgnoreCase))
        {
            current.Record(path);
            Schedule(immediate: false);
        }
    }

    /// <summary>Stops watches and invalidates outstanding work.</summary>
    public void Dispose()
    {
        disposed = true;
        Finish(requested, false);
        folder?.Stop();
        pending?.Cancel();
        watcher?.Dispose();
        foreach (var image in images.Values) image.Retire();
    }

    /// <summary>Coalesces filesystem notifications onto the UI context for their original directory.</summary>
    private void PostUpdate(FolderChanges source)
    {
        if (Interlocked.Exchange(ref source.NotificationPosted, 1) == 1) return;
        ui.Post(_ =>
        {
            Interlocked.Exchange(ref source.NotificationPosted, 0);
            if (disposed || !ReferenceEquals(source, folder)) return;
            ReportOriginalChanges(source);
            ReportCompanionChanges(source.Path, source.Capture().Paths);
            Schedule(immediate: false);
        }, null);
    }

    /// <summary>Dispatches only actual source changes, independently of explicit XMP refreshes.</summary>
    private void ReportOriginalChanges(FolderChanges source)
    {
        var changed = source.TakeOriginals();
        if (changed.Count > 0) originalChanges?.Invoke(source.Path, changed.Contains("") ? null : changed);
    }

    /// <summary>Reports XMP notifications before the debounced indexing or metadata reload.</summary>
    private void ReportCompanionChanges(string directory, HashSet<string> changes)
    {
        if (companionChanges is null) return;
        if (changes.Contains("")) companionChanges(directory, null);
        else
        {
            var sidecars = changes.Where(file => Path.GetExtension(file).Equals(".xmp", StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (sidecars.Count > 0) companionChanges(directory, sidecars);
        }
    }

    /// <summary>Starts a bounded, replaceable index pass.</summary>
    private void Schedule(bool immediate)
    {
        if (disposed) return;
        requested++;
        if (!immediate && pending is not null)
        {
            repeat = true;
            return;
        }
        pending?.Cancel();
        pending = null;
        repeat = false;
        if (folder is not { } current) return;
        var request = new CancellationTokenSource();
        pending = request;
        var snapshot = images;
        bool append = preferAppend();
        bool watch = watchChanges && watcher is null;
        IndexFailed = false;
        Indexing = UiTasks.RunAsync(() => RefreshAsync(current, snapshot, append, immediate, watch, request), errors);
    }

    /// <summary>Indexes off the dispatcher and acknowledges only changes applied by the current request.</summary>
    private async Task RefreshAsync(FolderChanges source, Dictionary<string, ImageMetadataViewModel> snapshot, bool append,
        bool immediate, bool watch, CancellationTokenSource request)
    {
        using (request)
        {
            var token = request.Token;
            long covered = requested;
            bool applied = false;
            FileSystemWatcher? created = null;
            try
            {
                if (!immediate) await Task.Delay(180, token);
                await indexLane.WaitAsync(token);
                IReadOnlyDictionary<string, XmpCompanion> index;
                ChangeBatch batch;
                HashSet<string> affected;
                try
                {
                    if (!ReferenceEquals(pending, request)) return;
                    covered = requested;
                    batch = source.Capture();
                    affected = snapshot.Keys.Where(path => Affected(path, batch.Paths)).ToHashSet(StringComparer.Ordinal);
                    service.Invalidate(affected);
                    repeat = false;
                    index = await Task.Run(() =>
                    {
                        if (watch) created = CreateWatcher(source);
                        return XmpSidecarResolver.Index(snapshot.Keys, ListFiles(source.Path, token), append);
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
                // Fence reads started while the filename index was being rebuilt.
                service.Invalidate(affected);
                foreach (var (path, image) in snapshot) image.SetCompanion(index[path], affected.Contains(path));
                source.Acknowledge(batch.Revision);
                applied = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (DirectorySession.IsFileError(ex))
            {
                if (ReferenceEquals(pending, request)) IndexFailed = true;
                ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, "Index des métadonnées XMP");
                System.Diagnostics.Trace.TraceWarning("Index XMP indisponible : {0}", ex.Message);
            }
            finally
            {
                created?.Dispose();
                if (ReferenceEquals(pending, request)) Complete(covered, applied);
            }
        }
    }

    /// <summary>Enumerates the files of a directory while allowing its cancellation.</summary>
    private List<string> ListFiles(string directory, CancellationToken token)
    {
        var files = new List<string>();
        foreach (var file in listFiles?.Invoke(directory, token) ?? Directory.EnumerateFiles(directory))
        {
            token.ThrowIfCancellationRequested();
            files.Add(file);
        }
        return files;
    }

    /// <summary>Ends the current pass, then starts the one requested meanwhile.</summary>
    private void Complete(long covered, bool applied)
    {
        IndexFailed = !applied;
        Finish(covered, applied);
        pending = null;
        if (!repeat) return;
        repeat = false;
        Schedule(immediate: false);
    }

    /// <summary>Matches image paths and both companion conventions, including removed companions.</summary>
    private static bool Affected(string image, HashSet<string> changed) =>
        changed.Contains("") || changed.Contains(image) ||
        changed.Contains(XmpSidecarResolver.PathFor(image, false)) || changed.Contains(XmpSidecarResolver.PathFor(image, true));

    /// <summary>Starts a best-effort filesystem watch owned by one directory generation.</summary>
    private FileSystemWatcher? CreateWatcher(FolderChanges source)
    {
        FileSystemWatcher? created = null;
        try
        {
            created = new FileSystemWatcher(source.Path)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            created.Changed += (_, args) => OnFileChanged(source, args);
            created.Created += (_, args) => OnFileChanged(source, args);
            created.Deleted += (_, args) => OnFileChanged(source, args);
            created.Renamed += (_, args) => OnFileChanged(source, args);
            created.Error += (_, _) =>
            {
                if (source.Record("", original: true)) PostUpdate(source);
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

    /// <summary>Records image and companion changes but ignores unrelated state files.</summary>
    private void OnFileChanged(FolderChanges source, FileSystemEventArgs args)
    {
        bool relevant = IsRelevant(args.FullPath) && source.Record(args.FullPath, IsOriginal(args.FullPath));
        if (args is RenamedEventArgs renamed && IsRelevant(renamed.OldFullPath))
            relevant = source.Record(renamed.OldFullPath, IsOriginal(renamed.OldFullPath)) || relevant;
        if (relevant) PostUpdate(source);
    }

    /// <summary>Recognizes observable files involved in metadata consultation.</summary>
    private static bool IsRelevant(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".xmp", StringComparison.OrdinalIgnoreCase) || IsOriginal(path);
    }

    /// <summary>Identifies image extensions separately from sidecars.</summary>
    private static bool IsOriginal(string path) => ImageCatalog.Formats.ImageSelection.ExtensionsForStateValidation
        .Contains(Path.GetExtension(path).TrimStart('.'), StringComparer.OrdinalIgnoreCase);

    /// <summary>Identifies the changes observed before an index pass began.</summary>
    private sealed record ChangeBatch(long Revision, HashSet<string> Paths);

    /// <summary>Retains bounded, versioned invalidations across failed or superseded passes.</summary>
    private sealed class FolderChanges(string path)
    {
        private readonly Dictionary<string, long> changes = new(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> originals = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private long revision;
        private bool stopped;
        public string Path { get; } = path;
        public int NotificationPosted;

        /// <summary>Records a notification unless the watcher has been retired.</summary>
        public bool Record(string file, bool original = false)
        {
            lock (changes)
            {
                if (stopped) return false;
                if (original)
                {
                    if (file.Length == 0 || originals.Contains("") || originals.Count >= 1024)
                    {
                        originals.Clear();
                        originals.Add("");
                    }
                    else originals.Add(file);
                }
                if (file.Length == 0 || changes.ContainsKey("") || changes.Count >= 1024)
                {
                    changes.Clear();
                    file = "";
                }
                changes[file] = ++revision;
                return true;
            }
        }

        /// <summary>Transfers the source notifications since the last UI dispatch.</summary>
        public HashSet<string> TakeOriginals()
        {
            lock (changes)
            {
                var result = originals;
                originals = new(result.Comparer);
                return result;
            }
        }

        /// <summary>Copies the outstanding paths while retaining their acknowledgement watermark.</summary>
        public ChangeBatch Capture()
        {
            lock (changes) return new(revision, changes.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>Removes only changes observed by the successful pass.</summary>
        public void Acknowledge(long processed)
        {
            lock (changes)
                foreach (var file in changes.Where(pair => pair.Value <= processed).Select(pair => pair.Key).ToArray())
                    changes.Remove(file);
        }

        /// <summary>Detaches this watcher and returns pending changes so old cache entries can be evicted.</summary>
        public HashSet<string> Stop()
        {
            lock (changes)
            {
                stopped = true;
                return changes.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }
    }
}
