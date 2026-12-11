using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Retains the exact SQLite value classes needed to reverse a relationship edit.</summary>
    private sealed record JournalValue(byte[]? Blob = null, long? Integer = null, string? Text = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Real = null)
    {
        internal object? Value => (object?)Blob ?? (object?)Integer ?? (object?)Text ?? Real;
    }

    /// <summary>Stores both identities and their relationships, with separate read-only applicability evidence.</summary>
    private sealed record RelationshipSnapshot(JournalValue[][] People, JournalValue[][] Names,
        JournalValue[][] Associations, JournalValue[][] Redirects, JournalValue[][] Dependencies)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public GroupingJournal? Grouping { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JournalValue[][]? EncounteredHumanConflicts { get; init; }
    }

    /// <summary>Versions the read-only grouping dependencies without altering legacy fingerprints.</summary>
    private sealed record GroupingJournal(int Version, JournalValue[][] Rejections, JournalValue[][] AutomaticProofs, JournalValue[][] MovedHumanConflicts);

    /// <summary>Captures all fields the merge can affect and enough context to reject an obsolete undo.</summary>
    private static RelationshipSnapshot CaptureRelationship(SqliteConnection db, SqliteTransaction tx, Guid source, Guid target, bool includeGrouping = true)
    {
        var keys = new (string, object?)[] { ("$from", Bytes(source)), ("$to", Bytes(target)) };
        var snapshot = new RelationshipSnapshot(
            ReadRows(db, tx, "SELECT * FROM Person WHERE PersonId IN ($from,$to) ORDER BY PersonId", keys),
            ReadRows(db, tx, "SELECT * FROM PersonName WHERE PersonId IN ($from,$to) ORDER BY PersonNameId", keys),
            ReadRows(db, tx, "SELECT * FROM PersonAssociation WHERE PersonId IN ($from,$to) ORDER BY PersonAssociationId", keys),
            ReadRows(db, tx, """
                SELECT * FROM PersonMerge WHERE SourcePersonId IN ($from,$to) OR TargetPersonId IN ($from,$to) ORDER BY SourcePersonId
                """, keys),
            ReadRows(db, tx, """
                SELECT a.PersonAssociationId,current.PersonAssociationId IS NOT NULL,p.ContentVersion,p.CurrentDetectionId,
                    p.ContentVerificationPending,f.IsIgnored,p.FileLength,p.LastWriteUtc
                FROM PersonAssociation a JOIN Photograph p USING(PhotographId)
                LEFT JOIN ApplicablePersonAssociation current USING(PersonAssociationId)
                LEFT JOIN FaceOccurrence f ON f.FaceOccurrenceId=a.FaceOccurrenceId
                WHERE a.PersonId IN ($from,$to) ORDER BY a.PersonAssociationId
                """, keys));
        if (!includeGrouping) return snapshot;
        return snapshot with
        {
            Grouping = new(1, ReadRows(db, tx, """
                SELECT r.FaceOccurrenceId,r.PersonId,r.CreatedUtc FROM GroupingRejection r
                LEFT JOIN PersonMerge merge ON merge.SourcePersonId=r.PersonId
                WHERE r.PersonId IN ($from,$to) OR merge.TargetPersonId IN ($from,$to)
                   OR r.FaceOccurrenceId IN (SELECT FaceOccurrenceId FROM PersonAssociation WHERE PersonId IN ($from,$to))
                ORDER BY r.FaceOccurrenceId,r.PersonId
                """, keys), ReadRows(db, tx, """
                SELECT decision.PersonAssociationId,decision.RecognitionProviderId,decision.OccurrenceId,decision.OriginalPersonId,
                    decision.ProcessingVersionId,decision.Policy,decision.Kind,decision.Similarity,decision.Confidence,
                    decision.Evidence,decision.EvaluatedUtc
                FROM AutomaticAssociationDecision decision JOIN PersonAssociation a USING(PersonAssociationId)
                WHERE a.PersonId IN ($from,$to) ORDER BY decision.PersonAssociationId
                """, keys), ReadRows(db, tx, """
                SELECT lower(hex(a.PersonAssociationId)),a.ConfirmedUtc
                FROM PersonAssociation a JOIN GroupingRejection rejection USING(FaceOccurrenceId)
                WHERE a.PersonId=$from AND a.ConfirmedUtc IS NOT NULL AND rejection.PersonId=$to
                ORDER BY a.PersonAssociationId
                """, keys))
        };
    }

    /// <summary>Records pairs of opposing decisions that first meet across the two merge branches.</summary>
    private static JournalValue[][] CaptureEncounteredHumanConflicts(SqliteConnection db, SqliteTransaction tx, Guid source, Guid target) =>
        ReadRows(db, tx, """
            SELECT lower(hex(a.PersonAssociationId)),a.ConfirmedUtc,lower(hex(rejection.PersonId))
            FROM PersonAssociation a JOIN GroupingRejection rejection USING(FaceOccurrenceId)
            LEFT JOIN PersonMerge redirect ON redirect.SourcePersonId=rejection.PersonId
            WHERE a.ConfirmedUtc IS NOT NULL AND (
                (a.PersonId=$from AND coalesce(redirect.TargetPersonId,rejection.PersonId)=$to) OR
                (a.PersonId=$to AND coalesce(redirect.TargetPersonId,rejection.PersonId)=$from))
            ORDER BY a.PersonAssociationId,rejection.PersonId
            """, [("$from", Bytes(source)), ("$to", Bytes(target))]);

    /// <summary>Encodes SQLite rows in stable order without converting binary identifiers to database strings.</summary>
    private static JournalValue[][] ReadRows(SqliteConnection db, SqliteTransaction tx, string sql,
        IEnumerable<(string, object?)> keys)
    {
        using var command = Command(db, tx, sql, keys);
        using var rows = command.ExecuteReader();
        var result = new List<JournalValue[]>();
        while (rows.Read())
        {
            var fields = new JournalValue[rows.FieldCount];
            for (int i = 0; i < fields.Length; i++)
                fields[i] = rows.GetValue(i) switch
                {
                    DBNull => new(),
                    byte[] blob => new(Blob: blob),
                    long number => new(Integer: number),
                    string text => new(Text: text),
                    double real => new(Real: real),
                    _ => throw new InvalidDataException("Type inattendu dans le journal des personnes.")
                };
            result.Add(fields);
        }
        return result.ToArray();
    }

    /// <summary>Produces a deterministic optimistic token for the persisted state.</summary>
    private static byte[] Fingerprint(RelationshipSnapshot snapshot) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot));

    /// <summary>Returns the distinct photographs that need their derived FTS text refreshed.</summary>
    private static IEnumerable<Guid> AffectedPhotos(RelationshipSnapshot snapshot) =>
        snapshot.Associations.Select(row => Id(row[2].Blob!)).Distinct();

    /// <summary>Records the full pre-operation data and the exact verified post-operation fingerprint.</summary>
    private Guid RecordRelationshipOperation(SqliteConnection db, SqliteTransaction tx, Guid source, Guid target,
        bool split, RelationshipSnapshot before)
    {
        var operation = identifiers.Next();
        Execute(db, tx, "INSERT INTO PersonOperation VALUES($id,$source,$target,$kind,$now,$before,$after,NULL)",
            ("$id", Bytes(operation)), ("$source", Bytes(source)), ("$target", Bytes(target)), ("$kind", split ? 1 : 0),
            ("$now", Now()), ("$before", JsonSerializer.Serialize(before)),
            ("$after", Fingerprint(CaptureRelationship(db, tx, source, target, before.Grouping is not null))));
        return operation;
    }

    /// <summary>Converts a journal row to typed SQLite parameters.</summary>
    private static (string Name, object? Value)[] BindRow(JournalValue[] row) =>
        row.Select((value, i) => ($"${i}", value.Value)).ToArray();

    /// <summary>Reinserts previously captured rows of a fixed internal table during an exact undo.</summary>
    private static void RestoreRows(SqliteConnection db, SqliteTransaction tx, string table,
        JournalValue[][] rows, CancellationToken token)
    {
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var parameters = BindRow(row);
            Execute(db, tx, $"INSERT INTO {table} VALUES({string.Join(',', parameters.Select(p => p.Name))})", parameters);
        }
    }
}
