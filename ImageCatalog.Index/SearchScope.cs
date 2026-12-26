using ImageCatalog.Core;
using ImageCatalog.Formats;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>Identifies one catalog revision for an explicit operation without loading gallery data.</summary>
public sealed record SearchTarget(Guid Id, Guid RootId, string Path, PhotographAvailability Availability, long Revision);

public sealed partial class CatalogStore
{
    /// <summary>Collects just UUIDs for selection, without paths or gallery projections.</summary>
    public HashSet<Guid> SearchIds(PhotoSearch query, CancellationToken token)
    {
        HashSet<Guid> ids = [];
        ReadScope(query, "p.PhotographId", rows => ids.Add(Id((byte[])rows[0])), token);
        return ids;
    }

    /// <summary>Freezes paths only for requested identities, including their latest known availability.</summary>
    public List<SearchTarget> SearchScope(PhotoSearch query, CancellationToken token, IReadOnlySet<Guid>? selected = null)
    {
        List<SearchTarget> targets = [];
        ReadScope(query, "p.PhotographId,p.StorageRootId,r.RootPath,p.RelativePath,p.Availability,p.Revision", rows =>
        {
            var id = Id((byte[])rows[0]);
            if (selected != null && !selected.Contains(id)) return;
            targets.Add(new(id, Id((byte[])rows[1]), System.IO.Path.Combine(rows.GetString(2), rows.GetString(3)),
                (PhotographAvailability)rows.GetInt32(4), rows.GetInt64(5)));
        }, token);
        return targets;
    }

    /// <summary>Streams fixed internal projections from one filtered SQLite snapshot.</summary>
    private void ReadScope(PhotoSearch query, string columns, Action<SqliteDataReader> visit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        using var stop = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        try
        {
            var filter = new PhotoFilter(query);
            var (source, _) = filter.Build(db, tx);
            using var command = Command(db, tx, $"SELECT {columns} {source}", filter.Values);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                visit(rows);
            }
        }
        catch (SqliteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
    }

    /// <summary>Persists only conclusions from an explicit inspection, rejecting concurrent reindexing.</summary>
    public void RecordInspection(SearchTarget target, ReferenceAssessment row, bool consolidate = true)
    {
        if (row.Path != target.Path) throw new ArgumentException("Photo différente du contrôle.");
        string series = !consolidate ? "Disabled" : row.InitialOnly ? "Pending" :
            row.SelectionChanged ? "Unknown" : row.CollectiveStale ? "Stale" : row.History;
        Write((db, tx) => Execute(db, tx, """
            UPDATE PhotographFacts SET Fields=json_set(Fields,'$.Local', $local,'$.Series', $series,
                '$.Documentary',$document,'$.RevisionState',$revision,
                '$.Configuration',$configuration,'$.Projection',$projection)
            WHERE PhotographId=$id AND EXISTS (
                SELECT 1 FROM Photograph WHERE PhotographId=$id AND Revision=$expected AND StorageRootId=$root)
            """, ("$local", row.Status.ToString()), ("$series", series),
            ("$configuration", row.Configuration.ToString()), ("$projection", row.Projection.ToString()),
            ("$document", row.Documentary), ("$revision", !consolidate ? "Disabled" : row.RevisionStale ? "Stale" : row.Revision == null ? "Unknown" : "Present"),
            ("$id", Bytes(target.Id)), ("$expected", target.Revision), ("$root", Bytes(target.RootId))) == 1
            ? true : throw new InvalidOperationException("Photo modifiée ou sans fiche indexée. Actualisez l’indexation."));
    }
}
