using System.Security.Cryptography;
using System.Text.Json;
using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>Independent causes from the recorded policy and decision.</summary>
[Flags]
public enum AmbiguityCause { None = 0, Margin = 1, Tie = 2, Anchor = 4, Unavailable = 8, Unknown = 16 }

/// <summary>One actual comparison from the saved evidence, never a substitute representative.</summary>
public sealed record CandidateReference(Guid Occurrence, bool Anchor, double? Cosine, CatalogOccurrenceSummary? Face,
    Guid ProcessingVersion, bool? Best, bool Current);

/// <summary>One identity considered during the original decision.</summary>
public sealed record AmbiguousCandidate(Guid Person, string? Name, PersonState State, IReadOnlyList<CandidateReference> References,
    Guid? ActiveId, Guid? Portrait, int? Rank, bool Rejected);

/// <summary>Read-only comparison evidence and a token for the exact decision being reviewed.</summary>
public sealed record AmbiguityReview(Guid Catalog, CatalogOccurrenceSummary Target, string Version, double? Margin,
    PersonGroupingPolicy Policy, IReadOnlyList<AmbiguousCandidate> Candidates, DateTime EvaluatedUtc,
    Guid Provider, long Generation, int PolicyVersion, AmbiguityCause Causes)
{
    public bool Invalidated { get; init; }
    public bool CandidatesRemoved { get; init; }
    public bool ManualReview { get; init; }
    public bool CanResolve => Target.CanAssociate && (Target.AutomaticStatus == AutomaticFaceStatus.Ambiguous || ManualReview) &&
        Candidates.Any(c => c.Person == c.ActiveId && !c.Rejected);
    public double Admission => Policy.AdmissionThreshold;
    public double RequiredMargin => Policy.MinimumCandidateMargin;
    public bool Current => Target.PersonId is null && Target.AutomaticStatus is AutomaticFaceStatus.Ambiguous or AutomaticFaceStatus.ReferencesUnavailable;
}

/// <summary>Identifies the exact human veto, including its original pre-merge owner.</summary>
public sealed record FaceVeto(Guid Catalog, Guid Face, Guid Person, long Created, string? Name);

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
        var (json, policy, evaluated) = ReadEvaluation(db, tx, occurrence);
        using var saved = JsonDocument.Parse(json);
        bool manual = saved.RootElement.TryGetProperty("ManualReview", out var pending) && pending.GetInt32() == 1;
        var proof = JsonSerializer.Deserialize<GroupEvidence>(json) ?? throw StaleObservation();
        if (proof.Catalog != CatalogId || proof.Target.FaceOccurrenceId != occurrence) throw StaleObservation();
        using var document = JsonDocument.Parse(policy);
        var settings = document.RootElement.GetProperty("Policy").Deserialize<PersonGroupingPolicy>() ?? throw StaleObservation();
        var causes = proof.Causes ?? (proof.Reason == "UnavailableReferences" ? AmbiguityCause.Unavailable :
            proof.Margin == 0 ? AmbiguityCause.Tie : proof.Margin < settings.MinimumCandidateMargin ? AmbiguityCause.Margin : AmbiguityCause.Unknown);
        var candidates = proof.References.GroupBy(reference => reference.Person)
            .Select(group => ReadCandidate(db, tx, occurrence, proof, group)).ToArray();
        // The confirmation also belongs to the displayed names and classifications.
        var version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            json, policy, evaluated, target.ContentVersion, target.DetectionId, target.AutomaticStatus,
            identities = candidates.Select(item => new { item.Person, item.Name, item.State, item.ActiveId, item.Rejected })
        })));
        return new(CatalogId, target, version, proof.Margin, settings, candidates, new(evaluated, DateTimeKind.Utc),
            proof.Provider, proof.Generation, document.RootElement.GetProperty("Version").GetInt32(), causes)
        {
            ManualReview = manual,
            Invalidated = proof.Invalidated == true,
            CandidatesRemoved = saved.RootElement.TryGetProperty("CandidatesRemoved", out var removed) && removed.GetBoolean()
        };
    }

    /// <summary>Reads the recorded evidence and policy of the last ambiguous evaluation.</summary>
    private static (string Evidence, string Policy, long EvaluatedUtc) ReadEvaluation(SqliteConnection db, SqliteTransaction tx, Guid occurrence)
    {
        using var command = Command(db, tx, "SELECT Evidence,Policy,EvaluatedUtc FROM GroupingAmbiguity WHERE FaceOccurrenceId=$id",
            [("$id", Bytes(occurrence))]);
        using var row = command.ExecuteReader();
        if (!row.Read()) throw StaleObservation();
        return (row.GetString(0), row.GetString(1), row.GetInt64(2));
    }

    /// <summary>Resolves the current identity, portrait and rejection of a recorded candidate.</summary>
    private AmbiguousCandidate ReadCandidate(SqliteConnection db, SqliteTransaction tx, Guid occurrence, GroupEvidence proof,
        IGrouping<Guid, GroupReference> group)
    {
        var resolved = Scalar(db, tx, "SELECT TargetPersonId FROM PersonMerge WHERE SourcePersonId=$id",
            ("$id", Bytes(group.Key))) is byte[] redirect ? Id(redirect) : group.Key;
        var key = Bytes(resolved);
        var name = Scalar(db, tx, "SELECT DisplayName FROM PersonName WHERE PersonId=$id AND IsPrimary=1", ("$id", key)) as string;
        var state = Lifecycle(db, tx, resolved);
        var portrait = Scalar(db, tx, """
            SELECT coalesce(RepresentativeFaceOccurrenceId,(SELECT a.FaceOccurrenceId FROM PersonAssociation a
                JOIN FacePortrait b USING(FaceOccurrenceId) WHERE a.PersonId=$id ORDER BY a.CreatedUtc,a.FaceOccurrenceId LIMIT 1))
            FROM Person WHERE PersonId=$id
            """, ("$id", key)) as byte[];
        bool rejected = Scalar(db, tx, """
            SELECT 1 FROM GroupingRejection r LEFT JOIN PersonMerge m ON r.PersonId=m.SourcePersonId
            WHERE r.FaceOccurrenceId=$face AND coalesce(m.TargetPersonId,r.PersonId)=$person
            """, ("$face", Bytes(occurrence)), ("$person", key)) != null;
        var references = group.Select(reference => ReadReference(db, tx, proof, reference)).ToArray();
        return new(group.Key, name, state, references, resolved, portrait == null ? null : Id(portrait), group.First().Rank, rejected);
    }

    /// <summary>Reads a recorded reference and whether its face and representation are still the compared ones.</summary>
    private CandidateReference ReadReference(SqliteConnection db, SqliteTransaction tx, GroupEvidence proof, GroupReference reference)
    {
        var id = reference.Occurrence.FaceOccurrenceId;
        var face = ListOccurrences(db, tx, new(ExactOccurrence: id)).SingleOrDefault();
        bool valid = face is { IsIgnored: false, ValidationSource.VerifiedGeometry: true } && face.PersonId == reference.Person &&
            Scalar(db, tx, """
                SELECT 1 FROM RecognitionProcessing r JOIN RecognitionProvider rp USING(RecognitionProviderId)
                JOIN FaceOccurrence f USING(FaceOccurrenceId) JOIN Photograph p USING(PhotographId)
                WHERE r.FaceOccurrenceId=$id AND r.RecognitionProviderId=$provider AND rp.PurgeGeneration=$generation
                AND r.RecognitionProcessingVersionId=$version AND r.State=1 AND r.Representation IS NOT NULL
                AND r.ContentVersion=p.ContentVersion AND r.EffectiveOrientation=coalesce(p.Orientation,1)
                """, ("$id", Bytes(id)), ("$provider", Bytes(proof.Provider)), ("$generation", proof.Generation),
                ("$version", Bytes(reference.Occurrence.ProcessingVersionId))) != null;
        return new(id, reference.SelectedAnchor ?? reference.Anchor, reference.Cosine, face,
            reference.Occurrence.ProcessingVersionId, reference.Best, valid);
    }

    /// <summary>Lists persistent rejections independently of the most recent evaluation.</summary>
    public IReadOnlyList<FaceVeto> ListRejections(Guid face, Guid? active = null)
    {
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, """
            SELECT r.PersonId,r.CreatedUtc,n.DisplayName FROM GroupingRejection r
            LEFT JOIN PersonName n ON n.PersonId=r.PersonId AND n.IsPrimary=1
            LEFT JOIN PersonMerge m ON m.SourcePersonId=r.PersonId
            WHERE r.FaceOccurrenceId=$face AND ($active IS NULL OR coalesce(m.TargetPersonId,r.PersonId)=$active)
            ORDER BY r.CreatedUtc,r.PersonId
            """, [("$face", Bytes(face)), ("$active", active is Guid id ? Bytes(id) : null)]);
        using var row = cmd.ExecuteReader();
        List<FaceVeto> result = [];
        while (row.Read()) result.Add(new(CatalogId, face, Id((byte[])row[0]), row.GetInt64(1), row[2] as string));
        return result;
    }

    /// <summary>Withdraws one observed veto without accepting a candidate or running recognition.</summary>
    public void WithdrawRejection(FaceVeto veto, CancellationToken token = default, Guid? active = null) =>
        WritePeople((db, tx) =>
        {
            if (active is Guid destination && (Scalar(db, tx, "SELECT TargetPersonId FROM PersonMerge WHERE SourcePersonId=$id",
                ("$id", Bytes(veto.Person))) is byte[] redirect ? Id(redirect) : veto.Person) != destination)
                throw StaleObservation();
            if (veto.Catalog != CatalogId || Scalar(db, tx, """
                DELETE FROM GroupingRejection WHERE FaceOccurrenceId=$face AND PersonId=$person AND CreatedUtc=$created
                RETURNING PersonId
                """, ("$face", Bytes(veto.Face)), ("$person", Bytes(veto.Person)), ("$created", veto.Created)) is null)
                throw StaleObservation();
            return true;
        }, _ => new(CatalogPeopleChangeKind.Association, [veto.Person], [], [veto.Face]), token);

    /// <summary>Accepts or vetoes a reviewed candidate independently of automatic freshness after re-reading its persisted evidence.</summary>
    public void ResolveAmbiguity(AmbiguityReview review, Guid candidate, bool accept, CancellationToken token = default) =>
        WritePeople((db, tx) =>
        {
            token.ThrowIfCancellationRequested();
            var id = review.Target.FaceOccurrenceId;
            var current = ReadAmbiguity(db, tx, id);
            if (review.Catalog != CatalogId || current.Version != review.Version ||
                !current.CanResolve ||
                !current.Candidates.Any(item => item.Person == candidate && item.ActiveId == candidate && !item.Rejected)) throw StaleObservation();
            ValidateFaces(db, tx, [review.Target], token);
            RequirePerson(db, tx, candidate);
            if (accept) return AttachFaces(db, tx, candidate, [id]);
            Execute(db, tx, """
                INSERT INTO GroupingRejection VALUES($face,$person,$now)
                ON CONFLICT(FaceOccurrenceId,PersonId) DO UPDATE SET CreatedUtc=excluded.CreatedUtc
                """, ("$face", Bytes(id)), ("$person", Bytes(candidate)), ("$now", Now()));
            Execute(db, tx, """
                UPDATE GroupingAmbiguity SET Evidence=json_set(Evidence,'$.Retired',1,'$.ManualReview',1)
                WHERE FaceOccurrenceId=$face
                """, ("$face", Bytes(id)));
            return true;
        }, _ => new(CatalogPeopleChangeKind.Association, [candidate], [review.Target.PhotographId], [review.Target.FaceOccurrenceId]), token);
}
