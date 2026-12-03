using System.IO;
using ImageCatalog.Core;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Wpf.Features.ImageGallery;

namespace ImageCatalog.Wpf.Features.ImageMetadata;

/// <summary>Loads consultation metadata for an image and a resolved companion.</summary>
public interface IImageMetadataService
{
    /// <summary>Returns metadata for the current file stamps.</summary>
    Task<ConsultedMetadata> LoadAsync(string path, XmpCompanion companion, CancellationToken token);
}

/// <summary>Deduplicates reads per path and limits IO and retained metadata.</summary>
public sealed class ImageMetadataService(
    Func<string, XmpCompanion, CancellationToken, Task<ConsultedMetadata>>? read = null,
    long capacity = 4 * 1024 * 1024) : IImageMetadataService
{
    private readonly SemaphoreSlim readers = new(2);
    private readonly SemaphoreSlim[] lanes = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly ThumbnailCache<MetadataCacheKey, ConsultedMetadata> cache = new(capacity);
    private readonly Func<string, XmpCompanion, CancellationToken, Task<ConsultedMetadata>> reader =
        read ?? new ImageMetadataReader().ReadAsync;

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

    /// <summary>Rechecks timestamps after reading and only caches stable, warning-free results.</summary>
    private async Task<ConsultedMetadata> ReadStableAsync(string path, XmpCompanion companion, CancellationToken token)
    {
        var key = Key(path, companion);
        if (key is { } known && cache.TryGet(known, out var cached)) return cached!;
        var result = await reader(path, companion, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (key is { } stable && stable == Key(path, companion) && result.Warnings.Count == 0)
        {
            long cost = 384L + path.Length * 2L + result.Fields.Sum(field =>
                96L + 2L * (field.Key.Length + field.Value.Length + (field.XmpAlternative?.Length ?? 0)));
            cache.Add(stable, result, cost);
        }
        return result;
    }

    /// <summary>Reads the image and selected sidecar stamps without caching intermittent IO failures.</summary>
    private static MetadataCacheKey? Key(string path, XmpCompanion companion)
    {
        try
        {
            return new(path, SourceStamp.Read(path), companion,
                companion.Selected is { } sidecar ? SourceStamp.Read(sidecar) : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>Identifies a stable pair of source and companion files, including companion absence.</summary>
    private sealed record MetadataCacheKey(string Path, SourceStamp Image, XmpCompanion Companion, SourceStamp? Xmp);
}
