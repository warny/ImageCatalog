using System.Runtime.CompilerServices;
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
    private readonly ConditionalWeakTable<PhotoFaceDetection, DeferredDetection> detectionObservations = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Epoch, HashSet<Guid> Faces)> exportProofs = new();
    private int xmpReads, directoryScans, inferences, portraits, headerOpens;
    private long portraitBytes;

    /// <summary>One bounded XMP observation, optionally backed by a previously indexed companion hash.</summary>
    private sealed record CompanionSnapshot(XmpCompanion Selection, SourceStamp? Stamp, byte[]? Hash, byte[]? Bytes)
    {
        public CompanionSnapshot WithoutBytes() => this with { Bytes = null };
    }

    /// <summary>Retains the identity and lightweight companion evidence across the analysis publication boundary.</summary>
    private sealed record DeferredDetection(CatalogDetectionObservation Observation, CompanionSnapshot? Companion, byte[]? ReplacedXmpVersion = null);

    // Used by deterministic integration tests to interleave a companion edit with publication.
    internal Action? BeforeDetectionResolution { get; set; }

    /// <summary>Processes the supplied selection independently and reports progress without inferring absence from filters.</summary>
    public async Task<CatalogIndexResult> RunAsync(IReadOnlyList<string> paths, CancellationToken token,
        Action<string>? diagnostic = null, Action<int, int>? progress = null, bool refreshMetadata = false, Action<Guid>? indexed = null)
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
                    var observed = Observe(root, relative, current);
                    BeforeDetectionResolution?.Invoke();
                    var (face, verified) = await ResolveDetectionAsync(path, current, companion, token, diagnostic,
                        useIndexedXmp: !refreshMetadata && !changed).ConfigureAwait(false);
                    if (face is not null)
                        await PersistObservedDetectionAsync(observed, face, verified, token).ConfigureAwait(false);
                    else if (current.CurrentDetectionId is not null)
                    {
                        catalog.ClearDependentDetection(id, current.Revision, includeIndependent: true);
                        catalog.NotifyFaceRegionsChanged(path);
                    }
                }
                indexed?.Invoke(id);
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

    /// <summary>Compares the verified companion digest with the last indexed bytes without reopening the original.</summary>
    public bool RequiresSynchronization(string path, string contentHash)
    {
        var (_, previous) = FindSource(path);
        return previous?.XmpHash == null || Convert.ToHexString(previous.XmpHash) != contentHash ||
            previous.Stamp != SourceStamp.Read(path);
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
        path = Path.GetFullPath(path);
        var context = catalog.ReadConfirmedContext(path);
        if (context is not null && SourceStamp.Read(path) != context.SourceStamp)
            throw new IOException($"Original modifié depuis l’indexation : {path}");
        return context;
    }

    /// <summary>Checks R6a authority without implicitly exporting private identifiers, including in simulation.</summary>
    public void CheckSemanticProjection(ReferenceInput input) => InspectSemanticProjection(input, true, out _, out _);

    /// <summary>Upgrades missing catalog references before inference, retaining valid previously exported automatic links.</summary>
    public async Task<bool> PrepareSemanticProjectionAsync(ReferenceInput input, CancellationToken token)
    {
        if (InspectSemanticProjection(input, false, out var projection, out var retained)) return false;
        var result = await catalog.SyncPeopleCoreAsync([projection!.Photo],
            new(PublicIds: true, Append: append, Identifiers: input.Exported.Any(e => e.Association.HasValue)),
            null, null, token, retained, projection.GroupingEpoch);
        token.ThrowIfCancellationRequested();
        if (result.ExitCode != 0)
            throw new InvalidDataException($"Synchronisation des personnes impossible pour {input.Path}. {string.Join(" ", result.Diagnostics)}");
        if (result.Published > 0) await SynchronizeAsync(input.Path, token);
        // Even an unchanged export must be recaptured and validated after an observed mismatch.
        return true;
    }

    /// <summary>Revalidates already disclosed automatic links using recorded evidence without inference or grouping.</summary>
    internal HashSet<Guid> VerifiedEditorLinks(ReferenceInput input)
    {
        InspectSemanticProjection(input, false, out _, out var retained);
        return retained;
    }

    /// <summary>Allows repair of missing confirmed references only during preparation.</summary>
    private bool InspectSemanticProjection(ReferenceInput input, bool requireComplete, out PeopleProjection? projection, out HashSet<Guid> retained)
    {
        projection = null;
        retained = [];
        var (location, source) = FindSource(input.Path);
        bool owned = input.Exported.Length > 0 && input.PublicationOwner ==
            Convert.ToHexString(SHA256.HashData(catalog.CatalogId.ToByteArray()));
        InvalidDataException Stale() => new($"Association exportée devenue incompatible dans {input.Path}. Synchroniser les personnes avant de relancer l’analyse.");
        if (source == null)
        {
            if (owned) throw Stale();
            return true;
        }
        var current = catalog.ProjectPeople(new(source.PhotographId, location, input.Path), null)
            ?? throw new IOException("Projection SQLite indisponible.");
        projection = current;
        if (input.Stamp != current.Stamp) throw new IOException($"Original modifié depuis l’indexation : {input.Path}");
        if (owned)
        {
            var links = current.Links.Where(l => !l.Unknown && !l.Absorbed && !l.Ignored && !l.Conflict &&
                (l.Face == null || l.Occurrence != null)).ToLookup(l => ($"urn:uuid:{l.Person:D}", l.Name, l.Occurrence));
            foreach (var person in input.People.Where(p => p.ManualRegions is { Length: > 0 }))
                if (!links[(person.Uri, person.Name, null)].Any(link => link.Confirmed)) throw Stale();
            var automatic = new Dictionary<string, List<ProjectedLink>>();
            foreach (var exported in input.Exported)
            {
                var candidates = links[(exported.PersonUri, exported.Name, exported.Occurrence)]
                    .Where(l => exported.Association == null || l.Association == exported.Association).ToArray();
                if (candidates.Length != 1) throw Stale();
                var link = candidates[0];
                if (link.Occurrence != null && input.Faces.Any(f => f.PersonUri == exported.PersonUri &&
                    f.Uri.EndsWith(":" + link.Occurrence, StringComparison.Ordinal) &&
                    (current.Detection == null || f.Uri != $"urn:imagecatalog:face:{current.Detection.InferenceVersion:N}:{link.Occurrence}" ||
                    !current.Detection.Occurrences.Any(o => o.Id == link.Occurrence && o.Face.Rectangle == f.Region)))) throw Stale();
                if (link.Confirmed) continue;
                if (link.Policy == null) throw Stale();
                if (!automatic.TryGetValue(link.Policy, out var group)) automatic.Add(link.Policy, group = []);
                group.Add(link);
                retained.Add(link.Association);
            }
            foreach (var (policy, group) in automatic)
            {
                if (!exportProofs.TryGetValue(policy, out var proof) || proof.Epoch != current.GroupingEpoch)
                {
                    using var document = System.Text.Json.JsonDocument.Parse(policy);
                    var settings = System.Text.Json.JsonSerializer.Deserialize<PersonGroupingPolicy>(document.RootElement.GetProperty("Policy")) ?? throw Stale();
                    proof = catalog.SolidFaces(settings, default);
                    if (proof.Epoch != current.GroupingEpoch) throw Stale();
                    exportProofs[policy] = proof;
                }
                if (group.Any(l => l.Face == null || !proof.Faces.Contains(l.Face.Value))) throw Stale();
            }
        }
        foreach (var link in current.Links.Where(l => l.Confirmed && !l.Unknown && !l.Absorbed && !l.Ignored &&
            !l.Conflict && !string.IsNullOrWhiteSpace(l.Name)))
        {
            string person = $"urn:uuid:{link.Person:D}";
            if (!input.People.Any(p => p.Uri == person && p.Name == link.Name) ||
                link.Face != null && (link.Occurrence == null || current.Detection == null ||
                    !input.Faces.Any(f => f.PersonUri == person &&
                        f.Uri == $"urn:imagecatalog:face:{current.Detection.InferenceVersion:N}:{link.Occurrence}" &&
                        current.Detection.Occurrences.Any(o => o.Id == link.Occurrence && o.Face.Rectangle == f.Region))))
            {
                if (!requireComplete) return false;
                throw new InvalidDataException($"Identité ou région SQLite non synchronisée dans {input.Path}. Synchroniser les personnes avec les identifiants IPTC persistants et les régions MWG avant l’analyse.");
            }
        }
        return true;
    }

    /// <summary>Publishes only a previously captured analysis observation, never a new lookup at the same path.</summary>
    public Task PersistAnalysisDetectionAsync(PhotoFaceDetection detection, CancellationToken token)
    {
        if (!detectionObservations.Remove(detection, out var deferred))
            throw new IOException("Observation de détection absente. Relancer l’analyse.");
        return PersistObservedDetectionAsync(deferred.Observation, detection, deferred.Companion, token, deferred.ReplacedXmpVersion);
    }

    /// <summary>Returns a cache-first detector for use by the analysis pipeline.</summary>
    public IFaceDetector ForAnalysis(Action<string>? diagnostic = null, IFaceDetector? force = null) =>
        new AnalysisDetector(this, diagnostic, force);

    /// <summary>Explicitly imports a supplied version, including a historical version selected by a caller.</summary>
    public async Task PersistDetectionAsync(Guid photographId, PhotoFaceDetection detection, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (SourceStamp.Read(detection.Path) != detection.Stamp) throw new IOException("Original modifié avant l’import de la détection.");
        await SaveMissingPortraitsAsync(detection, catalog.ImportDetection(photographId, detection), token).ConfigureAwait(false);
    }

    /// <summary>Publishes geometry only for its previously recorded photo and companion observations.</summary>
    private async Task PersistObservedDetectionAsync(CatalogDetectionObservation observation, PhotoFaceDetection detection,
        CompanionSnapshot? companion, CancellationToken token, byte[]? replacedXmpVersion = null)
    {
        token.ThrowIfCancellationRequested();
        if (SourceStamp.Read(detection.Path) != detection.Stamp) throw new IOException("Original modifié avant l’import de la détection.");
        VerifyCompanion(detection.Path, companion);
        var ids = catalog.PublishDetection(observation, detection, companion?.Hash, replacedXmpVersion);
        if (detection.Origin != FaceDetectionOrigin.Catalog)
            catalog.NotifyFaceRegionsChanged(detection.Path);
        await SaveMissingPortraitsAsync(detection, ids, token).ConfigureAwait(false);
    }

    /// <summary>Decodes only missing portraits after publication of the observed geometry.</summary>
    private async Task SaveMissingPortraitsAsync(PhotoFaceDetection detection, IReadOnlyList<IndexedOccurrence> ids,
        CancellationToken token)
    {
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
        // Indexing must verify the stored content hash before a pending explicit move becomes current.
        if (previous.ContentVerificationPending) return previous.Availability;
        if (availability != previous.Availability)
            catalog.SetAvailability(previous.PhotographId, availability, previous.Revision);
        return availability;
    }

    /// <summary>Updates independent original and XMP observations only when necessary.</summary>
    private async Task<(Guid Id, bool Changed, SourceStamp Stamp, CompanionSnapshot Companion)> IndexPhotoAsync(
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
        byte[]? bytes = null;
        try
        {
            companion = afterPublication ? ResolveFaceCompanion(path, append, token) : Resolve(path, token);
            state = companion.Ambiguous is not null || companion.Alternative is not null ? CatalogMetadataState.Ambiguous :
                companion.Selected is null ? CatalogMetadataState.Absent : CatalogMetadataState.Valid;
            if (state == CatalogMetadataState.Valid)
            {
                companionPath = CatalogStore.RelativePath(root, companion.Selected!);
                if (File.GetAttributes(companion.Selected!).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Lien interdit pour le compagnon XMP.");
                companionStamp = SourceStamp.Read(companion.Selected!);
            }
            if (!reread && previous is { Availability: PhotographAvailability.Available, ContentVerificationPending: false } && previous.Stamp == stamp &&
                previous.MetadataState == state && previous.XmpPath == companionPath && previous.XmpStamp == companionStamp &&
                previous.TechnicalState == 1 && state is CatalogMetadataState.Valid or CatalogMetadataState.Absent)
                return (previous.PhotographId, false, stamp, new(companion, companionStamp, previous.XmpHash, null));
            if (state == CatalogMetadataState.Valid)
            {
                xmpReads++;
                bytes = await ReadCompanionAsync(companion.Selected!, token).ConfigureAwait(false);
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

        bool? continuesMoved = null;
        if (previous is { ContentVerificationPending: true, ContentHash: { } proof })
        {
            var identity = CatalogStore.TryReadIdentity(path);
            if (identity is null || identity.Value.Stamp != stamp)
                throw new IOException("Impossible de vérifier le contenu de la destination déplacée.");
            continuesMoved = proof.AsSpan().SequenceEqual(identity.Value.Hash);
        }

        PhotoTechnicalMetadata? technical = null;
        int technicalState = 0;
        if (previous?.Stamp != stamp || previous.TechnicalState != 1 || continuesMoved == false)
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
                var detected = XmpFaceCache.ReadSnapshot(path, companion.Selected!, stamp, known.Identity, bytes!);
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
            technical?.Width, technical?.Height, technicalState, continuesMoved);
        var id = catalog.SavePhotograph(root, relative, previous, update);
        if (previous is not null && (previous.CurrentDetectionId is not null || previous.Stamp != stamp ||
            previous.ContentVerificationPending || previous.Availability != PhotographAvailability.Available))
            catalog.NotifyFaceRegionsChanged(path);
        if (state is CatalogMetadataState.Invalid or CatalogMetadataState.Changed or CatalogMetadataState.Inaccessible or CatalogMetadataState.Ambiguous)
            throw new InvalidDataException($"Compagnon XMP : {state}. Dernières métadonnées valides conservées.");
        return (id, true, stamp, new(companion, companionStamp, hash, bytes));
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
    public static XmpCompanion ResolveFaceCompanion(string path, bool append, CancellationToken token)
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

    /// <summary>Captures a source identity rather than relying on a path or a revision alone.</summary>
    private static CatalogDetectionObservation Observe(StorageRoot root, string relative, IndexedSource photo) =>
        new(photo.PhotographId, photo.Revision, photo.Stamp, root, relative, photo.CurrentDetectionId);

    /// <summary>Rejects a companion changed since its bytes or validated indexed version were observed.</summary>
    private static void VerifyCompanion(string image, CompanionSnapshot? snapshot)
    {
        if (snapshot is not { Selection: { Ambiguous: null, Alternative: null } selection }) return;
        var path = selection.Selected;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string stem = XmpSidecarResolver.PathFor(image, false);
        string appended = XmpSidecarResolver.PathFor(image, true);
        if ((path is not null && snapshot.Stamp is { } stamp &&
                (SourceStamp.Read(path) != stamp || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))) ||
            (!stem.Equals(path, comparison) && File.Exists(stem)) ||
            (!appended.Equals(path, comparison) && File.Exists(appended)))
            throw new IOException($"Compagnon XMP modifié avant la publication : {image}");
    }

    /// <summary>Reconciles one XMP observation, a current independent result, or a fresh inference.</summary>
    private async Task<(PhotoFaceDetection? Detection, CompanionSnapshot? Companion)> ResolveDetectionAsync(string path,
        IndexedSource current, CompanionSnapshot companion, CancellationToken token, Action<string>? diagnostic, bool useIndexedXmp = false)
    {
        if (companion is { Selection: { Selected: { } selected, Ambiguous: null, Alternative: null }, Stamp: not null })
        {
            VerifyCompanion(path, companion);
            if (useIndexedXmp && companion.Hash is { } known && current.BoundXmpHash is { } bound &&
                known.AsSpan().SequenceEqual(bound) &&
                catalog.FindLocalDetection(current.PhotographId, path, current.Stamp, detectorIdentity!, permitDependent: true) is { } cached)
                return (cached, companion);

            var bytes = companion.Bytes;
            if (bytes is null)
            {
                Interlocked.Increment(ref xmpReads);
                bytes = await ReadCompanionAsync(selected, token).ConfigureAwait(false);
            }
            VerifyCompanion(path, companion);
            if (companion.Hash is null || !SHA256.HashData(bytes).AsSpan().SequenceEqual(companion.Hash))
                throw new IOException($"Compagnon XMP différent de la version indexée : {selected}. Réindexer avec rafraîchissement.");
            try
            {
                var fromXmp = XmpFaceCache.ReadSnapshot(path, selected, current.Stamp, detectorIdentity!, bytes);
                if (fromXmp is not null && !catalog.IsReplaced(current.PhotographId, fromXmp))
                    return (fromXmp, companion.WithoutBytes());
            }
            catch (InvalidDataException ex) { diagnostic?.Invoke($"{path} : {ex.Message}"); }
        }
        var local = catalog.FindLocalDetection(current.PhotographId, path, current.Stamp, detectorIdentity!);
        if (local is not null) return (local, companion.WithoutBytes());
        if (detector is null) return (null, null);
        Interlocked.Increment(ref inferences);
        return (await detector.DetectAsync(path, token).ConfigureAwait(false), companion.WithoutBytes());
    }

    /// <summary>Adapts catalog reconciliation to the existing face pipeline.</summary>
    private sealed class AnalysisDetector(CatalogIndexer owner, Action<string>? diagnostic, IFaceDetector? force) : IFaceDetector
    {
        /// <inheritdoc />
        public async Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token)
        {
            path = Path.GetFullPath(path);
            var (root, current) = owner.FindSource(path);
            if (current is null || current.Stamp != SourceStamp.Read(path))
                throw new InvalidDataException("Photographie non indexée ou modifiée avant détection.");
            var observation = Observe(root, CatalogStore.RelativePath(root, path), current);
            var selection = owner.Resolve(path, token);
            var selected = selection.Selected is { } xmp ? CatalogStore.RelativePath(root, xmp) : null;
            SourceStamp? actualStamp = selection.Selected is { } file ? SourceStamp.Read(file) : null;
            bool same = selected == current.XmpPath && actualStamp == current.XmpStamp &&
                selection.Alternative is null && selection.Ambiguous is null;
            if (!same && (selection.Ambiguous is null && selection.Alternative is null))
                throw new IOException("Compagnon modifié avant détection. Relancer l’indexation.");
            if (force is not null)
            {
                CompanionSnapshot? observedCompanion = same ? new(selection, actualStamp, current.XmpHash, null) : null;
                byte[]? replacedVersion = null;
                if (same && selection.Selected is { } companionPath && current.XmpHash is { } hash)
                {
                    Interlocked.Increment(ref owner.xmpReads);
                    var bytes = await ReadCompanionAsync(companionPath, token).ConfigureAwait(false);
                    VerifyCompanion(path, observedCompanion);
                    if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(hash))
                        throw new IOException("Compagnon modifié avant la détection forcée. Réindexer avec rafraîchissement.");
                    try
                    {
                        if (XmpFaceCache.ReadSnapshot(path, companionPath, current.Stamp, detector: null, bytes) is { } old)
                            replacedVersion = CatalogStore.DetectionKey(old);
                    }
                    catch (InvalidDataException ex) { diagnostic?.Invoke($"{path} : {ex.Message}"); }
                }
                var forced = (await force.DetectAsync(path, token).ConfigureAwait(false)) with { };
                owner.detectionObservations.Add(forced, new(observation, observedCompanion, replacedVersion));
                return forced;
            }
            if (!same) throw new IOException("Compagnon modifié avant détection. Relancer l’indexation.");
            var (result, companion) = await owner.ResolveDetectionAsync(path, current,
                new(selection, current.XmpStamp, current.XmpHash, null), token, diagnostic, useIndexedXmp: true).ConfigureAwait(false);
            var detected = (result ?? throw new InvalidDataException("Détection compatible absente.")) with { };
            owner.detectionObservations.Add(detected, new(observation, companion));
            return detected;
        }
    }
}
