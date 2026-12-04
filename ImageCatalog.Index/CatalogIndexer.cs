using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Xml;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Formats.Metadata;

namespace ImageCatalog.Index;

/// <summary>Counts per-file work and independent errors in an indexing run.</summary>
public sealed record CatalogIndexResult(int Created, int Updated, int Reused, int Errors, int XmpReads,
    int DirectoryScans, int Inferences, int Portraits, long PortraitBytes, int HeaderOpens);

/// <summary>Indexes companions and detections without holding SQL transactions across filesystem or image processing.</summary>
public sealed class CatalogIndexer(CatalogStore store, StorageRoot root, bool append = false,
    string? detectorIdentity = null, IFaceDetector? detector = null, IFacePortraitBatchExtractor? extractor = null)
{
    private readonly CatalogStore catalog = store;
    private readonly StorageRoot storageRoot = root;
    private readonly Dictionary<string, IReadOnlyDictionary<string, XmpCompanion>> folders = new(StringComparer.Ordinal);
    private readonly XmpSidecarReader reader = new();
    private IReadOnlyList<StorageRoot>? roots;
    private readonly ConcurrentDictionary<string, long> detectionObservations = new(StringComparer.Ordinal);
    private int xmpReads, directoryScans, inferences, portraits, headerOpens;
    private long portraitBytes;

    /// <summary>Processes the supplied selection independently and reports progress without inferring absence from filters.</summary>
    public async Task<CatalogIndexResult> RunAsync(IReadOnlyList<string> paths, CancellationToken token,
        Action<string>? diagnostic = null, Action<int, int>? progress = null, bool refreshMetadata = false)
    {
        lock (folders) folders.Clear();
        roots = catalog.Roots();
        xmpReads = directoryScans = inferences = portraits = headerOpens = 0;
        portraitBytes = 0;
        var available = new HashSet<StorageRoot>();
        int created = 0, updated = 0, reused = 0, errors = 0, done = 0;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var (root, old) = FindSource(path);
                var (id, changed, stamp, companion) = await IndexPhotoAsync(path, root, old, token, reread: refreshMetadata).ConfigureAwait(false);
                available.Add(root);
                if (old is null) created++;
                else if (changed) updated++;
                else reused++;
                if (detectorIdentity is not null)
                {
                    string relative = CatalogStore.RelativePath(root, path);
                    var current = changed ? catalog.Find(root, relative) : old;
                    if (current is null || current.PhotographId != id || current.Stamp != stamp)
                        throw new IOException("Photographie modifiée avant la détection.");
                    var face = await ResolveDetectionAsync(path, current, stamp, companion, token, diagnostic,
                        useIndexedXmp: !refreshMetadata && !changed).ConfigureAwait(false);
                    if (face is not null)
                        await PersistDetectionAsync(id, face, token, current.Revision).ConfigureAwait(false);
                    else if (current.CurrentDetectionId is not null)
                        catalog.ClearDependentDetection(id, current.Revision, includeIndependent: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or Microsoft.Data.Sqlite.SqliteException)
            {
                errors++;
                diagnostic?.Invoke($"{path} : {ex.Message}");
            }
            progress?.Invoke(++done, paths.Count);
        }
        foreach (var root in available) catalog.RecordRootAccess(root);
        return new(created, updated, reused, errors, xmpReads, directoryScans, inferences, portraits, portraitBytes, headerOpens);
    }

    /// <summary>Imports the actual sidecar after publication, discarding the earlier filename snapshot.</summary>
    public async Task<Guid> SynchronizeAsync(string path, CancellationToken token)
    {
        var (root, previous) = FindSource(path);
        try { return (await IndexPhotoAsync(path, root, previous, token, reread: true, afterPublication: true).ConfigureAwait(false)).Id; }
        finally { lock (folders) folders.Remove(Path.GetDirectoryName(Path.GetFullPath(path))!); }
    }

    /// <summary>Captures confirmed names and their stable dependencies for the indexed source version.</summary>
    public ConfirmedPhotographContext? ConfirmedContext(string path)
    {
        var (_, current) = FindSource(path);
        if (current is null) return null;
        var stamp = SourceStamp.Read(path);
        if (current.Stamp != stamp) throw new IOException($"Original modifié depuis l’indexation : {path}");
        var references = catalog.ConfirmedNameDependencies(current.PhotographId);
        if (SourceStamp.Read(path) != stamp) throw new IOException($"Original modifié pendant la capture des noms : {path}");
        var names = references.Select(item => item.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        string? key = names.Length == 0 ? null : Convert.ToHexString(SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(references.Select(item => new
            { item.PersonAssociationId, item.PersonNameId, item.Name }))));
        return new(stamp, names, key);
    }

    /// <summary>Records a validated pipeline detection against the previously indexed source.</summary>
    public async Task PersistAnalysisDetectionAsync(PhotoFaceDetection detection, CancellationToken token)
    {
        var (_, current) = FindSource(detection.Path);
        if (current is not null)
        {
            long expected = detectionObservations.TryRemove(detection.Path, out var observed) ? observed : current.Revision;
            await PersistDetectionAsync(current.PhotographId, detection, token, expected).ConfigureAwait(false);
        }
    }

    /// <summary>Returns a cache-first detector for use by the analysis pipeline.</summary>
    public IFaceDetector ForAnalysis(Action<string>? diagnostic = null, IFaceDetector? force = null) =>
        new AnalysisDetector(this, diagnostic, force);

    /// <summary>Persists occurrences first, then batches only the missing portraits outside SQL transactions.</summary>
    public Task PersistDetectionAsync(Guid photographId, PhotoFaceDetection detection, CancellationToken token) =>
        PersistDetectionAsync(photographId, detection, token, catalog.ReadRevision(photographId));

    /// <summary>Persists occurrences only if the observation still targets the same photograph revision.</summary>
    private async Task PersistDetectionAsync(Guid photographId, PhotoFaceDetection detection, CancellationToken token, long revision)
    {
        token.ThrowIfCancellationRequested();
        if (SourceStamp.Read(detection.Path) != detection.Stamp) throw new IOException("Original modifié avant l’import de la détection.");
        var ids = catalog.ImportDetection(photographId, detection, revision);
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
        var (_, found) = FindSource(path);
        var previous = found ?? throw new InvalidOperationException("Photographie non indexée.");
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
        if (availability != previous.Availability) catalog.SetAvailability(previous.PhotographId, availability, previous.Revision);
        return availability;
    }

    /// <summary>Updates independent original and XMP observations only when necessary.</summary>
    private async Task<(Guid Id, bool Changed, SourceStamp Stamp, XmpCompanion Companion)> IndexPhotoAsync(
        string path, StorageRoot root, IndexedSource? previous, CancellationToken token, bool reread = false, bool afterPublication = false)
    {
        path = Path.GetFullPath(path);
        string relative = CatalogStore.RelativePath(root, path);
        SourceStamp stamp;
        try { stamp = SourceStamp.Read(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (previous is { Availability: not PhotographAvailability.Unavailable })
                catalog.SetAvailability(previous.PhotographId, PhotographAvailability.Unavailable, previous.Revision);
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
                companionPath = CatalogStore.RelativePath(root, companion.Selected!);
                if (File.GetAttributes(companion.Selected!).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Lien interdit pour le compagnon XMP.");
                companionStamp = SourceStamp.Read(companion.Selected!);
            }
            if (!reread && previous is { Availability: PhotographAvailability.Available } && previous.Stamp == stamp &&
                previous.MetadataState == state && previous.XmpPath == companionPath && previous.XmpStamp == companionStamp &&
                previous.TechnicalState == 1 && state is CatalogMetadataState.Valid or CatalogMetadataState.Absent)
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

        PhotoTechnicalMetadata? technical = null;
        int technicalState = 0;
        if (previous?.Stamp != stamp || previous.TechnicalState != 1)
        {
            try { headerOpens++; technical = PhotoTechnicalMetadata.Read(path); technicalState = 1; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ImageMagick.MagickException)
            { technicalState = 2; }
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
            metadata?.Keywords ?? [], technical?.CaptureDate, technical?.Orientation, preservedDetection,
            technical?.Width, technical?.Height, technicalState);
        var id = catalog.SavePhotograph(root, relative, previous, update);
        if (state is CatalogMetadataState.Invalid or CatalogMetadataState.Changed or CatalogMetadataState.Inaccessible or CatalogMetadataState.Ambiguous)
            throw new InvalidDataException($"Compagnon XMP : {state}. Dernières métadonnées valides conservées.");
        return (id, true, stamp, companion);
    }

    /// <summary>Uses the deepest registered candidate for new paths and keeps existing ownership in overlaps.</summary>
    private (StorageRoot Root, IndexedSource? Existing) FindSource(string path)
    {
        path = Path.GetFullPath(path);
        var candidates = (roots ??= catalog.Roots()).Where(item => CatalogStore.ContainsPath(item.RootPath, path)).ToArray();
        foreach (var candidate in candidates)
            if (catalog.Find(candidate, CatalogStore.RelativePath(candidate, path)) is { } existing)
                return (candidate, existing);
        var chosen = candidates.FirstOrDefault() ?? storageRoot;
        return (chosen, null);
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
    private XmpCompanion ResolvePublished(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string stem = Path.GetFileNameWithoutExtension(path);
        string folder = Path.GetDirectoryName(path)!;
        var files = Directory.GetFiles(folder, stem.IndexOfAny(['*', '?']) >= 0 ? "*" : stem + ".*",
            new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = false, AttributesToSkip = 0 });
        var originals = files.Where(file => ImageSelection.ExtensionsForStateValidation
            .Contains(Path.GetExtension(file).TrimStart('.'), StringComparer.OrdinalIgnoreCase)).Append(path).Distinct(StringComparer.Ordinal);
        return XmpSidecarResolver.Index(originals, files, preferAppend: append)[path];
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
    private async Task<PhotoFaceDetection?> ResolveDetectionAsync(string path, IndexedSource current, SourceStamp stamp,
        XmpCompanion companion, CancellationToken token, Action<string>? diagnostic, bool useIndexedXmp = false)
    {
        if (companion is { Selected: { } selected, Ambiguous: null, Alternative: null })
        {
            try
            {
                if (useIndexedXmp && current.DependsOnXmp && current.XmpStamp == SourceStamp.Read(selected) &&
                    catalog.FindLocalDetection(current.PhotographId, path, stamp, detectorIdentity!, permitDependent: true) is { } cached)
                    return cached with { Origin = FaceDetectionOrigin.Xmp };
                Interlocked.Increment(ref xmpReads);
                var fromXmp = await XmpFaceCache.ReadResolvedAsync(path, selected, stamp, detectorIdentity!, token).ConfigureAwait(false);
                if (fromXmp is not null) return fromXmp;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                diagnostic?.Invoke($"{path} : {ex.Message}");
            }
        }
        var local = catalog.FindLocalDetection(current.PhotographId, path, stamp, detectorIdentity!);
        if (local is not null) return local;
        if (detector is null) return null;
        Interlocked.Increment(ref inferences);
        return await detector.DetectAsync(path, token).ConfigureAwait(false);
    }

    /// <summary>Adapts catalog reconciliation to the existing face pipeline.</summary>
    private sealed class AnalysisDetector(CatalogIndexer owner, Action<string>? diagnostic, IFaceDetector? force) : IFaceDetector
    {
        /// <inheritdoc />
        public async Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token)
        {
            var stamp = SourceStamp.Read(path);
            var (_, current) = owner.FindSource(path);
            if (current is null || current.Stamp != stamp) throw new InvalidDataException("Photographie non indexée ou modifiée avant détection.");
            owner.detectionObservations[path] = current.Revision;
            if (force is not null) return await force.DetectAsync(path, token).ConfigureAwait(false);
            return await owner.ResolveDetectionAsync(path, current, stamp, owner.Resolve(path, token), token, diagnostic).ConfigureAwait(false)
                ?? throw new InvalidDataException("Détection compatible absente.");
        }
    }
}
