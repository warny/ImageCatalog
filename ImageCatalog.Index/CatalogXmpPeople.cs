using ImageCatalog.Core;
using ImageCatalog.Formats;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ImageCatalog.Index;

/// <summary>Explicit export settings. A supplied recognition policy enables validated solid links.</summary>
public sealed record PeopleExport(bool Human = true, PersonGroupingPolicy? Solid = null, bool Identifiers = false,
    bool Simulate = false, bool Append = false, bool Enabled = true, bool PublicIds = false);

/// <summary>One applicable relationship, including reasons for withholding its name.</summary>
public sealed record ProjectedLink(Guid Person, Guid Association, Guid? Face, string? Occurrence, string? Name,
    bool Unknown, bool Absorbed, bool Ignored, bool Confirmed, bool Conflict, int? Decision, bool ValidSolid)
{
    internal string? Policy { get; init; }
}

/// <summary>Consistent source and identity observation for one photograph.</summary>
public sealed record PeopleProjection(Guid Catalog, RecognitionScopePhoto Photo, long Version, SourceStamp Stamp,
    string? Hash, int Orientation, long? Width, long? Height, Guid? DetectionId, PhotoFaceDetection? Detection, ProjectedLink[] Links)
{
    internal long GroupingEpoch { get; init; }
}

/// <summary>Reports cumulative changes, separating private conflict values from shareable diagnostics.</summary>
public sealed class PeopleSyncReport
{
    public required int Total { get; init; }
    public required bool Simulation { get; init; }
    public int ReanalysisRequired, Done, Created, Modified, Unchanged, Conflicts, Unavailable, Failed, Deferred, Excluded, Added, Removed, Replaced;
    public bool Cancelled;
    public int Transactions, Scans, Reads, Originals;
    public long Bytes, HashBytes;
    public double HashMilliseconds;
    public double ProjectionMs;
    public List<string> Diagnostics { get; } = [];
    [JsonIgnore] public List<XmpNameConflict> Details { get; } = [];
    public int Published => Simulation ? 0 : Created + Modified;
    public int Backups => Simulation ? 0 : Modified;
    public int ExitCode => Cancelled ? 130 : Failed + Unavailable + Conflicts + Deferred > 0 ? 2 : 0;
    public string Summary => $"{(Simulation ? "Simulation" : "Publication")} · {Done}/{Total} · créations {Created}, modifications {Modified}, conformes {Unchanged}, conflits {Conflicts}, échecs {Failed}, indisponibles {Unavailable}, différées {Deferred} · noms +{Added} / remplacés {Replaced} / retirés {Removed}, liens exclus {Excluded}, analyses à refaire {ReanalysisRequired}";
}

public sealed partial class CatalogStore
{
    /// <summary>Validates recursive recognition dependencies once per epoch, never using UI confidence labels.</summary>
    internal (long Epoch, HashSet<Guid> Faces) SolidFaces(PersonGroupingPolicy policy, CancellationToken token)
    {
        policy.Validate();
        GroupingState? captured = null;
        var snapshot = ReadFaceSimilaritySnapshot(policy.ProviderIdentity, token, null,
            captureRelated: (db, tx) => captured = ReadGroupingState(db, tx, null));
        var state = captured!;
        var validity = new GroupingValidity(snapshot, state.Owners, CompatiblePolicies(policy));
        return (state.Epoch, ResolveGroupingReferences(snapshot, state.Owners, validity)
            .Where(r => !r.Anchor).Select(r => r.Occurrence.FaceOccurrenceId).ToHashSet());
    }

    /// <summary>Distinguishes an indexed absence from a companion that disappeared during I/O.</summary>
    private sealed class IndexedAbsence() : IOException("Original indisponible dans le catalogue.");

    /// <summary>Reads one immutable observation without accessing a file server.</summary>
    internal PeopleProjection? ProjectPeople(RecognitionScopePhoto photo, (long Epoch, HashSet<Guid> Faces)? solid)
    {
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        long epoch = Long(db, tx, "SELECT Epoch FROM GroupingEpoch WHERE Singleton=1");
        if (solid is { } s && epoch != s.Epoch) return null;
        using var command = Command(db, tx, """
            SELECT p.FileLength,p.LastWriteUtc,p.ContentVersion,hex(p.ContentHash),coalesce(p.Orientation,1),
                p.Width,p.Height,p.CurrentDetectionId,d.DetectorIdentity,r.RootPath,p.RelativePath,p.Availability,p.ContentVerificationPending
            FROM Photograph p JOIN StorageRoot r USING(StorageRootId) LEFT JOIN Detection d ON p.CurrentDetectionId=d.DetectionId
            WHERE p.PhotographId=$id AND r.StorageRootId=$root
            """, [("$id", Bytes(photo.PhotographId)), ("$root", Bytes(photo.Root.StorageRootId))]);
        if (Scalar(db, tx, "SELECT CatalogId FROM CatalogInfo WHERE Singleton=1") is not byte[] catalogKey || Id(catalogKey) != CatalogId)
            throw new IOException("Catalogue modifié.");
        using var row = command.ExecuteReader();
        if (!row.Read() || row.GetString(9) != photo.Root.RootPath ||
            System.IO.Path.Combine(row.GetString(9), row.GetString(10)) != photo.Path || !ContainsPath(photo.Root.RootPath, photo.Path))
            throw new IOException("Photographie déplacée ou périmètre modifié.");
        if (row.GetBoolean(12)) throw new IOException("Contenu en attente de vérification.");
        if (row.GetInt32(11) != 0) throw new IndexedAbsence();
        var stamp = new SourceStamp(row.GetInt64(0), row.GetInt64(1));
        long version = row.GetInt64(2);
        var hash = row.GetString(3);
        int orientation = row.GetInt32(4);
        long? width = row.IsDBNull(5) ? null : row.GetInt64(5), height = row.IsDBNull(6) ? null : row.GetInt64(6);
        var detectionId = OptionalId(row, 7);
        var identity = Text(row, 8);
        row.Close();
        var detection = identity == null ? null : ReadCurrentDetection(db, tx, photo.PhotographId, photo.Path, stamp, identity, true);
        using var links = Command(db, tx, $"""
            SELECT a.PersonId,a.PersonAssociationId,a.FaceOccurrenceId,f.XmpOccurrenceId,n.DisplayName,
                l.PersonId IS NOT NULL,m.SourcePersonId IS NOT NULL,coalesce(f.IsIgnored,0),
                a.ConfirmedUtc IS NOT NULL,({HumanGroupingConflict}),d.Kind,d.Policy
            FROM ApplicablePersonAssociation v JOIN PersonAssociation a USING(PersonAssociationId)
            JOIN Person p ON p.PersonId=a.PersonId LEFT JOIN PersonName n ON n.PersonId=a.PersonId AND n.IsPrimary=1
            LEFT JOIN FaceOccurrence f ON f.FaceOccurrenceId=a.FaceOccurrenceId
            LEFT JOIN PersonLifecycle l ON l.PersonId=a.PersonId LEFT JOIN PersonMerge m ON m.SourcePersonId=a.PersonId
            LEFT JOIN AutomaticAssociationDecision d ON d.PersonAssociationId=a.PersonAssociationId
            WHERE a.PhotographId=$photo ORDER BY a.PersonAssociationId
            """, [("$photo", Bytes(photo.PhotographId))]);
        using var rows = links.ExecuteReader();
        List<ProjectedLink> result = [];
        while (rows.Read())
        {
            var face = OptionalId(rows, 2);
            result.Add(new(Id((byte[])rows[0]), Id((byte[])rows[1]), face, Text(rows, 3), Text(rows, 4), rows.GetBoolean(5),
                rows.GetBoolean(6), rows.GetBoolean(7), rows.GetBoolean(8), rows.GetBoolean(9), rows.IsDBNull(10) ? null : rows.GetInt32(10),
                face is Guid id && solid?.Faces.Contains(id) == true) { Policy = Text(rows, 11) });
        }
        return new(CatalogId, photo, version, stamp, hash, orientation, width, height, detectionId, detection, result.ToArray()) { GroupingEpoch = epoch };
    }

    /// <summary>Replays the selected scope from current state, including photos whose last link was deleted.</summary>
    public Task<PeopleSyncReport> SyncPeopleAsync(IReadOnlyList<RecognitionScopePhoto> photos, PeopleExport policy,
        Action<PeopleSyncReport>? progress = null, IProgress<string>? written = null, CancellationToken token = default) =>
        SyncPeopleCoreAsync(photos, policy, progress, written, token, null, null);

    /// <summary>Shares the guarded exporter with analysis preparation, retaining only revalidated automatic associations.</summary>
    internal async Task<PeopleSyncReport> SyncPeopleCoreAsync(IReadOnlyList<RecognitionScopePhoto> photos, PeopleExport policy,
        Action<PeopleSyncReport>? progress, IProgress<string>? written, CancellationToken token, HashSet<Guid>? retained, long? epoch)
    {
        var report = new PeopleSyncReport { Total = photos.Count, Simulation = policy.Simulate };
        if (!policy.Enabled) return report;
        var cache = new XmpFaceCache(policy.Append);
        (long Epoch, HashSet<Guid> Faces)? solid = null;

        /// <summary>Refreshes the shared proof snapshot only after the grouping epoch changes.</summary>
        PeopleProjection Capture(RecognitionScopePhoto photo)
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (policy.Solid != null && solid == null)
                    {
                        report.Transactions++;
                        solid = SolidFaces(policy.Solid, token);
                    }
                    report.Transactions++;
                    if (ProjectPeople(photo, solid) is { } observation) return observation;
                    solid = null;
                }
                throw new IOException("Reconnaissance modifiée en cours de lecture.");
            }
            finally { report.ProjectionMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
        }

        foreach (var photo in photos)
        {
            var changes = new XmpNameChanges();
            try
            {
                token.ThrowIfCancellationRequested();
                var current = Capture(photo);
                if (epoch.HasValue && current.GroupingEpoch != epoch) throw new IOException("Associations modifiées avant synchronisation.");
                var desired = current.Links.Where(l => !l.Unknown && !l.Absorbed && !l.Ignored && !l.Conflict &&
                    !string.IsNullOrWhiteSpace(l.Name) && (l.Face == null || l.Occurrence != null) &&
                    (l.Confirmed ? policy.Human : l.ValidSolid || retained?.Contains(l.Association) == true))
                    .Select(l => new XmpIdentity(l.Name!, l.Occurrence, l.Person, l.Association)).ToArray();
                report.Excluded += current.Links.Length - desired.Length;
                if (desired.Any(link => link.Occurrence != null) && current.Detection is { } geometry &&
                    (current.Width != null && geometry.Width != current.Width || current.Height != null && geometry.Height != current.Height))
                    throw new InvalidDataException("Dimensions incompatibles avec la photographie.");
                var observation = JsonSerializer.Serialize(current);
                /// <summary>Checks only the effective dependencies of this publication.</summary>
                void Verify()
                {
                    var latest = Capture(photo);
                    if (epoch.HasValue && latest.GroupingEpoch != epoch || JsonSerializer.Serialize(latest) != observation) throw new IOException("Projection modifiée.");
                }
                var result = await cache.SyncNamesAsync(CatalogId, photo.Path, current.Stamp, current.Orientation,
                    current.Detection, desired, policy.Identifiers, policy.Simulate, changes, Verify, token, current.Hash, policy.PublicIds);
                if (result.Changed)
                {
                    if (changes.Exists) report.Modified++; else report.Created++;
                    if (changes.ReanalysisRequired) report.ReanalysisRequired++;
                    report.Added += changes.Added;
                    report.Replaced += changes.Replaced;
                    report.Removed += changes.Removed;
                    if (!policy.Simulate)
                    {
                        report.Bytes += result.PublishedBytes;
                        written?.Report(photo.Path);
                        Verify();
                    }
                }
                else report.Unchanged++;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { report.Cancelled = true; break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                ImageMagick.MagickException or JsonException or System.Xml.XmlException or ArgumentException or FormatException or OverflowException)
            {
                if (changes.Conflicts.Count > 0 || ex is InvalidDataException)
                {
                    report.Conflicts++;
                    report.Details.AddRange(changes.Conflicts);
                }
                else if (ex is IndexedAbsence or FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) report.Unavailable++;
                else if (ex is IOException) report.Deferred++;
                else report.Failed++;
                string reason = ex switch
                {
                    IndexedAbsence => "Absence déjà indexée",
                    FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException when !Directory.Exists(photo.Root.RootPath)
                        => "Racine indisponible",
                    FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException when !File.Exists(photo.Path)
                        => "Original indisponible",
                    FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException => "Compagnon inaccessible",
                    InvalidDataException when changes.Conflicts.Count > 0 || ex.Message.Contains("Provenance") ||
                        ex.Message.Contains("autre catalogue") => "Conflit de provenance",
                    InvalidDataException or System.Xml.XmlException => "Structure XMP ou géométrie incompatible",
                    IOException => "Observation modifiée ou écriture différée",
                    _ => "Document incompatible"
                };
                report.Diagnostics.Add($"{photo.PhotographId} · {reason} · {(ex is IOException or InvalidDataException ? ex.Message : ex.GetType().Name)}");
            }
            finally
            {
                report.HashBytes += changes.HashBytes;
                report.HashMilliseconds += changes.HashMilliseconds;
            }
            report.Done++;
            progress?.Invoke(report);
        }
        report.Cancelled |= token.IsCancellationRequested;
        report.Scans = cache.TargetedScans;
        report.Reads = cache.Reads;
        report.Originals += cache.OriginalOpensForSave;
        return report;
    }
}
