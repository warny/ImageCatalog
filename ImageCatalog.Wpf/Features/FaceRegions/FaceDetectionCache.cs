using ImageCatalog.Formats.Metadata;
using System.IO;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.FaceRegions;

/// <summary>Owns the bounded, transient detection results and display toggle on the UI context.</summary>
public sealed class FaceDetectionCache(long capacity = 4L * 1024 * 1024) : ViewModel
{
    private readonly BoundedLruCache<string, Entry> entries = new(capacity);
    /// <summary>Distinguishes restored results from an in-memory detection.</summary>
    private sealed record Entry(PhotoFaceDetection Photo, FaceRegionSource Source, FaceCatalogContext? Catalog)
    {
        public bool DependsOnCompanion => Source is FaceRegionSource.Xmp or FaceRegionSource.CatalogWithXmp;
    }
    private readonly HashSet<string> changedDuringRun = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly HashSet<string> changedCompanions = new(StringComparer.OrdinalIgnoreCase);
    private bool allCompanionsChanged;
    private long generation;
    internal long CompanionVersion { get; private set; }
    private string? runningDirectory;
    public bool IsVisible { get; private set; }
    internal long EstimatedBytes => entries.EstimatedBytes;
    internal FaceCatalogContext? Catalog { get; private set; }
    private FaceCatalogContext? runCatalog;
    private bool runUsesCatalog;
    public event Action? Changed;
    internal event Action<string?>? CatalogInvalidated;

    /// <summary>Invalidates all results reconciled against an old catalog connection.</summary>
    internal void SetCatalog(FaceCatalogContext? context)
    {
        if (Catalog == context) return;
        Catalog = context;
        entries.RemoveWhere((_, item) => item.Catalog is not null || item.Source != FaceRegionSource.Inference);
        CatalogInvalidated?.Invoke(null);
    }

    /// <summary>Invalidates only the path whose current SQLite result was modified.</summary>
    internal void InvalidateCatalogPath(string? path)
    {
        entries.RemoveWhere((candidate, item) => (path is null || SameDirectory(candidate, path)) && (item.Catalog is not null || item.Source != FaceRegionSource.Inference));
        CatalogInvalidated?.Invoke(path);
    }
    internal event Action<string, IReadOnlySet<string>?>? SourcesInvalidated;

    /// <summary>Changes presentation without discarding results or accessing files.</summary>
    public void Toggle()
    {
        SetVisible(!IsVisible);
    }

    /// <summary>Applies the saved display choice without touching detection results.</summary>
    public void SetVisible(bool visible)
    {
        if (IsVisible == visible) return;
        IsVisible = visible;
        Notify(nameof(IsVisible));
        Changed?.Invoke();
    }

    /// <summary>Starts a result generation for one physical directory.</summary>
    internal long Begin(string directory, bool useCatalog = false)
    {
        runningDirectory = directory;
        runCatalog = Catalog;
        runUsesCatalog = useCatalog;
        changedDuringRun.Clear();
        changedCompanions.Clear();
        allCompanionsChanged = false;
        return ++generation;
    }

    /// <summary>Installs the latest detector identity and source version for each successful photo.</summary>
    internal void Publish(long ticket, IReadOnlyList<FaceDetectionOutcome> batch)
    {
        if (ticket != generation || runningDirectory is null) return;
        var eligible = batch.Where(item => !changedDuringRun.Contains(item.Path) &&
            (runCatalog == Catalog || (!runUsesCatalog && item.Detection is { Origin: FaceDetectionOrigin.Inference, XmpDependent: false })) &&
            (item.Detection is not { Origin: FaceDetectionOrigin.Xmp } and not { XmpDependent: true } || (!allCompanionsChanged && !Affected(item.Path, changedCompanions))))
            .ToArray();
        var updated = eligible.Select(item => item.Path).ToHashSet(StringComparer.Ordinal);
        entries.RemoveWhere(updated.Contains);
        foreach (var item in eligible)
            if (item.Detection is { } photo && string.Equals(photo.Path, item.Path, StringComparison.Ordinal))
            {
                var source = photo.Origin == FaceDetectionOrigin.Catalog
                    ? photo.XmpDependent ? FaceRegionSource.CatalogWithXmp : FaceRegionSource.CatalogIndependent
                    : photo.Origin == FaceDetectionOrigin.Xmp ? FaceRegionSource.Xmp : FaceRegionSource.Inference;
                if (source == FaceRegionSource.Inference || runCatalog == Catalog)
                    Add(photo, source, source == FaceRegionSource.Inference && !runUsesCatalog ? null : runCatalog);
            }
        runningDirectory = null;
        changedDuringRun.Clear();
        changedCompanions.Clear();
        allCompanionsChanged = false;
        Changed?.Invoke();
    }

    /// <summary>Returns the latest detector result only for the same path and source version.</summary>
    internal PhotoFaceDetection? Find(string path, SourceStamp stamp, string? detector = null) =>
        entries.TryGet(path, out var item) && item!.Photo.Stamp == stamp && (item.Catalog is null || item.Catalog == Catalog) && (detector is null || item.Photo.Detector == detector)
            ? item.Photo : null;

    /// <summary>Restores a disk result without replacing a current in-memory detection.</summary>
    internal void Restore(PhotoFaceDetection photo)
    {
        Restore(new RestoredFaceRegions(photo, FaceRegionSource.Xmp, Catalog));
    }

    /// <summary>Installs a matching restoration only if a newer result has not already arrived.</summary>
    internal void Restore(RestoredFaceRegions result)
    {
        var photo = result.Detection;
        if (result.Catalog == Catalog && Find(photo.Path, photo.Stamp) is null)
            Add(photo, result.Source, result.Catalog);
    }

    /// <summary>Evicts a disk result when its XMP changes, leaving a live inference result available.</summary>
    internal void InvalidateCompanion(string path)
    {
        if (entries.TryGet(path, out var entry) && entry!.DependsOnCompanion)
            entries.RemoveWhere(candidate => candidate == path);
    }

    /// <summary>Fences pending XMP publications and removes disk-dependent entries as soon as the watcher reports changes.</summary>
    internal void CompanionsChanged(string directory, IReadOnlySet<string>? paths)
    {
        CompanionVersion++;
        if (SameDirectory(runningDirectory, directory) && !allCompanionsChanged)
        {
            if (paths is not null) changedCompanions.UnionWith(paths);
            allCompanionsChanged = paths is null || changedCompanions.Count > 1024;
            if (allCompanionsChanged) changedCompanions.Clear();
        }
        entries.RemoveWhere((path, item) => item.DependsOnCompanion && SameDirectory(Path.GetDirectoryName(path), directory) &&
            (paths is null || Affected(path, paths)));
        Changed?.Invoke();
    }

    /// <summary>Matches both XMP conventions for an original.</summary>
    private static bool Affected(string photo, IReadOnlySet<string> paths) =>
        paths.Contains(XmpSidecarResolver.PathFor(photo, false)) || paths.Contains(XmpSidecarResolver.PathFor(photo, true));

    /// <summary>Inserts a result with an estimate for its strings and geometry.</summary>
    private void Add(PhotoFaceDetection photo, FaceRegionSource source, FaceCatalogContext? context) =>
        entries.Add(photo.Path, new(photo, source, context), 256L + 2L * (photo.Path.Length + photo.Detector.Length) + 256L * photo.Faces.Count);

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
