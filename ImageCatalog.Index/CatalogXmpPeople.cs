using ImageCatalog.Core;
using ImageCatalog.Formats;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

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
        var (snapshot, state) = CaptureGrouping(policy, null, token);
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
        return new(CatalogId, photo, version, stamp, hash, orientation, width, height, detectionId, detection,
            ReadProjectedLinks(db, tx, photo.PhotographId, solid?.Faces)) { GroupingEpoch = epoch };
    }

    /// <summary>Reads the applicable links with every reason that may withhold their name.</summary>
    private static ProjectedLink[] ReadProjectedLinks(SqliteConnection db, SqliteTransaction tx, Guid photograph, HashSet<Guid>? solid)
    {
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
            """, [("$photo", Bytes(photograph))]);
        using var rows = links.ExecuteReader();
        List<ProjectedLink> result = [];
        while (rows.Read())
        {
            var face = OptionalId(rows, 2);
            result.Add(new(Id((byte[])rows[0]), Id((byte[])rows[1]), face, Text(rows, 3), Text(rows, 4), rows.GetBoolean(5),
                rows.GetBoolean(6), rows.GetBoolean(7), rows.GetBoolean(8), rows.GetBoolean(9), rows.IsDBNull(10) ? null : rows.GetInt32(10),
                face is Guid id && solid?.Contains(id) == true) { Policy = Text(rows, 11) });
        }
        return result.ToArray();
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
        await new PeopleSynchronization(this, policy, written, retained, epoch, report, token).RunAsync(photos, progress);
        return report;
    }
}
