using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>Estimates obsolete rows and logical PNG bytes eligible for explicit cleanup.</summary>
public sealed record DetectionCleanup(long Detections, long Occurrences, long Portraits, long PortraitBytes);

public sealed partial class CatalogStore
{
    private const string ObsoleteDetections = """
        SELECT d.DetectionId FROM Detection d
        WHERE NOT EXISTS(SELECT 1 FROM Photograph p WHERE p.CurrentDetectionId=d.DetectionId)
        AND NOT EXISTS(SELECT 1 FROM FaceOccurrence o WHERE o.DetectionId=d.DetectionId AND
            (o.IsIgnored=1
             OR EXISTS(SELECT 1 FROM PersonAssociation a WHERE a.FaceOccurrenceId=o.FaceOccurrenceId)
             OR EXISTS(SELECT 1 FROM Person n WHERE n.RepresentativeFaceOccurrenceId=o.FaceOccurrenceId)))
        """;

    /// <summary>Counts eligible history without altering the database.</summary>
    public DetectionCleanup EstimateDetectionCleanup()
    {
        using var db = Connect(readOnly: true);
        return MeasureCleanup(db, null);
    }

    /// <summary>Deletes eligible history atomically, retaining linked and manually ignored observations.</summary>
    public DetectionCleanup PruneDetections() => Write((db, tx) =>
    {
        var result = MeasureCleanup(db, tx);
        Execute(db, tx, "DELETE FROM Detection WHERE DetectionId IN (" + ObsoleteDetections + ")");
        return result;
    });

    /// <summary>Uses the same eligibility predicate for estimation and deletion.</summary>
    private static DetectionCleanup MeasureCleanup(SqliteConnection db, SqliteTransaction? tx)
    {
        using var cmd = Command(db, tx,
            "WITH obsolete AS (" + ObsoleteDetections + ") " + """
            SELECT (SELECT count(*) FROM obsolete), count(o.FaceOccurrenceId),count(p.FaceOccurrenceId),coalesce(sum(length(p.Image)),0)
            FROM obsolete d LEFT JOIN FaceOccurrence o USING(DetectionId) LEFT JOIN FacePortrait p USING(FaceOccurrenceId)
            """, []);
        using var row = cmd.ExecuteReader();
        row.Read();
        return new(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3));
    }
}
