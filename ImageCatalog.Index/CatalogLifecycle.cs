using System.Text.Json;
using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Reads classification in the caller's snapshot, separately from merge redirection.</summary>
    private static PersonState Lifecycle(SqliteConnection db, SqliteTransaction tx, Guid person) =>
        (PersonState)(long)(Scalar(db, tx, "SELECT State FROM PersonLifecycle WHERE PersonId=$id", ("$id", Bytes(person))) ?? 0L);

    /// <summary>Reads the exact impact before showing a destructive confirmation.</summary>
    public PersonStateReview ReviewPersonState(Guid person)
    {
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        return ReviewState(db, tx, person, CaptureRelationship(db, tx, person, person));
    }

    /// <summary>Includes the classification and the underlying relationships in the concurrency fence.</summary>
    private PersonStateReview ReviewState(SqliteConnection db, SqliteTransaction tx, Guid person, RelationshipSnapshot snapshot)
    {
        if (snapshot.People.Length != 1 || Scalar(db, tx, "SELECT 1 FROM PersonMerge WHERE SourcePersonId=$id",
            ("$id", Bytes(person))) is not null) throw StaleObservation();
        using var command = Command(db, tx, "SELECT State,ChangedUtc FROM PersonLifecycle WHERE PersonId=$id", [("$id", Bytes(person))]);
        using var row = command.ExecuteReader();
        var profile = BuildProfile(snapshot, person, out _, out var whole);
        bool found = row.Read();
        return new(CatalogId, person, found ? (PersonState)row.GetInt32(0) : PersonState.Active,
            snapshot.Associations.Length, AffectedPhotos(snapshot).Count(),
            Convert.ToHexString(Fingerprint(snapshot)) + "/" + (found ? row.GetInt64(1) : 0),
            snapshot.Associations.Count(link => link[5].Integer.HasValue), whole.Length,
            profile.HistoricalAssociations, snapshot.Redirects.Length);
    }

    /// <inheritdoc />
    public void ChangePersonState(PersonStateReview review, PersonState state, CancellationToken token = default) =>
        WritePeople<CatalogPeopleChange?>((db, tx) =>
        {
            token.ThrowIfCancellationRequested();
            var id = review.Person;
            var key = Bytes(id);
            var snapshot = CaptureRelationship(db, tx, id, id);
            if (ReviewState(db, tx, id, snapshot) != review || !Enum.IsDefined(state))
                throw StaleObservation();
            if (review.State == state) return null;
            if (review.State == PersonState.Deleted)
            {
                if (state != PersonState.Active) throw StaleObservation();
                (snapshot, state) = RestoreDeleted(db, tx, id, token);
            }
            Execute(db, tx, "DELETE FROM PersonLifecycle WHERE PersonId=$id", ("$id", key));
            if (state == PersonState.Deleted)
            {
                Execute(db, tx, """
                    INSERT INTO PersonLifecycle VALUES($id,2,$now,$old,$json,$hash)
                    """, ("$id", key), ("$now", Now()), ("$old", (int)review.State),
                    ("$json", JsonSerializer.Serialize(snapshot)), ("$hash", Fingerprint(snapshot)));
                Execute(db, tx, "UPDATE Person SET RepresentativeFaceOccurrenceId=NULL WHERE PersonId=$id", ("$id", key));
                Execute(db, tx, "DELETE FROM PersonAssociation WHERE PersonId=$id", ("$id", key));
            }
            else if (state == PersonState.Unknown)
                Execute(db, tx, "INSERT INTO PersonLifecycle(PersonId,State,ChangedUtc) VALUES($id,1,$now)", ("$id", key), ("$now", Now()));
            if (state != PersonState.Deleted && review.State != PersonState.Deleted)
                TouchPerson(db, tx, id);
            if (state == PersonState.Deleted || review.State == PersonState.Deleted)
            {
                Execute(db, tx, "UPDATE GroupingEpoch SET Epoch=Epoch+1 WHERE Singleton=1");
                foreach (var photo in AffectedPhotos(snapshot))
                {
                    token.ThrowIfCancellationRequested();
                    RefreshSearch(db, tx, photo);
                }
            }
            return new CatalogPeopleChange(CatalogPeopleChangeKind.Identity, [id], AffectedPhotos(snapshot).ToArray(),
                snapshot.Associations.Where(row => row[3].Blob != null).Select(row => Id(row[3].Blob!)).ToArray());
        }, change => change!, token, change => change != null);

    /// <summary>Restores exact rows tentatively and rolls back if any dependency has changed.</summary>
    private static (RelationshipSnapshot, PersonState) RestoreDeleted(SqliteConnection db, SqliteTransaction tx, Guid id, CancellationToken token)
    {
        RelationshipSnapshot saved;
        PersonState previous;
        byte[] expected;
        using (var command = Command(db, tx, "SELECT PreviousState,BeforeJson,BeforeHash FROM PersonLifecycle WHERE PersonId=$id AND State=2",
            [("$id", Bytes(id))]))
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) throw StaleObservation();
            previous = (PersonState)row.GetInt32(0);
            saved = JsonSerializer.Deserialize<RelationshipSnapshot>(row.GetString(1)) ?? throw StaleObservation();
            expected = (byte[])row[2];
        }
        if (!expected.AsSpan().SequenceEqual(Fingerprint(saved)) || saved.People.Length != 1 ||
            Id(saved.People[0][0].Blob!) != id || saved.Associations.Any(row => Id(row[1].Blob!) != id)) throw StaleObservation();
        try
        {
            RestoreRows(db, tx, "PersonAssociation", saved.Associations, token);
            Execute(db, tx, "UPDATE Person SET RepresentativeFaceOccurrenceId=$face WHERE PersonId=$id",
                ("$face", saved.People[0][2].Blob), ("$id", Bytes(id)));
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
            throw new InvalidOperationException("Restauration impossible. Des visages ont disparu ou ont été réaffectés.", error);
        }
        if (!expected.AsSpan().SequenceEqual(Fingerprint(CaptureRelationship(db, tx, id, id)))) throw StaleObservation();
        return (saved, previous);
    }

    /// <inheritdoc />
    public void AssignFaces(Guid target, IReadOnlyList<CatalogOccurrenceSummary> observed, CancellationToken token = default) =>
        WritePeople((db, tx) =>
        {
            if (observed.Count == 0 || observed.Any(face => face.CatalogId != CatalogId || face.IsIgnored || face.VerificationPending || !face.IsCurrent ||
                face.PersonId.HasValue != (face.Expectation != null) || face.Expectation is { } link &&
                (link.FaceOccurrenceId != face.FaceOccurrenceId || link.PersonId != face.PersonId || link.PersonAssociationId != face.AssociationId)))
                throw StaleObservation();
            ValidateFaces(db, tx, observed, token);
            var links = observed.Select(face => face.Expectation).OfType<PersonAssociationExpectation>().ToArray();
            ValidateAssociationChange(db, tx, new(new(CatalogId, CatalogPrefix), links, target), token);
            var moves = links.Where(link => link.PersonId != target).Select(link => link.PersonAssociationId).ToArray();
            if (moves.Length > 0) EditAssociations(db, tx, null, target, moves, token);
            return AttachFaces(db, tx, target, observed.Select(face => face.FaceOccurrenceId).ToArray()) || moves.Length > 0;
        }, _ => new(CatalogPeopleChangeKind.Association, observed.Select(face => face.PersonId).OfType<Guid>().Append(target).Distinct().ToArray(),
            observed.Select(face => face.PhotographId).Distinct().ToArray(), observed.Select(face => face.FaceOccurrenceId).ToArray()), token, changed => changed);
}
