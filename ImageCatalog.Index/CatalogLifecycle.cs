using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Reads classification in the caller's snapshot, separately from merge redirection.</summary>
    private static PersonState Lifecycle(SqliteConnection db, SqliteTransaction tx, Guid person) =>
        (PersonState)(long)(Scalar(db, tx, "SELECT 1 FROM PersonLifecycle WHERE PersonId=$id", ("$id", Bytes(person))) ?? 0L);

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
        var family = IdentityFamily(db, tx, person);
        using var command = Command(db, tx, "SELECT 1,ChangedUtc FROM PersonLifecycle WHERE PersonId=$id", [("$id", Bytes(person))]);
        using var row = command.ExecuteReader();
        var profile = BuildProfile(snapshot, person, out _, out var whole);
        bool found = row.Read();
        return new(CatalogId, person, found ? (PersonState)row.GetInt32(0) : PersonState.Active,
            snapshot.Associations.Length, AffectedPhotos(snapshot).Count(),
            Convert.ToHexString(Fingerprint(snapshot)) + string.Concat(family) + "/" + (found ? row.GetInt64(1) : 0),
            snapshot.Associations.Count(link => link[5].Integer.HasValue), whole.Length,
            profile.HistoricalAssociations, family.Length - 1, profile.PrimaryName);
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
            if (state == PersonState.Unknown)
                Execute(db, tx, "INSERT INTO PersonLifecycle(PersonId,ChangedUtc) VALUES($id,$now)", ("$id", key), ("$now", Now()));
            else Execute(db, tx, "DELETE FROM PersonLifecycle WHERE PersonId=$id", ("$id", key));
            Execute(db, tx, "UPDATE GroupingEpoch SET Epoch=Epoch+1 WHERE Singleton=1");
            TouchPerson(db, tx, id);
            RefreshPersonSearch(db, tx, id);
            return new CatalogPeopleChange(CatalogPeopleChangeKind.Identity, [id], AffectedPhotos(snapshot).ToArray(),
                snapshot.Associations.Where(row => row[3].Blob != null).Select(row => Id(row[3].Blob!)).ToArray());
        }, change => change!, token, change => change != null);

    /// <inheritdoc />
    public void AssignFaces(Guid target, IReadOnlyList<CatalogOccurrenceSummary> observed, CancellationToken token = default) =>
        AssignObservedFaces(target, observed, null, token);

    /// <summary>Revalidates the reviewed suggestion inside the ordinary assignment transaction.</summary>
    public void AcceptCorrection(PersonAnalysis analysis, PersonProposal proposal, CatalogOccurrenceSummary observed, CancellationToken token)
    {
        if (analysis.Catalog != CatalogId || analysis.Interrupted || !proposal.Correction || !analysis.Suggestions.Contains(proposal) ||
            observed.FaceOccurrenceId != proposal.Left.Face || observed.PersonId != proposal.Left.Person || observed.IsHumanConfirmed)
            throw StaleObservation();
        AssignObservedFaces(proposal.Right.Person, [observed], analysis.Epoch, token);
    }

    /// <summary>Shares the same atomic transfer and veto rules for manual edits and proposed corrections.</summary>
    private void AssignObservedFaces(Guid target, IReadOnlyList<CatalogOccurrenceSummary> observed, long? epoch, CancellationToken token) =>
        WritePeople((db, tx) =>
        {
            if (epoch.HasValue && Long(db, tx, "SELECT Epoch FROM GroupingEpoch WHERE Singleton=1") != epoch)
                throw StaleObservation();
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
