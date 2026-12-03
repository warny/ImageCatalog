using System.IO;
using ImageCatalog.Core;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.ImageMetadata;

/// <summary>Loads consultation metadata for an image and a resolved companion.</summary>
public interface IImageMetadataService
{
    /// <summary>Returns metadata for the current file stamps.</summary>
    Task<ConsultedMetadata> LoadAsync(string path, XmpCompanion companion, CancellationToken token);

    /// <summary>Invalidates all cached versions of the affected images, even if their stamps did not change.</summary>
    void Invalidate(IEnumerable<string> imagePaths);
}

/// <summary>Deduplicates reads per path and limits IO and retained metadata.</summary>
public sealed class ImageMetadataService(
    Func<string, XmpCompanion, CancellationToken, Task<ConsultedMetadata>>? read = null,
    long capacity = 4 * 1024 * 1024) : IImageMetadataService
{
    private readonly SemaphoreSlim readers = new(2);
    private readonly SemaphoreSlim[] lanes = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly object gate = new();
    private readonly HashSet<ActiveRead> active = [];
    private readonly BoundedLruCache<MetadataCacheKey, ConsultedMetadata> cache = new(capacity);
    private readonly Func<string, XmpCompanion, CancellationToken, Task<ConsultedMetadata>> reader =
        read ?? new ImageMetadataReader().ReadAsync;

    /// <inheritdoc />
    public void Invalidate(IEnumerable<string> imagePaths)
    {
        var paths = imagePaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0) return;
        lock (gate)
        {
            cache.RemoveWhere(key => paths.Contains(key.Path));
            foreach (var request in active)
                if (paths.Contains(request.Path)) request.Generation++;
        }
    }

    /// <inheritdoc />
    public async Task<ConsultedMetadata> LoadAsync(string path, XmpCompanion companion, CancellationToken token)
    {
        var lane = lanes[(int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(path) % lanes.Length)];
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await readers.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await Task.Run(() => ReadStableAsync(path, companion, token), token).ConfigureAwait(false);
            }
            finally { readers.Release(); }
        }
        finally { lane.Release(); }
    }

    /// <summary>Retries once after a detected change and never stores or publishes a known obsolete field.</summary>
    private async Task<ConsultedMetadata> ReadStableAsync(string path, XmpCompanion companion, CancellationToken token)
    {
        var request = new ActiveRead(path);
        lock (gate) active.Add(request);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                long generation;
                lock (gate) generation = request.Generation;
                var before = Key(path, companion);
                token.ThrowIfCancellationRequested();
                lock (gate)
                {
                    if (generation == request.Generation && before.CanCache && cache.TryGet(before, out var cached))
                        return cached!;
                }

                var result = await reader(path, companion, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var after = Key(path, companion);
                token.ThrowIfCancellationRequested();
                lock (gate)
                {
                    bool current = generation == request.Generation;
                    if (current && before == after)
                    {
                        if (!before.CanCache)
                            return KeepVerified(result, before.Image is not null, before.Xmp is not null,
                                "Certaines empreintes de fichier n’ont pas pu être vérifiées.");
                        if (result.Warnings.Count == 0 || result.WarningsAreStable) cache.Add(before, result, EstimateCost(path, result));
                        return result;
                    }
                    if (attempt > 0)
                    {
                        bool imageStable = current && before.Image is not null && before.Image == after.Image;
                        bool xmpStable = current && before.Xmp is not null && before.Xmp == after.Xmp;
                        return KeepVerified(result, imageStable, xmpStable, "Métadonnées en cours de modification.");
                    }
                }
            }
        }
        finally
        {
            lock (gate) active.Remove(request);
        }
    }

    /// <summary>Keeps independent fields proved stable, including a known alternative if its preferred source changed.</summary>
    private static ConsultedMetadata KeepVerified(ConsultedMetadata result, bool imageStable, bool xmpStable, string warning)
    {
        List<MetadataField> fields = [];
        foreach (var field in result.Fields)
        {
            if (field.Source == MetadataSource.SidecarXmp)
            {
                if (xmpStable) fields.Add(field);
            }
            else if (imageStable)
            {
                fields.Add(xmpStable ? field : field with { XmpAlternative = null });
            }
            else if (xmpStable && field.XmpAlternative is { } alternative)
            {
                fields.Add(new(field.Key, alternative, MetadataSource.SidecarXmp));
            }
        }
        return new(fields, [.. result.Warnings, warning]);
    }

    /// <summary>Estimates the retained cost of one result for the bounded cache.</summary>
    private static long EstimateCost(string path, ConsultedMetadata result) =>
        384L + path.Length * 2L + result.Fields.Sum(field =>
            96L + 2L * (field.Key.Length + field.Value.Length + (field.XmpAlternative?.Length ?? 0) +
                (field.Language?.Language.Length ?? 0) + (field.Language?.DefaultValue?.Length ?? 0))) +
        result.Warnings.Sum(warning => 32L + 2L * warning.Length);

    /// <summary>Samples the two independent stamps, keeping access failures local to the affected source.</summary>
    private static MetadataCacheKey Key(string path, XmpCompanion companion) =>
        new(path, Stamp(path), companion, companion.Selected is { } sidecar ? Stamp(sidecar) : null);

    /// <summary>Reads an observable size and write time, or reports an unverifiable source.</summary>
    private static SourceStamp? Stamp(string path)
    {
        try { return SourceStamp.Read(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>Identifies a pair of source and companion files, including companion absence.</summary>
    private sealed record MetadataCacheKey(string Path, SourceStamp? Image, XmpCompanion Companion, SourceStamp? Xmp)
    {
        public bool CanCache => Image is not null && (Companion.Selected is null || Xmp is not null);
    }

    /// <summary>Tracks invalidations only for an active reader, without retaining versions for every photo.</summary>
    private sealed class ActiveRead(string path)
    {
        public string Path { get; } = path;
        public long Generation { get; set; }
    }
}
