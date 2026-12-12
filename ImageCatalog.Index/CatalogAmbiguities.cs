using System.Security.Cryptography;
using System.Text.Json;
using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>One actual comparison from the saved evidence, never a substitute representative.</summary>
public sealed record CandidateReference(Guid Occurrence, bool Anchor, double? Cosine, CatalogOccurrenceSummary? Face);

/// <summary>One identity considered during the original decision.</summary>
public sealed record AmbiguousCandidate(Guid Person, string? Name, PersonState State, IReadOnlyList<CandidateReference> References);

/// <summary>Read-only comparison evidence and a token for the exact decision being reviewed.</summary>
public sealed record AmbiguityReview(Guid Catalog, CatalogOccurrenceSummary Target, string Version, double? Margin,
    double Admission, double RequiredMargin, IReadOnlyList<AmbiguousCandidate> Candidates);

public sealed partial class CatalogStore
{
    /// <summary>Reads target, candidates and exact reference faces in the same read transaction.</summary>
    public AmbiguityReview ReadAmbiguity(Guid occurrence)
    {
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        return ReadAmbiguity(db, tx, occurrence);
    }

    /// <summary>Uses the gallery freshness predicate and preserves missing or historical reference identities.</summary>
    private AmbiguityReview ReadAmbiguity(SqliteConnection db, SqliteTransaction tx, Guid occurrence)
    {
        var target = ListOccurrences(db, tx, new(ExactOccurrence: occurrence)).SingleOrDefault() ?? throw StaleObservation();
        string json, policy;
        long evaluated;
        using (var command = Command(db, tx, "SELECT Evidence,Policy,EvaluatedUtc FROM GroupingAmbiguity WHERE FaceOccurrenceId=$id",
            [("$id", Bytes(occurrence))]))
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) throw StaleObservation();
            json = row.GetString(0);
            policy = row.GetString(1);
            evaluated = row.GetInt64(2);
        }
        var proof = JsonSerializer.Deserialize<GroupEvidence>(json) ?? throw StaleObservation();
        if (proof.Catalog != CatalogId || proof.Target.FaceOccurrenceId != occurrence) throw StaleObservation();
        using var document = JsonDocument.Parse(policy);
        var settings = document.RootElement.GetProperty("Policy");
        List<AmbiguousCandidate> candidates = [];
        foreach (var group in proof.References.GroupBy(reference => reference.Person))
        {
            var key = Bytes(group.Key);
            var name = Scalar(db, tx, "SELECT DisplayName FROM PersonName WHERE PersonId=$id AND IsPrimary=1", ("$id", key)) as string;
            var state = (PersonState)(long)(Scalar(db, tx, "SELECT State FROM PersonLifecycle WHERE PersonId=$id", ("$id", key)) ?? 0L);
            candidates.Add(new(group.Key, name, state, group.Select(reference =>
            {
                var id = reference.Occurrence.FaceOccurrenceId;
                return new CandidateReference(id, reference.Anchor, reference.Cosine,
                    ListOccurrences(db, tx, new(ExactOccurrence: id)).SingleOrDefault());
            }).ToArray()));
        }
        // The confirmation also belongs to the displayed names and classifications.
        var version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            json, policy, evaluated,
            identities = candidates.Select(item => new { item.Person, item.Name, item.State })
        })));
        return new(CatalogId, target, version, proof.Margin, settings.GetProperty("AdmissionThreshold").GetDouble(),
            settings.GetProperty("MinimumCandidateMargin").GetDouble(), candidates);
    }

    /// <summary>Accepts or vetoes only a still-current candidate after re-reading its persisted evidence.</summary>
    public void ResolveAmbiguity(AmbiguityReview review, Guid candidate, bool accept, CancellationToken token = default) =>
        WritePeople((db, tx) =>
        {
            token.ThrowIfCancellationRequested();
            var id = review.Target.FaceOccurrenceId;
            var current = ReadAmbiguity(db, tx, id);
            if (review.Catalog != CatalogId || current.Version != review.Version ||
                current.Target.AutomaticStatus != AutomaticFaceStatus.Ambiguous || !current.Target.CanAssociate ||
                !current.Candidates.Any(item => item.Person == candidate)) throw StaleObservation();
            RequirePerson(db, tx, candidate);
            if (accept) return AttachFaces(db, tx, candidate, [id]);
            Execute(db, tx, """
                INSERT INTO GroupingRejection VALUES($face,$person,$now)
                ON CONFLICT(FaceOccurrenceId,PersonId) DO UPDATE SET CreatedUtc=excluded.CreatedUtc
                """, ("$face", Bytes(id)), ("$person", Bytes(candidate)), ("$now", Now()));
            RetireGroupingAmbiguity(db, tx, id);
            return true;
        }, _ => new(CatalogPeopleChangeKind.Association, [candidate], [review.Target.PhotographId], [review.Target.FaceOccurrenceId]), token);
}
