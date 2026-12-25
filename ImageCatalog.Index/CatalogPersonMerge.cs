using System.Text.Json;
using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Follows absorbed identities with bounded cycle detection and without modifying them.</summary>
    public Guid ResolvePersonId(Guid personId)
    {
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        return ResolvePersonId(db, tx, personId);
    }

    /// <summary>Follows redirects inside the caller's consistent read snapshot.</summary>
    private static Guid ResolvePersonId(SqliteConnection db, SqliteTransaction tx, Guid personId)
    {
        var visited = new HashSet<Guid>();
        while (visited.Count < 256 && visited.Add(personId))
        {
            if (Scalar(db, tx, "SELECT TargetPersonId FROM PersonMerge WHERE SourcePersonId=$id",
                ("$id", Bytes(personId))) is byte[] target)
            {
                personId = Id(target);
                continue;
            }
            RequirePerson(db, tx, personId);
            return personId;
        }
        throw new InvalidDataException("Chaîne de fusions incohérente ou trop profonde.");
    }

    /// <summary>Captures the impacts of a merge in one read-only transaction.</summary>
    public PersonMergePreview PreviewPersonMerge(Guid source, Guid target)
    {
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        return DescribeMerge(db, tx, source, target);
    }

    /// <summary>Fences a reciprocal proposal in the same read snapshot as its ordinary merge preview.</summary>
    public PersonMergePreview PreviewConsolidation(PersonAnalysis analysis, Guid source, Guid target)
    {
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        if (analysis.Catalog != CatalogId || analysis.Interrupted ||
            !analysis.Suggestions.Any(p => !p.Correction && !p.Conflict &&
                ((p.Left.Person == source && p.Right.Person == target) || (p.Left.Person == target && p.Right.Person == source))) ||
            Long(db, tx, "SELECT Epoch FROM GroupingEpoch WHERE Singleton=1") != analysis.Epoch)
            throw StaleObservation();
        return DescribeMerge(db, tx, source, target) with { SuggestionEpoch = analysis.Epoch };
    }

    /// <summary>Revalidates the preview and commits an explicit merge with its exact undo snapshot.</summary>
    public Guid MergePeople(PersonMergePreview preview, PersonMergeDecisions decision, CancellationToken token) =>
        MergePeople(preview, decision, token, includeGrouping: true);

    /// <summary>Allows historical integration fixtures to produce an exact legacy journal.</summary>
    internal Guid MergePeople(PersonMergePreview preview, PersonMergeDecisions decision, CancellationToken token, bool includeGrouping) => WritePeople((db, tx) =>
    {
        token.ThrowIfCancellationRequested();
        if (preview.CatalogId != CatalogId || preview.CatalogPrefix != CatalogPrefix) throw StaleObservation();
        if (preview.SuggestionEpoch is long epoch && Long(db, tx, "SELECT Epoch FROM GroupingEpoch WHERE Singleton=1") != epoch)
            throw StaleObservation();
        var source = preview.Source.PersonId;
        var target = preview.Target.PersonId;
        var checkedPreview = DescribeMerge(db, tx, source, target);
        if (checkedPreview.Reference != preview.Reference || checkedPreview.SourceState != preview.SourceState ||
            checkedPreview.TargetState != preview.TargetState) throw StaleObservation();
        var before = CaptureRelationship(db, tx, source, target, includeGrouping);
        if (includeGrouping) before = before with { EncounteredHumanConflicts = CaptureEncounteredHumanConflicts(db, tx, source, target) };
        string? birth = Decide(checkedPreview.Source.BirthDate, checkedPreview.Target.BirthDate, decision.BirthDate);
        string? notes = Decide(checkedPreview.Source.Notes, checkedPreview.Target.Notes, decision.Notes, combine: true);
        var portrait = DecidePortrait(checkedPreview.Source.RepresentativeFaceOccurrenceId,
            checkedPreview.Target.RepresentativeFaceOccurrenceId, decision.Portrait);
        var from = Bytes(source);
        var to = Bytes(target);
        var chosenName = decision.PreferSourceName ? Scalar(db, tx,
            "SELECT PersonNameId FROM PersonName WHERE PersonId=$from AND IsPrimary=1", ("$from", from)) as byte[] : null;
        Execute(db, tx, "UPDATE Person SET RepresentativeFaceOccurrenceId=NULL WHERE PersonId=$from", ("$from", from));
        MoveAssociations(db, tx, from, to);
        MoveNames(db, tx, from, to, chosenName);
        Execute(db, tx, """
            UPDATE Person SET RepresentativeFaceOccurrenceId=$face,BirthDate=$birth,Notes=$notes,ModifiedUtc=$now WHERE PersonId=$to
            """, ("$to", to), ("$face", portrait is { } face ? Bytes(face) : null), ("$birth", birth), ("$notes", notes), ("$now", Now()));
        // Any historical shortcuts pointing to the source now reach the active destination in one hop.
        Execute(db, tx, "UPDATE PersonMerge SET TargetPersonId=$to WHERE TargetPersonId=$from", ("$from", from), ("$to", to));
        Execute(db, tx, "INSERT INTO PersonMerge VALUES($from,$to,$now)", ("$from", from), ("$to", to), ("$now", Now()));
        foreach (var id in AffectedPhotos(before))
        {
            token.ThrowIfCancellationRequested();
            RefreshSearch(db, tx, id);
        }
        var operation = RecordRelationshipOperation(db, tx, source, target, split: false, before);
        token.ThrowIfCancellationRequested();
        return operation;
    }, _ => new(CatalogPeopleChangeKind.Merge, [preview.Source.PersonId, preview.Target.PersonId], [], []), token);

    /// <summary>Requires an explicit choice when both people have a portrait.</summary>
    private static Guid? DecidePortrait(Guid? source, Guid? target, PersonMergeChoice? choice)
    {
        if (choice == PersonMergeChoice.Combine || source.HasValue && target.HasValue && choice is null)
            throw new InvalidOperationException("Choisissez le portrait à conserver.");
        return choice == PersonMergeChoice.Source ? source : target ?? source;
    }

    /// <summary>Moves every link, keeping a single link for a whole photograph and its applicable confirmation.</summary>
    private void MoveAssociations(SqliteConnection db, SqliteTransaction tx, byte[] from, byte[] to)
    {
        Execute(db, tx, """
            UPDATE PersonAssociation AS target SET ConfirmedContentVersion=(
                SELECT source.ConfirmedContentVersion FROM PersonAssociation source
                WHERE source.PersonId=$from AND source.PhotographId=target.PhotographId AND source.FaceOccurrenceId IS NULL
            ),ModifiedUtc=$now
            WHERE target.PersonId=$to AND target.FaceOccurrenceId IS NULL AND EXISTS(
                SELECT 1 FROM ApplicablePersonAssociation source
                WHERE source.PersonId=$from AND source.PhotographId=target.PhotographId AND source.FaceOccurrenceId IS NULL
            ) AND NOT EXISTS(SELECT 1 FROM ApplicablePersonAssociation a WHERE a.PersonAssociationId=target.PersonAssociationId)
            """, ("$from", from), ("$to", to), ("$now", Now()));
        Execute(db, tx, """
            DELETE FROM PersonAssociation AS source WHERE source.PersonId=$from AND source.FaceOccurrenceId IS NULL
                AND EXISTS (SELECT 1 FROM PersonAssociation target WHERE target.PersonId=$to
                    AND target.PhotographId=source.PhotographId AND target.FaceOccurrenceId IS NULL)
            """, ("$from", from), ("$to", to));
        Execute(db, tx, "UPDATE PersonAssociation SET PersonId=$to,ModifiedUtc=$now WHERE PersonId=$from",
            ("$from", from), ("$to", to), ("$now", Now()));
    }

    /// <summary>Moves the names without exact duplicates and keeps exactly one primary name.</summary>
    private static void MoveNames(SqliteConnection db, SqliteTransaction tx, byte[] from, byte[] to, byte[]? chosenName)
    {
        Execute(db, tx, """
            UPDATE PersonName SET IsPrimary=0,NameType=1 WHERE PersonId=$from AND IsPrimary=1
            AND EXISTS(SELECT 1 FROM PersonName WHERE PersonId=$to AND IsPrimary=1)
            """, ("$from", from), ("$to", to));
        Execute(db, tx, """
            DELETE FROM PersonName AS source WHERE source.PersonId=$from AND source.IsPrimary=0
            AND source.PersonNameId IS NOT $chosen AND EXISTS (SELECT 1 FROM PersonName target WHERE target.PersonId=$to
                AND target.DisplayName=source.DisplayName AND target.NameType=source.NameType
                AND target.FirstName IS source.FirstName AND target.LastName IS source.LastName
                AND target.ValidFrom IS source.ValidFrom AND target.ValidTo IS source.ValidTo)
            """, ("$from", from), ("$to", to), ("$chosen", chosenName));
        Execute(db, tx, "UPDATE PersonName SET PersonId=$to WHERE PersonId=$from", ("$from", from), ("$to", to));
        if (chosenName is not null)
        {
            Execute(db, tx, "UPDATE PersonName SET IsPrimary=0,NameType=1 WHERE PersonId=$id AND IsPrimary=1", ("$id", to));
            Execute(db, tx, "UPDATE PersonName SET IsPrimary=1,NameType=0 WHERE PersonNameId=$id", ("$id", chosenName));
        }
    }

    /// <summary>Compares all SQLite values, including blob contents rather than array identities.</summary>
    private static bool SameField(JournalValue a, JournalValue b) =>
        a.Blob is { } bytes ? b.Blob is not null && bytes.AsSpan().SequenceEqual(b.Blob) : a == b;

    /// <summary>Accepts only an exact invalidation or a coherent replacement produced by review.</summary>
    private bool TechnicalRefresh(SqliteConnection db, SqliteTransaction tx, JournalValue[] oldRow, JournalValue[] row, Guid target)
    {
        if (row.Length != 11 || oldRow.Length != 11 || !SameField(oldRow[0], row[0]) ||
            !SameField(oldRow[2], row[2]) || !SameField(oldRow[8], row[8]) ||
            ReadProof(row[9].Text!) is not { } proof || ReadProof(oldRow[9].Text!) is not { } prior)
            return false;
        if (proof.Invalidated == true)
        {
            string? expected = Scalar(db, tx, "SELECT json_set($old,'$.Invalidated',json('true'))",
                ("$old", oldRow[9].Text)) as string;
            return expected == row[9].Text && Enumerable.Range(0, 11).All(i => i == 9 || SameField(oldRow[i], row[i]));
        }
        if (row[6].Integer != (long)GroupingKind.Solid || Id(row[3].Blob!) != target ||
            row[10].Integer <= oldRow[10].Integer || proof.PreviousKind != (GroupingKind)oldRow[6].Integer!.Value ||
            proof.PreviousAnchorScore != prior.AnchorScore || proof.Format != 1 || proof.Reason != prior.Reason ||
            proof.Target.PhotographId != prior.Target.PhotographId || proof.Target.DetectionId != prior.Target.DetectionId)
            return false;
        return Long(db, tx, """
            SELECT count(*) FROM AutomaticAssociationDecision d JOIN PersonAssociation a USING(PersonAssociationId)
            JOIN RecognitionProvider rp USING(RecognitionProviderId)
            WHERE d.PersonAssociationId=$id AND a.ConfirmedUtc IS NULL AND a.PersonId=d.OriginalPersonId
                AND a.FaceOccurrenceId=d.OccurrenceId AND rp.PurgeGeneration=$generation
                AND ValidDecision(d.Evidence,d.Policy,d.OriginalPersonId,d.RecognitionProviderId,
                    d.OccurrenceId,d.ProcessingVersionId,d.Kind,d.Similarity,rp.TechnicalIdentity)
            """, ("$id", row[0].Blob), ("$generation", proof.Generation)) == 1;
    }

    /// <summary>Lists journal entries for an active or absorbed identity.</summary>
    public IReadOnlyList<PersonOperationSummary> PersonOperations(Guid person, int limit = 60)
    {
        ValidatePage(0, limit);
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, """
            SELECT OperationId,SourcePersonId,TargetPersonId,Kind,CreatedUtc,UndoneUtc
            FROM PersonOperation WHERE SourcePersonId=$id OR TargetPersonId=$id ORDER BY CreatedUtc DESC,OperationId DESC LIMIT $limit
            """, [("$id", Bytes(person)), ("$limit", limit)]);
        using var rows = cmd.ExecuteReader();
        var list = new List<PersonOperationSummary>();
        while (rows.Read())
            list.Add(new(Id((byte[])rows[0]), Id((byte[])rows[1]), Id((byte[])rows[2]), rows.GetBoolean(3), rows.GetInt64(4), !rows.IsDBNull(5)));
        return list;
    }

    /// <summary>Restores both pre-merge identities only when their complete post-merge state still matches.</summary>
    public void UndoPersonMerge(Guid operation, CancellationToken token = default) => WritePeople((db, tx) =>
    {
        token.ThrowIfCancellationRequested();
        var (source, target, json, expected) = ReadReversibleMerge(db, tx, operation);
        RequirePerson(db, tx, target);
        var before = JsonSerializer.Deserialize<RelationshipSnapshot>(json) ?? throw new InvalidDataException("Journal de fusion invalide.");
        if (before.Grouping is { Version: not 1 }) throw new InvalidDataException("Version de journal de regroupement inconnue.");
        var current = CaptureRelationship(db, tx, source, target, before.Grouping is not null);
        (current, var refreshed) = NormalizeProofs(db, tx, before, current, target);
        if (!expected.AsSpan().SequenceEqual(Fingerprint(current)))
            throw new InvalidOperationException("La fusion a été suivie de modifications. Corrigez les associations par scission ou réaffectation.");
        RestoreRelationship(db, tx, source, target, before, refreshed, token);
        foreach (var photo in AffectedPhotos(before))
        {
            token.ThrowIfCancellationRequested();
            RefreshSearch(db, tx, photo);
        }
        Execute(db, tx, "UPDATE PersonOperation SET UndoneUtc=$now WHERE OperationId=$id", ("$now", Now()), ("$id", Bytes(operation)));
        token.ThrowIfCancellationRequested();
        Guid[] changedPeople = new[] { source, target }.Concat(before.Redirects.Select(row => Id(row[0].Blob!))).Distinct().ToArray();
        Guid[] changedFaces = before.Associations.Where(row => row[3].Blob is not null).Select(row => Id(row[3].Blob!)).Distinct().ToArray();
        return new CatalogPeopleChange(CatalogPeopleChangeKind.MergeUndone, changedPeople, AffectedPhotos(before).ToArray(), changedFaces);
    }, change => change, token);

    /// <summary>Reads the journal entry of a merge that was not undone.</summary>
    private static (Guid Source, Guid Target, string Before, byte[] Expected) ReadReversibleMerge(SqliteConnection db, SqliteTransaction tx, Guid operation)
    {
        using var command = Command(db, tx, """
            SELECT SourcePersonId,TargetPersonId,BeforeJson,AfterHash FROM PersonOperation
            WHERE OperationId=$id AND Kind=0 AND UndoneUtc IS NULL
            """, [("$id", Bytes(operation))]);
        using var row = command.ExecuteReader();
        if (!row.Read()) throw new InvalidOperationException("Fusion réversible introuvable.");
        return (Id((byte[])row[0]), Id((byte[])row[1]), row.GetString(2), (byte[])row[3]);
    }

    /// <summary>Accepts the proofs refreshed by a review since the merge, which never edits technical proofs.</summary>
    /// <remarks>Only the proof rows are normalized. Every relationship, veto and applicability observation stays in the fingerprint.</remarks>
    /// <returns>The comparable snapshot and the faces whose proof was refreshed.</returns>
    private (RelationshipSnapshot Current, HashSet<Guid> Refreshed) NormalizeProofs(SqliteConnection db, SqliteTransaction tx,
        RelationshipSnapshot before, RelationshipSnapshot current, Guid target)
    {
        HashSet<Guid> refreshed = [];
        if (before.Grouping is not { } original || current.Grouping is not { } active ||
            active.AutomaticProofs.Length != original.AutomaticProofs.Length) return (current, refreshed);
        foreach (var (oldRow, newRow) in original.AutomaticProofs.Zip(active.AutomaticProofs))
        {
            if (oldRow.Length == newRow.Length && oldRow.Zip(newRow, SameField).All(equal => equal)) continue;
            if (!TechnicalRefresh(db, tx, oldRow, newRow, target))
                throw new InvalidOperationException("La preuve modifiée ne correspond pas à une réévaluation compatible.");
            refreshed.Add(Id(newRow[2].Blob!));
        }
        return (current with { Grouping = active with { AutomaticProofs = original.AutomaticProofs } }, refreshed);
    }

    /// <summary>Replaces the merged rows with the journaled ones.</summary>
    private static void RestoreRelationship(SqliteConnection db, SqliteTransaction tx, Guid source, Guid target,
        RelationshipSnapshot before, HashSet<Guid> refreshed, CancellationToken token)
    {
        var from = Bytes(source);
        var to = Bytes(target);
        Execute(db, tx, "UPDATE Person SET RepresentativeFaceOccurrenceId=NULL WHERE PersonId IN ($from,$to)", ("$from", from), ("$to", to));
        Execute(db, tx, "DELETE FROM PersonAssociation WHERE PersonId IN ($from,$to)", ("$from", from), ("$to", to));
        Execute(db, tx, "DELETE FROM PersonName WHERE PersonId IN ($from,$to)", ("$from", from), ("$to", to));
        Execute(db, tx, "DELETE FROM PersonMerge WHERE SourcePersonId IN ($from,$to) OR TargetPersonId IN ($from,$to)", ("$from", from), ("$to", to));
        RestoreRows(db, tx, "PersonAssociation", before.Associations, token);
        RestoreRows(db, tx, "PersonName", before.Names, token);
        RestoreRows(db, tx, "PersonMerge", before.Redirects, token);
        if (refreshed.Count > 0)
        {
            // Keep the latest scores, but never trust evidence evaluated under the merged ownership.
            RetireReviewDependencies(db, tx, refreshed, token);
            RetireDeletedReferences(db, tx, [], refreshed, token);
        }
        foreach (var person in before.People)
            Execute(db, tx, """
                UPDATE Person SET BirthDate=$1,RepresentativeFaceOccurrenceId=$2,Notes=$3,CreatedUtc=$4,ModifiedUtc=$5 WHERE PersonId=$0
                """, BindRow(person));
    }

    /// <summary>Applies an explicit value choice whenever two non-empty profile values disagree.</summary>
    private static string? Decide(string? source, string? target, PersonMergeChoice? choice, bool combine = false)
    {
        if (choice == PersonMergeChoice.Source) return source;
        if (choice == PersonMergeChoice.Target) return target;
        if (choice == PersonMergeChoice.Combine && combine) return string.Join("\n", new[] { target, source }.OfType<string>());
        if (choice is not null || source is not null && target is not null && source != target)
            throw new InvalidOperationException("Choisissez la valeur à conserver avant de fusionner.");
        return target ?? source;
    }

    /// <summary>Projects the captured identities and calculates distinct, overlapping and redundant links.</summary>
    private PersonMergePreview DescribeMerge(SqliteConnection db, SqliteTransaction tx, Guid source, Guid target)
    {
        if (source == target) throw new InvalidOperationException("Choisissez deux personnes distinctes.");
        RequirePerson(db, tx, source);
        RequirePerson(db, tx, target);
        var snapshot = CaptureRelationship(db, tx, source, target);
        var left = BuildProfile(snapshot, source, out var leftPhotos, out var leftWhole);
        var right = BuildProfile(snapshot, target, out var rightPhotos, out var rightWhole);
        return new(CatalogId, CatalogPrefix, left, right, leftPhotos.Intersect(rightPhotos).Count(),
            leftPhotos.Union(rightPhotos).Count(), leftWhole.Intersect(rightWhole).Count(),
            Convert.ToHexString(Fingerprint(snapshot))) { SourceState = Lifecycle(db, tx, source), TargetState = Lifecycle(db, tx, target) };
    }

    /// <summary>Builds a readable preview from exact underlying entity rows.</summary>
    private static PersonMergeProfile BuildProfile(RelationshipSnapshot data, Guid id, out Guid[] photos, out Guid[] whole)
    {
        var person = data.People.Single(row => Id(row[0].Blob!) == id);
        var names = data.Names.Where(row => Id(row[1].Blob!) == id).ToArray();
        var links = data.Associations.Where(row => Id(row[1].Blob!) == id).ToArray();
        var applicable = data.Dependencies.Where(row => row[1].Integer == 1).Select(row => Id(row[0].Blob!)).ToHashSet();
        photos = links.Select(row => Id(row[2].Blob!)).Distinct().ToArray();
        whole = links.Where(row => row[3].Blob is null).Select(row => Id(row[2].Blob!)).Distinct().ToArray();
        return new(id, names.FirstOrDefault(row => row[6].Integer == 1)?[4].Text, person[1].Text, person[3].Text,
            person[2].Blob is { } portrait ? Id(portrait) : null, names.Select(row => row[4].Text!).ToArray(),
            photos.Length, links.Count(row => row[3].Blob is not null), links.Count(row => !applicable.Contains(Id(row[0].Blob!))));
    }
}
