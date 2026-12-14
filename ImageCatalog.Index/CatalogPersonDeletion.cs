using System.Text.Json;
using System.Text.Json.Nodes;
using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Collects all reverse edges before removing any redirect, including non-flattened chains.</summary>
    private static Guid[] IdentityFamily(SqliteConnection db, SqliteTransaction tx, Guid root) =>
        ReadRows(db, tx, """
            WITH RECURSIVE family(id) AS (
                SELECT $root UNION SELECT SourcePersonId FROM PersonMerge JOIN family ON TargetPersonId=id
            ) SELECT id FROM family ORDER BY id
            """, [("$root", Bytes(root))]).Select(row => Id(row[0].Blob!)).ToArray();

    /// <inheritdoc />
    public void DeletePerson(PersonStateReview review, CancellationToken token = default) =>
        WritePeople((db, tx) =>
        {
            token.ThrowIfCancellationRequested();
            var root = review.Person;
            var snapshot = CaptureRelationship(db, tx, root, root);
            if (ReviewState(db, tx, root, snapshot) != review) throw StaleObservation();
            var family = IdentityFamily(db, tx, root);
            var ids = family.ToHashSet();
            var photos = AffectedPhotos(snapshot).ToArray();
            var faces = snapshot.Associations.Where(row => row[3].Blob != null).Select(row => Id(row[3].Blob!)).ToHashSet();
            // Merges transfer every link. Never widen the displayed impact on a damaged catalog.
            foreach (var source in family.Where(id => id != root))
                if (Scalar(db, tx, "SELECT 1 FROM PersonAssociation WHERE PersonId=$id", ("$id", Bytes(source))) != null)
                    throw StaleObservation();

            foreach (var row in ReadRows(db, tx, "SELECT OperationId,BeforeJson FROM PersonOperation", []))
            {
                token.ThrowIfCancellationRequested();
                var journal = JsonSerializer.Deserialize<RelationshipSnapshot>(row[1].Text!) ?? throw StaleObservation();
                if (DependsOnFamily(journal, ids))
                    Execute(db, tx, "DELETE FROM PersonOperation WHERE OperationId=$id", ("$id", row[0].Blob));
            }
            RetireDeletedReferences(db, tx, ids, faces, token);
            foreach (var person in family)
            {
                token.ThrowIfCancellationRequested();
                var key = Bytes(person);
                Execute(db, tx, """
                    DELETE FROM PersonOperation WHERE SourcePersonId=$id OR TargetPersonId=$id;
                    DELETE FROM PersonMerge WHERE SourcePersonId=$id OR TargetPersonId=$id;
                    DELETE FROM GroupingRejection WHERE PersonId=$id;
                    DELETE FROM AutomaticAssociationDecision WHERE OriginalPersonId=$id OR PersonAssociationId IN
                        (SELECT PersonAssociationId FROM PersonAssociation WHERE PersonId=$id);
                    UPDATE Person SET RepresentativeFaceOccurrenceId=NULL WHERE PersonId=$id;
                    DELETE FROM PersonAssociation WHERE PersonId=$id;
                    """, ("$id", key));
            }
            foreach (var person in family.OrderBy(id => id == root))
                if (Execute(db, tx, "DELETE FROM Person WHERE PersonId=$id", ("$id", Bytes(person))) != 1)
                    throw StaleObservation();
            Execute(db, tx, "UPDATE GroupingEpoch SET Epoch=Epoch+1 WHERE Singleton=1");
            foreach (var photo in photos)
            {
                token.ThrowIfCancellationRequested();
                RefreshSearch(db, tx, photo);
            }
            return new CatalogPeopleChange(CatalogPeopleChangeKind.Identity, family, photos, faces.ToArray());
        }, change => change, token);

    /// <summary>Checks typed UUID columns, nested JSON evidence and hexadecimal conflict keys in old snapshots.</summary>
    private static bool DependsOnFamily(RelationshipSnapshot journal, HashSet<Guid> ids)
    {
        bool Owns(JournalValue field) => field.Blob is { } bytes && ids.Contains(Id(bytes));
        return journal.People.Any(row => Owns(row[0])) || journal.Names.Any(row => Owns(row[1])) ||
            journal.Associations.Any(row => Owns(row[1])) || journal.Redirects.Any(row => Owns(row[0]) || Owns(row[1])) ||
            journal.EncounteredHumanConflicts?.Any(row => Guid.TryParse(row[2].Text, out var person) && ids.Contains(person)) == true ||
            journal.Grouping is { } grouping && (grouping.Rejections.Any(row => Owns(row[1])) ||
                grouping.AutomaticProofs.Any(row => Owns(row[3]) ||
                    JsonSerializer.Deserialize<GroupEvidence>(row[9].Text!)!.References.Any(reference => ids.Contains(reference.Person))));
    }

    /// <summary>Walks reverse proof edges once per affected face, including competing dependencies.</summary>
    private static void ExpandLostReferences(Dictionary<Guid, List<Guid>> reverse, HashSet<Guid> lost)
    {
        var pending = new Queue<Guid>(lost);
        while (pending.TryDequeue(out var face))
            if (reverse.TryGetValue(face, out var children))
                foreach (var child in children)
                    if (lost.Add(child)) pending.Enqueue(child);
    }

    /// <summary>Propagates lost evidence through automatic references only. Human decisions terminate the chain.</summary>
    private static void RetireDeletedReferences(SqliteConnection db, SqliteTransaction tx, HashSet<Guid> ids,
        HashSet<Guid> lost, CancellationToken token)
    {
        var decisions = ReadRows(db, tx, """
            SELECT d.PersonAssociationId,d.OriginalPersonId,d.Evidence,a.FaceOccurrenceId,a.ConfirmedUtc
            FROM AutomaticAssociationDecision d LEFT JOIN PersonAssociation a USING(PersonAssociationId)
            """, []).Select(row => (Row: row, Proof: JsonSerializer.Deserialize<GroupEvidence>(row[2].Text!)!)).ToArray();
        var reverse = new Dictionary<Guid, List<Guid>>();
        foreach (var (row, proof) in decisions)
        {
            token.ThrowIfCancellationRequested();
            if (row[3].Blob is not { } bytes || row[4].Integer.HasValue) continue;
            var face = Id(bytes);
            if (ids.Contains(Id(row[1].Blob!)) || proof.References.Any(r => ids.Contains(r.Person))) lost.Add(face);
            foreach (var reference in proof.References)
            {
                var key = reference.Occurrence.FaceOccurrenceId;
                if (!reverse.TryGetValue(key, out var children)) reverse[key] = children = [];
                children.Add(face);
            }
        }
        ExpandLostReferences(reverse, lost);

        foreach (var (row, proof) in decisions)
        {
            token.ThrowIfCancellationRequested();
            if (ids.Contains(Id(row[1].Blob!)) || !proof.References.Any(r =>
                ids.Contains(r.Person) || lost.Contains(r.Occurrence.FaceOccurrenceId))) continue;
            Execute(db, tx, "UPDATE AutomaticAssociationDecision SET Evidence=$json WHERE PersonAssociationId=$id",
                ("$json", PruneEvidence(row[2].Text!, ids, false)), ("$id", row[0].Blob));
        }
        foreach (var row in ReadRows(db, tx, "SELECT FaceOccurrenceId,Evidence FROM GroupingAmbiguity", []))
        {
            token.ThrowIfCancellationRequested();
            var proof = JsonSerializer.Deserialize<GroupEvidence>(row[1].Text!)!;
            if (!proof.References.Any(r => ids.Contains(r.Person) || lost.Contains(r.Occurrence.FaceOccurrenceId))) continue;
            Execute(db, tx, "UPDATE GroupingAmbiguity SET Evidence=$json WHERE FaceOccurrenceId=$id",
                ("$json", PruneEvidence(row[1].Text!, ids, true)), ("$id", row[0].Blob));
        }
    }

    /// <summary>Retains remaining scores and unknown evidence fields without retaining deleted candidate UUIDs.</summary>
    private static string PruneEvidence(string json, HashSet<Guid> ids, bool ambiguity)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        var references = node["References"]!.AsArray();
        int originalCount = references.Count;
        for (int i = references.Count - 1; i >= 0; --i)
            if (ids.Contains(references[i]!["Person"]!.GetValue<Guid>())) references.RemoveAt(i);
        node["Invalidated"] = true;
        if (ambiguity)
        {
            node["Retired"] = 1;
            if (references.Count != originalCount) node["CandidatesRemoved"] = true;
            // Keep the human review independent of technical freshness. Both the queue
            // and the transaction check remaining active, non-rejected candidates.
        }
        return node.ToJsonString();
    }
}
