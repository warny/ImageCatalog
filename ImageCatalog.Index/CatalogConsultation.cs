using ImageCatalog.Core;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore : ICatalogPeopleReader
{
    /// <inheritdoc />
    public IReadOnlyList<CatalogPersonSummary> ListPeople(int offset = 0, int limit = 100)
    {
        ValidatePage(offset, limit);
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, """
            SELECT p.PersonId,n.DisplayName,p.RepresentativeFaceOccurrenceId,
              (SELECT count(DISTINCT a.PhotographId) FROM PersonAssociation a WHERE a.PersonId=p.PersonId)
            FROM Person p LEFT JOIN PersonName n ON n.PersonId=p.PersonId AND n.IsPrimary=1
            ORDER BY n.NormalizedName,p.PersonId LIMIT $limit OFFSET $offset
            """, [("$limit", limit), ("$offset", offset)]);
        using var rows = cmd.ExecuteReader();
        var result = new List<CatalogPersonSummary>();
        while (rows.Read())
            result.Add(new(Id((byte[])rows[0]), Text(rows, 1), rows.IsDBNull(2) ? null : Id((byte[])rows[2]), rows.GetInt64(3)));
        return result;
    }

    /// <inheritdoc />
    public IReadOnlyList<CatalogOccurrenceSummary> ListOccurrences(CatalogOccurrenceQuery query)
    {
        ValidatePage(query.Offset, query.Limit);
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, """
            SELECT o.FaceOccurrenceId,o.PhotographId,o.DetectionId,o.XmpOccurrenceId,p.CurrentDetectionId IS o.DetectionId,
                   o.IsIgnored,a.PersonId,b.FaceOccurrenceId IS NOT NULL
            FROM FaceOccurrence o JOIN Photograph p USING(PhotographId)
            LEFT JOIN PersonAssociation a ON a.FaceOccurrenceId=o.FaceOccurrenceId
            LEFT JOIN FacePortrait b ON b.FaceOccurrenceId=o.FaceOccurrenceId
            WHERE ($photo IS NULL OR o.PhotographId=$photo) AND ($person IS NULL OR a.PersonId=$person)
            AND ($current IS NULL OR (p.CurrentDetectionId IS o.DetectionId)=$current)
            AND ($anonymous IS NULL OR (a.PersonId IS NULL)=$anonymous)
            AND ($ignored IS NULL OR o.IsIgnored=$ignored)
            ORDER BY p.PhotographRowId,o.DetectionId,o.SortOrder LIMIT $limit OFFSET $offset
            """, [("$photo", query.PhotographId is { } photo ? Bytes(photo) : null),
                ("$person", query.PersonId is { } person ? Bytes(person) : null), ("$current", Flag(query.Current)),
                ("$anonymous", Flag(query.Anonymous)), ("$ignored", Flag(query.Ignored)),
                ("$limit", query.Limit), ("$offset", query.Offset)]);
        using var rows = cmd.ExecuteReader();
        var result = new List<CatalogOccurrenceSummary>();
        while (rows.Read())
            result.Add(new(Id((byte[])rows[0]), Id((byte[])rows[1]), rows.GetInt64(2), Text(rows, 3),
                rows.GetBoolean(4), rows.GetBoolean(5), rows.IsDBNull(6) ? null : Id((byte[])rows[6]), rows.GetBoolean(7)));
        return result;
    }

    /// <inheritdoc />
    public IReadOnlyList<IndexedPhotograph> PersonPhotographs(Guid personId, long afterRowId = 0, int limit = 100) =>
        Search(new(PersonIds: [personId], AfterRowId: afterRowId, Limit: limit));

    /// <summary>Validates an offset page.</summary>
    private static void ValidatePage(int offset, int limit)
    {
        if (offset < 0 || limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
    }

    /// <summary>Maps an optional boolean to a SQLite comparison value.</summary>
    private static int? Flag(bool? value) => value.HasValue ? (value.Value ? 1 : 0) : null;
}
