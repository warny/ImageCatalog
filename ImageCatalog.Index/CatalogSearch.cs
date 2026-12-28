using System.Text.RegularExpressions;
using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    private const string SearchProjection = """
        SELECT p.PhotographRowId, p.FileName, coalesce(p.Title,'') || ' ' || coalesce(p.DefaultTitle,''),
            coalesce(p.Description,'') || ' ' || coalesce(p.DefaultDescription,''),
            coalesce((SELECT group_concat(k.OriginalName,' ') FROM PhotographKeyword k WHERE k.PhotographId=p.PhotographId),''),
            coalesce((SELECT group_concat(n.DisplayName,' ') FROM PersonName n WHERE n.PersonId IN
                (SELECT a.PersonId FROM ApplicablePersonAssociation a JOIN PersonAssociation confirmed USING(PersonAssociationId) WHERE a.PhotographId=p.PhotographId AND confirmed.ConfirmedUtc IS NOT NULL
                 AND NOT EXISTS(SELECT 1 FROM PersonLifecycle l WHERE l.PersonId=a.PersonId))),'')
        FROM Photograph p
        """;

    /// <summary>Tokenizes untrusted text for both legacy CLI and structured searches.</summary>
    private static string[] LiteralTerms(string input)
    {
        if (input.Length > 8192) throw new ArgumentException("Requête textuelle trop longue.");
        var words = Regex.Matches(input, @"[\p{L}\p{M}\p{N}]+").Select(match => match.Value).ToArray();
        if (words.Length > 128) throw new ArgumentException("Trop de termes de recherche.");
        return words;
    }

    /// <inheritdoc />
    public IReadOnlyList<IndexedPhotograph> Search(PhotographQuery query) => Search(query, includeHistoricalAssociations: false);

    /// <summary>Runs a current search or an explicitly historical person consultation.</summary>
    private IReadOnlyList<IndexedPhotograph> Search(PhotographQuery query, bool includeHistoricalAssociations)
    {
        if (query.Limit is < 1 or > 1000 || query.AfterRowId < 0)
            throw new ArgumentOutOfRangeException(nameof(query), "Pagination du catalogue invalide.");
        var clauses = new List<string> { "p.PhotographRowId>$after" };
        var parameters = new List<(string, object?)> { ("$after", query.AfterRowId), ("$limit", query.Limit) };
        var text = new List<string>();
        AddText(query.Text, null);
        AddText(query.Title, "Title");
        AddText(query.Description, "Description");
        if (text.Count != 0)
        {
            clauses.Add("p.PhotographRowId IN (SELECT rowid FROM PhotographSearch WHERE PhotographSearch MATCH $fts)");
            parameters.Add(("$fts", string.Join(" AND ", text)));
        }
        Apply("p.StorageRootId=$filter", query.StorageRootId is { } rootId ? Bytes(rootId) : null);
        Apply("p.Availability=$filter", query.Availability is { } availability ? (int)availability : null);
        Apply("p.CaptureDate >= $filter", query.FromDate);
        Apply("substr(p.CaptureDate,1,10) <= $filter", query.ToDate);
        if (query.HasDetection is { } hasDetection)
            clauses.Add(hasDetection ? "p.CurrentDetectionId IS NOT NULL" : "p.CurrentDetectionId IS NULL");
        foreach (var keyword in (query.Keywords ?? []).Take(64))
            Apply("""
                EXISTS(SELECT 1 FROM PhotographKeyword pk JOIN Keyword k USING(KeywordId)
                     WHERE pk.PhotographId=p.PhotographId AND k.NormalizedName=$filter)
                """, KeywordKey(keyword));
        string associations = includeHistoricalAssociations ? "PersonAssociation" : "ApplicablePersonAssociation";
        foreach (var personId in (query.PersonIds ?? []).Take(64))
            Apply($"EXISTS(SELECT 1 FROM {associations} a WHERE a.PhotographId=p.PhotographId AND a.PersonId=$filter)", Bytes(personId));
        if (query.Keywords?.Count > 64 || query.PersonIds?.Count > 64)
            throw new ArgumentException("Au maximum 64 filtres de chaque type sont acceptés.");

        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, """
            SELECT p.PhotographId,p.PhotographRowId,p.StorageRootId,p.RelativePath,p.Title,p.Description,
                p.CaptureDate,p.Availability,p.MetadataState,p.CurrentDetectionId FROM Photograph p
            WHERE
            """ + " " + string.Join(" AND ", clauses) + " ORDER BY p.PhotographRowId LIMIT $limit", parameters);
        using var rows = cmd.ExecuteReader();
        var result = new List<IndexedPhotograph>();
        while (rows.Read())
            result.Add(new(Id((byte[])rows[0]), rows.GetInt64(1), Id((byte[])rows[2]), rows.GetString(3),
                Text(rows, 4), Text(rows, 5), Text(rows, 6), (PhotographAvailability)rows.GetInt32(7),
                (CatalogMetadataState)rows.GetInt32(8), OptionalId(rows, 9)));
        return result;

        /// <summary>Converts user text to literal FTS tokens and a trusted optional column qualifier.</summary>
        void AddText(string? value, string? column)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var tokens = LiteralTerms(value);
            if (tokens.Length == 0) { clauses.Add("0"); return; }
            foreach (var token in tokens) text.Add((column is null ? "" : column + ":") + "\"" + token + "\"");
        }

        /// <summary>Binds one optional relational condition to a uniquely named parameter.</summary>
        void Apply(string sql, object? value)
        {
            if (value is null) return;
            string name = "$p" + parameters.Count;
            clauses.Add(sql.Replace("$filter", name, StringComparison.Ordinal));
            parameters.Add((name, value));
        }
    }

    /// <summary>Rebuilds FTS entirely from the canonical tables in one transaction.</summary>
    public void RebuildSearch() => Write((db, tx) =>
    {
        Execute(db, tx, "DELETE FROM PhotographSearch");
        return Execute(db, tx, "INSERT INTO PhotographSearch(rowid,FileName,Title,Description,Keywords,Persons) " + SearchProjection);
    });

    /// <summary>Refreshes one photograph's derived text within the caller's transaction.</summary>
    private static void RefreshSearch(SqliteConnection db, SqliteTransaction tx, Guid photographId)
    {
        var id = Bytes(photographId);
        Execute(db, tx, "DELETE FROM PhotographSearch WHERE rowid=(SELECT PhotographRowId FROM Photograph WHERE PhotographId=$id)", ("$id", id));
        Execute(db, tx, "INSERT INTO PhotographSearch(rowid,FileName,Title,Description,Keywords,Persons) " + SearchProjection +
            " WHERE p.PhotographId=$id", ("$id", id));
    }

    /// <summary>Refreshes names after detection changes only for photos with face associations.</summary>
    private static void RefreshOccurrenceSearch(SqliteConnection db, SqliteTransaction tx, Guid photographId)
    {
        if (Scalar(db, tx, "SELECT 1 FROM PersonAssociation WHERE PhotographId=$id AND FaceOccurrenceId IS NOT NULL LIMIT 1",
            ("$id", Bytes(photographId))) is not null)
            RefreshSearch(db, tx, photographId);
    }

    /// <summary>Refreshes all photographs explicitly associated with one person.</summary>
    private static void RefreshPersonSearch(SqliteConnection db, SqliteTransaction tx, Guid personId)
    {
        var photos = new List<Guid>();
        using (var cmd = Command(db, tx, "SELECT DISTINCT PhotographId FROM PersonAssociation WHERE PersonId=$p", [("$p", Bytes(personId))]))
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) photos.Add(Id((byte[])rows[0]));
        foreach (var id in photos) RefreshSearch(db, tx, id);
    }
}
