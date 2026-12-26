using ImageCatalog.Core;
using ImageCatalog.Formats;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>Identifies one catalog revision for an explicit operation without loading gallery data.</summary>
public sealed record SearchTarget(Guid Id, Guid RootId, string Path, PhotographAvailability Availability, long Revision);

public sealed partial class CatalogStore
{
    /// <summary>Streams only identities and locations from a single filtered SQLite snapshot.</summary>
    public List<SearchTarget> SearchScope(PhotoSearch query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        using var stop = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        try
        {
            var filter = new PhotoFilter(query);
            var (source, _) = filter.Build(db, tx);
            using var command = Command(db, tx, """
                SELECT p.PhotographId,p.StorageRootId,r.RootPath,p.RelativePath,p.Availability,p.Revision
                """ + " " + source, filter.Values);
            using var rows = command.ExecuteReader();
            List<SearchTarget> targets = [];
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                targets.Add(new(Id((byte[])rows[0]), Id((byte[])rows[1]),
                    System.IO.Path.Combine(rows.GetString(2), rows.GetString(3)),
                    (PhotographAvailability)rows.GetInt32(4), rows.GetInt64(5)));
            }
            return targets;
        }
        catch (SqliteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
    }

    /// <summary>Persists only conclusions from an explicit inspection, rejecting concurrent reindexing.</summary>
    public void RecordInspection(SearchTarget target, ReferenceAssessment row)
    {
        if (row.Path != target.Path) throw new ArgumentException("Photo différente du contrôle.");
        Write((db, tx) => Execute(db, tx, """
            UPDATE PhotographFacts SET Fields=json_set(Fields,'$.Local', $local,'$.Series', $series,
                '$.Documentary',$document,'$.RevisionState',$revision)
            WHERE PhotographId=$id AND EXISTS (
                SELECT 1 FROM Photograph WHERE PhotographId=$id AND Revision=$expected AND StorageRootId=$root)
            """, ("$local", row.Status.ToString()), ("$series", row.SelectionChanged ? "Unknown" : row.History),
            ("$document", row.Documentary), ("$revision", row.RevisionStale ? "Stale" : row.Revision == null ? "Unknown" : "Present"),
            ("$id", Bytes(target.Id)), ("$expected", target.Revision), ("$root", Bytes(target.RootId))) == 1
            ? true : throw new InvalidOperationException("Photo modifiée ou sans fiche indexée. Actualisez l’indexation."));
    }
}
