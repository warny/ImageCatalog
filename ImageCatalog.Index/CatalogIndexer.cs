using System.Security.Cryptography;
using System.Xml;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Formats.Metadata;

namespace ImageCatalog.Index;

/// <summary>Counts per-file work and independent errors in an indexing run.</summary>
public sealed record CatalogIndexResult(int Created, int Updated, int Reused, int Errors, int XmpReads,
    int DirectoryScans, int Inferences, int Portraits, long PortraitBytes);

/// <summary>Indexes companions and detections without holding SQL transactions across filesystem or image processing.</summary>
public sealed class CatalogIndexer(CatalogStore store, StorageRoot root, bool append = false,
    string? detectorIdentity = null, IFaceDetector? detector = null, IFacePortraitBatchExtractor? extractor = null)
{
    private readonly CatalogStore catalog = store;
    private readonly StorageRoot storageRoot = root;
    private readonly Dictionary<string, IReadOnlyDictionary<string, XmpCompanion>> folders = new(StringComparer.Ordinal);
    private readonly XmpSidecarReader reader = new();
    private int xmpReads, directoryScans, inferences, portraits;
    private long portraitBytes;

    /// <summary>Processes the supplied selection independently and reports progress without inferring absence from filters.</summary>
    public async Task<CatalogIndexResult> RunAsync(IReadOnlyList<string> paths, CancellationToken token,
        Action<string>? diagnostic = null, Action<int, int>? progress = null, bool refreshMetadata = false)
    {
        int created = 0, updated = 0, reused = 0, errors = 0, done = 0;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var old = catalog.Find(storageRoot, CatalogStore.RelativePath(storageRoot, path));
                var (id, changed, stamp, companion) = await IndexPhotoAsync(path, token, reread: refreshMetadata).ConfigureAwait(false);
                if (old is null) created++;
                else if (changed) updated++;
                else reused++;
                if (detectorIdentity is not null)
                {
                    var face = await ResolveDetectionAsync(path, id, stamp, companion, token, diagnostic).ConfigureAwait(false);
                    if (face is not null)
                        await PersistDetectionAsync(id, face, token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or Microsoft.Data.Sqlite.SqliteException)
            {
                errors++;
                diagnostic?.Invoke($"{path} : {ex.Message}");
            }
            progress?.Invoke(++done, paths.Count);
        }
        return new(created, updated, reused, errors, xmpReads, directoryScans, inferences, portraits, portraitBytes);
    }

    /// <summary>Imports the actual sidecar after publication, discarding the earlier filename snapshot.</summary>
    public async Task<Guid> SynchronizeAsync(string path, CancellationToken token)
    {
        return (await IndexPhotoAsync(path, token, reread: true, afterPublication: true).ConfigureAwait(false)).Id;
    }

    /// <summary>Returns the sorted confirmed names for an indexed original at its current source version.</summary>
    public IReadOnlyList<string> ConfirmedNames(string path)
    {
        var current = catalog.Find(storageRoot, CatalogStore.RelativePath(storageRoot, path));
        return current is not null && current.Stamp == SourceStamp.Read(path)
            ? catalog.ConfirmedNames(current.PhotographId) : [];
    }

    /// <summary>Records a validated pipeline detection against the previously indexed source.</summary>
    public async Task PersistAnalysisDetectionAsync(PhotoFaceDetection detection, CancellationToken token)
    {
        var current = catalog.Find(storageRoot, CatalogStore.RelativePath(storageRoot, detection.Path));
        if (current is not null)
            await PersistDetectionAsync(current.PhotographId, detection, token).ConfigureAwait(false);
    }

    /// <summary>Returns a cache-first detector for use by the analysis pipeline.</summary>
    public IFaceDetector ForAnalysis(Action<string>? diagnostic = null) => new AnalysisDetector(this, diagnostic);

    /// <summary>Persists occurrences first, then batches only the missing portraits outside SQL transactions.</summary>
    public async Task PersistDetectionAsync(Guid photographId, PhotoFaceDetection detection, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (SourceStamp.Read(detection.Path) != detection.Stamp) throw new IOException("Original modifié avant l’import de la détection.");
        var ids = catalog.ImportDetection(photographId, detection);
        if (extractor is null) return;
        var missing = ids.Where(item => !item.HasPortrait).ToDictionary(item => item.XmpOccurrenceId, StringComparer.Ordinal);
        foreach (var chunk in detection.Occurrences.Where(face => missing.ContainsKey(face.Id)).Chunk(64))
        {
            var images = await extractor.ExtractBatchAsync(detection, chunk, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            catalog.SavePortraits(images.Select(image => (missing[image.OccurrenceId].FaceOccurrenceId, image.Png)).ToArray());
            portraits += images.Count;
            portraitBytes += images.Sum(image => (long)image.Png.Length);
        }
    }

    /// <summary>Checks an indexed source explicitly without treating a disconnected directory as a deletion.</summary>
    public PhotographAvailability ProbeAvailability(string path)
    {
        path = Path.GetFullPath(path);
        var relative = CatalogStore.RelativePath(storageRoot, path);
        var previous = catalog.Find(storageRoot, relative) ?? throw new InvalidOperationException("Photographie non indexée.");
        PhotographAvailability availability;
        try
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var files = Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path)!);
            if (!files.Contains(path, comparer)) availability = PhotographAvailability.Missing;
            else
            {
                _ = SourceStamp.Read(path);
                availability = PhotographAvailability.Available;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            availability = PhotographAvailability.Unavailable;
        }
        if (availability != previous.Availability) catalog.SetAvailability(previous.PhotographId, availability);
        return availability;
    }

    /// <summary>Updates independent original and XMP observations only when necessary.</summary>
    private async Task<(Guid Id, bool Changed, SourceStamp Stamp, XmpCompanion Companion)> IndexPhotoAsync(
        string path, CancellationToken token, bool reread = false, bool afterPublication = false)
    {
        path = Path.GetFullPath(path);
        string relative = CatalogStore.RelativePath(storageRoot, path);
        var previous = catalog.Find(storageRoot, relative);
        SourceStamp stamp;
        try { stamp = SourceStamp.Read(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (previous is { Availability: not PhotographAvailability.Unavailable })
                catalog.SetAvailability(previous.PhotographId, PhotographAvailability.Unavailable);
            throw;
        }

        XmpCompanion companion;
        CatalogMetadataState state;
        SourceStamp? companionStamp = null;
        string? companionPath = null;
        XmpMetadata? metadata = null;
        byte[]? hash = null;
        try
        {
            companion = afterPublication ? ResolvePublished(path, token) : Resolve(path, token);
            state = companion.Ambiguous is not null || companion.Alternative is not null ? CatalogMetadataState.Ambiguous :
                companion.Selected is null ? CatalogMetadataState.Absent : CatalogMetadataState.Valid;
            if (state == CatalogMetadataState.Valid)
            {
                companionPath = CatalogStore.RelativePath(storageRoot, companion.Selected!);
                companionStamp = SourceStamp.Read(companion.Selected!);
            }
            if (!reread && previous is { Availability: PhotographAvailability.Available } && previous.Stamp == stamp &&
                previous.MetadataState == state && previous.XmpPath == companionPath && previous.XmpStamp == companionStamp &&
                state is CatalogMetadataState.Valid or CatalogMetadataState.Absent)
                return (previous.PhotographId, false, stamp, companion);
            if (state == CatalogMetadataState.Valid)
            {
                xmpReads++;
                var bytes = await ReadCompanionAsync(companion.Selected!, token).ConfigureAwait(false);
                metadata = await reader.ReadSnapshotAsync(bytes, Path.GetFileName(path), token).ConfigureAwait(false);
                hash = SHA256.HashData(bytes);
                if (SourceStamp.Read(companion.Selected!) != companionStamp) state = CatalogMetadataState.Changed;
                else if (metadata.Warnings.Count != 0) state = CatalogMetadataState.Invalid;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException)
        {
            companion = new(null, Ambiguous: path);
            state = ex is XmlException or InvalidDataException ? CatalogMetadataState.Invalid : CatalogMetadataState.Inaccessible;
        }

        string? capture = null;
        int? orientation = null;
        if (previous?.Stamp != stamp)
        {
            try
            {
                using (var stream = File.OpenRead(path)) orientation = PhotoOrientation.Read(stream, Path.GetExtension(path));
                var exif = await new ImageFileFactory(new XmpSidecarWriter()).Open(path).ReadExifAsync(token).ConfigureAwait(false);
                if (DateTime.TryParseExact(exif.DateTimeOriginal, "yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var date))
                    capture = date.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ImageMagick.MagickException) { }
        }
        token.ThrowIfCancellationRequested();
        if (SourceStamp.Read(path) != stamp) throw new IOException("Original modifié pendant son indexation.");
        byte[]? preservedDetection = null;
        if (state == CatalogMetadataState.Valid && previous?.CurrentDetectionId is not null &&
            catalog.CurrentXmpVersion(previous.PhotographId) is { } known)
        {
            try
            {
                Interlocked.Increment(ref xmpReads);
                var detected = await XmpFaceCache.ReadResolvedAsync(path, companion.Selected!, stamp, known.Identity, token)
                    .ConfigureAwait(false);
                if (detected is not null && CatalogStore.DetectionKey(detected).AsSpan().SequenceEqual(known.Version))
                    preservedDetection = known.Version;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        if (state == CatalogMetadataState.Valid)
        {
            try
            {
                if (SourceStamp.Read(companion.Selected!) != companionStamp) state = CatalogMetadataState.Changed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { state = CatalogMetadataState.Inaccessible; }
        }
        var title = metadata?.Languages?.GetValueOrDefault("Title");
        var description = metadata?.Languages?.GetValueOrDefault("Description");
        var update = new PhotographUpdate(stamp, state, companionPath, companionStamp, hash,
            metadata?.Fields.GetValueOrDefault("Title"), metadata?.Fields.GetValueOrDefault("Description"),
            title?.DefaultValue, description?.DefaultValue, title?.Language, description?.Language,
            metadata?.Keywords ?? [], capture, orientation, preservedDetection);
        var id = catalog.SavePhotograph(storageRoot, relative, update);
        if (state is CatalogMetadataState.Invalid or CatalogMetadataState.Changed or CatalogMetadataState.Inaccessible or CatalogMetadataState.Ambiguous)
            throw new InvalidDataException($"Compagnon XMP : {state}. Dernières métadonnées valides conservées.");
        return (id, true, stamp, companion);
    }

    /// <summary>Resolves all companions and filename claims in a directory once per indexing pass.</summary>
    private XmpCompanion Resolve(string path, CancellationToken token)
    {
        var folder = Path.GetDirectoryName(path)!;
        lock (folders)
        {
            if (!folders.TryGetValue(folder, out var index))
            {
                var files = Directory.EnumerateFiles(folder).Select(file =>
                {
                    token.ThrowIfCancellationRequested();
                    return file;
                }).ToArray();
                var originals = files.Where(file => ImageSelection.ExtensionsForStateValidation
                    .Contains(Path.GetExtension(file).TrimStart('.'), StringComparer.OrdinalIgnoreCase));
                index = XmpSidecarResolver.Index(originals, files, append);
                folders.Add(folder, index);
                directoryScans++;
            }
            return index.GetValueOrDefault(path) ?? new(null, Ambiguous: path);
        }
    }

    /// <summary>Revalidates only filesystem names that can claim the companion just published.</summary>
    private static XmpCompanion ResolvePublished(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string stem = Path.GetFileNameWithoutExtension(path);
        string folder = Path.GetDirectoryName(path)!;
        var files = Directory.GetFiles(folder, stem.IndexOfAny(['*', '?']) >= 0 ? "*" : stem + ".*",
            new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = false, AttributesToSkip = 0 });
        var originals = files.Where(file => ImageSelection.ExtensionsForStateValidation
            .Contains(Path.GetExtension(file).TrimStart('.'), StringComparer.OrdinalIgnoreCase)).Append(path).Distinct(StringComparer.Ordinal);
        return XmpSidecarResolver.Index(originals, files, preferAppend: false)[path];
    }

    /// <summary>Reads one bounded XMP snapshot for both parsing and hashing.</summary>
    private static async Task<byte[]> ReadCompanionAsync(string path, CancellationToken token)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Lien interdit pour le compagnon XMP.");
        await using var stream = File.OpenRead(path);
        if (stream.Length > XmpSidecarReader.MaximumCharacters * 4L)
            throw new InvalidDataException("Le fichier XMP dépasse la taille maximale.");
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (stream.ReadByte() != -1) throw new IOException("Compagnon modifié pendant la lecture.");
        return bytes;
    }

    /// <summary>Revalidates the XMP before reusing a dependent detection and falls back to local history or inference.</summary>
    private async Task<PhotoFaceDetection?> ResolveDetectionAsync(string path, Guid photographId, SourceStamp stamp,
        XmpCompanion companion, CancellationToken token, Action<string>? diagnostic)
    {
        if (companion is { Selected: { } selected, Ambiguous: null, Alternative: null })
        {
            try
            {
                Interlocked.Increment(ref xmpReads);
                var fromXmp = await XmpFaceCache.ReadResolvedAsync(path, selected, stamp, detectorIdentity!, token).ConfigureAwait(false);
                if (fromXmp is not null) return fromXmp;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                diagnostic?.Invoke($"{path} : {ex.Message}");
            }
        }
        catalog.ClearDependentDetection(photographId);
        var local = catalog.FindLocalDetection(photographId, path, stamp, detectorIdentity!);
        if (local is not null) return local;
        if (detector is null) return null;
        Interlocked.Increment(ref inferences);
        return await detector.DetectAsync(path, token).ConfigureAwait(false);
    }

    /// <summary>Adapts catalog reconciliation to the existing face pipeline.</summary>
    private sealed class AnalysisDetector(CatalogIndexer owner, Action<string>? diagnostic) : IFaceDetector
    {
        /// <inheritdoc />
        public async Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token)
        {
            var stamp = SourceStamp.Read(path);
            var id = owner.catalog.Find(owner.storageRoot, CatalogStore.RelativePath(owner.storageRoot, path))?.PhotographId
                ?? throw new InvalidDataException("Photographie non indexée avant détection.");
            return await owner.ResolveDetectionAsync(path, id, stamp, owner.Resolve(path, token), token, diagnostic).ConfigureAwait(false)
                ?? throw new InvalidDataException("Détection compatible absente.");
        }
    }
}
