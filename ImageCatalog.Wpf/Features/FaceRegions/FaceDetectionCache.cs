using System.IO;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.FaceRegions;

/// <summary>Owns the bounded, transient detection results and display toggle on the UI context.</summary>
public sealed class FaceDetectionCache(long capacity = 4L * 1024 * 1024) : ViewModel
{
    private readonly BoundedLruCache<string, Entry> entries = new(capacity);
    /// <summary>Distinguishes restored results from an in-memory detection.</summary>
    private sealed record Entry(PhotoFaceDetection Photo, bool Persisted);
    private readonly HashSet<string> changedDuringRun = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private long generation;
    private string? runningDirectory;
    public bool IsVisible { get; private set; }
    public event Action? Changed;
    internal event Action<string, IReadOnlySet<string>?>? SourcesInvalidated;

    /// <summary>Changes presentation without discarding results or accessing files.</summary>
    public void Toggle()
    {
        IsVisible = !IsVisible;
        Notify(nameof(IsVisible));
        Changed?.Invoke();
    }

    /// <summary>Starts a result generation for one physical directory.</summary>
    internal long Begin(string directory)
    {
        runningDirectory = directory;
        changedDuringRun.Clear();
        return ++generation;
    }

    /// <summary>Installs the latest detector identity and source version for each successful photo.</summary>
    internal void Publish(long ticket, IReadOnlyList<FaceDetectionOutcome> batch)
    {
        if (ticket != generation || runningDirectory is null) return;
        var updated = batch.Select(item => item.Path).ToHashSet(StringComparer.Ordinal);
        entries.RemoveWhere(updated.Contains);
        foreach (var item in batch)
        {
            if (item.Detection is not { } photo || !string.Equals(photo.Path, item.Path, StringComparison.Ordinal) ||
                changedDuringRun.Contains(photo.Path)) continue;
            Add(photo, persisted: photo.Origin == FaceDetectionOrigin.Xmp);
        }
        runningDirectory = null;
        changedDuringRun.Clear();
        Changed?.Invoke();
    }

    /// <summary>Returns the latest detector result only for the same path and source version.</summary>
    internal PhotoFaceDetection? Find(string path, SourceStamp stamp, string? detector = null) =>
        entries.TryGet(path, out var item) && item!.Photo.Stamp == stamp && (detector is null || item.Photo.Detector == detector)
            ? item.Photo : null;

    /// <summary>Restores a disk result without replacing a current in-memory detection.</summary>
    internal void Restore(PhotoFaceDetection photo)
    {
        if (Find(photo.Path, photo.Stamp) is null) Add(photo, persisted: true);
    }

    /// <summary>Evicts a disk result when its XMP changes, leaving a live inference result available.</summary>
    internal void InvalidateCompanion(string path)
    {
        if (entries.TryGet(path, out var entry) && entry!.Persisted)
            entries.RemoveWhere(candidate => candidate == path);
    }

    /// <summary>Inserts a result with an estimate for its strings and geometry.</summary>
    private void Add(PhotoFaceDetection photo, bool persisted) =>
        entries.Add(photo.Path, new(photo, persisted), 256L + 2L * (photo.Path.Length + photo.Detector.Length) + 256L * photo.Faces.Count);

    /// <summary>Expels reported originals, or the whole folder when its identity is uncertain.</summary>
    internal void Invalidate(string directory, IReadOnlySet<string>? paths = null)
    {
        if (SameDirectory(runningDirectory, directory))
        {
            if (paths is not null) changedDuringRun.UnionWith(paths);
            if (paths is null || changedDuringRun.Count > 1024)
            {
                generation++;
                runningDirectory = null;
                changedDuringRun.Clear();
            }
        }
        entries.RemoveWhere(path => SameDirectory(Path.GetDirectoryName(path), directory) &&
            (paths is null || paths.Contains(path)));
        Changed?.Invoke();
    }

    /// <summary>Invalidates both detection results and associated thumbnails after a filesystem notification.</summary>
    internal void InvalidateSources(string directory, IReadOnlySet<string>? paths)
    {
        Invalidate(directory, paths);
        SourcesInvalidated?.Invoke(directory, paths);
    }

    /// <summary>Compares physical directory keys using host path semantics.</summary>
    private static bool SameDirectory(string? left, string right) =>
        string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
