using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.FaceRecognition;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    private enum GroupingKind { Founder, Solid, Fragile }
    private sealed record GroupOwner(Guid Person, bool Human, bool HumanConflict, bool HasCurrentOccurrence, Guid? OriginalPerson, string? Policy, GroupingKind? Kind, GroupEvidence? Evidence, Guid Photo);
    private sealed record GroupReference(Guid Person, SimilarityOccurrence Occurrence, bool Anchor,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        double? Cosine = null)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public int? Rank { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? Best { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? SelectedAnchor { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? HumanAnchor { get; init; }
    }
    private sealed record GroupEvidence(Guid Catalog, Guid Provider, long Generation, SimilarityOccurrence Target,
        GroupReference[] References, double? Margin, string? Reason = null)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? Invalidated { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public AmbiguityCause? Causes { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public double? AnchorScore { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public GroupingKind? PreviousKind { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public double? PreviousAnchorScore { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public int? Format { get; init; }
    }
    private sealed record GroupPlan(Guid? Person, bool Create, GroupingKind? Kind, double? Score, GroupEvidence Evidence)
    {
        public bool Review { get; init; }
    }
    private sealed record GroupingState(long Epoch, Dictionary<Guid, GroupOwner> Owners, HashSet<(Guid Face, Guid Person)> Rejected,
        long AvailableFaces, Dictionary<Guid, (string? Name, bool Unknown)> Identities);

    /// <summary>Groups current persisted embeddings without opening photos or an inference session.</summary>
    public PersonGroupingReport GroupPeople(PersonGroupingPolicy policy, CancellationToken token = default) =>
        GroupPeople(policy, token, null);

    /// <summary>Allows deterministic tests to write after a photograph's decisions were prepared.</summary>
    internal PersonGroupingReport GroupPeople(PersonGroupingPolicy policy, CancellationToken token, Action? beforePublish) =>
        GroupPeopleCore(policy, null, null, token, beforePublish);

    /// <summary>Restricts new decisions to captured photographs while retaining references from the whole catalog.</summary>
    public PersonGroupingReport GroupPeople(PersonGroupingPolicy policy, IReadOnlySet<Guid> photographs,
        IProgress<PersonGroupingProgress>? progress, CancellationToken token = default) =>
        GroupPeopleCore(policy, photographs, progress, token, null);

    /// <summary>Uses the shared grouping algorithm for full and scoped campaigns.</summary>
    private PersonGroupingReport GroupPeopleCore(PersonGroupingPolicy policy, IReadOnlySet<Guid>? photographs,
        IProgress<PersonGroupingProgress>? progress, CancellationToken token, Action? beforePublish)
    {
        ArgumentNullException.ThrowIfNull(policy);
        policy.Validate();
        var canonical = SerializeGroupingPolicy(policy);
        var priorPolicy = SerializeGroupingPolicy(policy, 2);
        var scoringPolicies = CompatiblePolicies(policy);
        long started = Stopwatch.GetTimestamp();
        GroupingState? state = null;
        progress?.Report(new("Instantané", 0, null, 0, 0, 0, 0, 0));
        var snapshot = ReadFaceSimilaritySnapshot(policy.ProviderIdentity, token, null,
            captureRelated: (db, tx) => state = ReadGroupingState(db, tx, photographs));
        double snapshotMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        started = Stopwatch.GetTimestamp();
        var observed = state!;
        progress?.Report(new("Validation des références", 0, null, 0, 0, 0, 0, 0));
        var validity = new GroupingValidity(snapshot, observed.Owners, scoringPolicies);
        var references = ResolveGroupingReferences(snapshot, observed.Owners, validity);
        int humanReferences = references.Count(r => observed.Owners[r.Occurrence.FaceOccurrenceId].Human);
        int founderReferences = references.Count(r => r.Anchor) - humanReferences;
        var anchored = references.Where(reference => reference.Anchor).Select(reference => reference.Person).ToHashSet();
        int initialReferences = references.Count(r => anchored.Contains(r.Person));
        HashSet<Guid> unavailablePeople = [];
        Dictionary<Guid, GroupingBlocker> unavailable = [];
        var referenceCounts = references.GroupBy(r => r.Person).ToDictionary(g => g.Key, g => g.Count());
        HashSet<Guid> deferredFaces = [];
        int withoutOccurrence = 0, withoutEmbedding = 0, withoutAnchor = 0;
        foreach (var person in observed.Owners.GroupBy(pair => pair.Value.Person))
        {
            if (anchored.Contains(person.Key)) continue;
            if (!person.Any(pair => pair.Value.HasCurrentOccurrence))
            {
                withoutOccurrence++;
                continue;
            }
            int usable = person.Count(pair => snapshot.FindOccurrence(pair.Key) is not null);
            if (usable == 0) withoutEmbedding++;
            else withoutAnchor++;
            unavailablePeople.Add(person.Key);
            var identity = observed.Identities[person.Key];
            string reason = usable == 0 ? "Aucune représentation exploitable" :
                person.Any(pair => pair.Value.HumanConflict) ? "Contradiction humaine" :
                person.Any(pair => pair.Value.Evidence?.Invalidated == true) ? "Preuve invalidée" :
                person.All(pair => pair.Value.Kind == GroupingKind.Fragile) ? "Associations fragiles uniquement" :
                person.Any(pair => pair.Value.OriginalPerson is Guid original && original != person.Key) ? "Propriétaire modifié" :
                "Aucun ancrage humain ou fondateur admissible";
            unavailable.Add(person.Key, new(person.Key, identity.Name, identity.Unknown,
                person.Count(pair => pair.Value.HasCurrentOccurrence), usable, referenceCounts.GetValueOrDefault(person.Key), reason));
        }
        double referenceMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var epoch = observed.Epoch;
        int created = 0, associated = 0, fragile = 0, ambiguous = 0, unchanged = 0, manual = 0, review = 0, conflicts = 0, invalidated = 0;
        long transactions = 0, comparisons = 0;
        int deferred = 0, incomplete = 0;
        double decisionMs = 0, publicationMs = 0;
        review = observed.Owners.Count(pair => !pair.Value.Human && (photographs is null || photographs.Contains(pair.Value.Photo)) && snapshot.FindOccurrence(pair.Key) is null);
        var targets = snapshot.Occurrences.Where(face => photographs is null || photographs.Contains(face.PhotographId))
            .OrderBy(face => face.PhotographId).ThenBy(face => face.FaceOccurrenceId).ToArray();
        int examined = 0;
        bool cancelled = false;
        try
        {
            foreach (var photo in targets.GroupBy(face => face.PhotographId))
            {
                token.ThrowIfCancellationRequested();
                started = Stopwatch.GetTimestamp();
                var staged = new List<GroupReference>();
                var plans = new List<GroupPlan>();
                foreach (var face in photo)
                {
                    if (observed.Owners.TryGetValue(face.FaceOccurrenceId, out var owner))
                    {
                        if (owner.Human) manual++;
                        else if (validity.IsCurrent(face.FaceOccurrenceId)) unchanged++;
                        else review++;
                        continue;
                    }
                    var plan = DecideGrouping(snapshot, policy, face, references.Concat(staged), observed.Rejected, unavailablePeople, token, ref comparisons);
                    plans.Add(plan);
                    if (plan.Person is { } person && plan.Kind is GroupingKind.Founder or GroupingKind.Solid)
                        staged.Add(new(person, face, plan.Kind == GroupingKind.Founder) { HumanAnchor = false });
                }
                decisionMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                examined += photo.Count();
                if (plans.Count == 0)
                {
                    progress?.Report(new("Regroupement", examined, targets.Length, created, associated, fragile, ambiguous, deferred));
                    continue;
                }
                beforePublish?.Invoke();
                started = Stopwatch.GetTimestamp();
                var outcome = PublishGroupingPhoto(snapshot, canonical, priorPolicy, epoch, plans, token);
                publicationMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (outcome.Conflict)
                {
                    conflicts += plans.Count;
                    if (outcome.Invalidated) invalidated += plans.Count;
                    break;
                }
                epoch = outcome.Epoch;
                if (outcome.Changed) transactions++;
                references.AddRange(staged);
                incomplete += plans.Count(plan => plan.Evidence.Reason == "IncompleteCreation");
                created += plans.Count(plan => plan.Create);
                associated += plans.Count(plan => plan.Kind is GroupingKind.Solid or GroupingKind.Fragile);
                fragile += plans.Count(plan => plan.Kind == GroupingKind.Fragile);
                ambiguous += plans.Count(plan => plan.Person is null && plan.Evidence.Reason is null);
                foreach (var plan in plans.Where(plan => plan.Evidence.Reason == "UnavailableReferences"))
                    deferredFaces.Add(plan.Evidence.Target.FaceOccurrenceId);
                deferred = deferredFaces.Count;
                progress?.Report(new("Regroupement", examined, targets.Length, created, associated, fragile, ambiguous, deferred));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { cancelled = true; }
        // A veto exempts the person only for that target. Count each effective pair once.
        var exempt = observed.Rejected.Where(pair => deferredFaces.Contains(pair.Face))
            .GroupBy(pair => pair.Person).ToDictionary(group => group.Key, group => group.Count());
        return new(policy, created, associated, fragile, ambiguous, manual, unchanged, review,
            checked((int)(observed.AvailableFaces - targets.Length)), conflicts, invalidated, transactions,
            snapshotMs, decisionMs, publicationMs, cancelled, observed.Owners.Values.Count(owner => owner.HumanConflict),
            unavailablePeople.Count + withoutOccurrence, deferred, referenceMs, withoutOccurrence, withoutEmbedding, withoutAnchor)
        {
            Comparisons = comparisons,
            IncompleteCreations = incomplete,
            CurrentOccurrences = observed.AvailableFaces,
            UsableRepresentations = targets.Length,
            AdmissibleReferences = initialReferences,
            AnchoredPeople = anchored.Count,
            HumanReferences = humanReferences,
            FounderReferences = founderReferences,
            SolidReferences = initialReferences - founderReferences - humanReferences,
            InvalidatedProofs = observed.Owners.Values.Count(owner => owner.Evidence?.Invalidated == true),
            Blockers = unavailable.Values.Where(item => exempt.GetValueOrDefault(item.PersonId) < deferred)
                .OrderBy(item => item.PersonId).ToArray()
        };
    }

    /// <summary>Accepts only known policy encodings with identical scoring parameters.</summary>
    private static Dictionary<string, int> CompatiblePolicies(PersonGroupingPolicy policy)
    {
        Dictionary<string, int> accepted = new(StringComparer.Ordinal);
        for (int version = 2; version <= PersonGroupingPolicy.AlgorithmVersion; version++)
        {
            accepted.Add(SerializeGroupingPolicy(policy with { AllowNewPeopleWithoutReferences = true }, version), version);
            accepted.Add(SerializeGroupingPolicy(policy with { AllowNewPeopleWithoutReferences = false }, version), version);
        }
        accepted.Add(JsonSerializer.Serialize(new
        {
            Version = 2, Policy = new { policy.ProviderIdentity, policy.AdmissionThreshold,
                policy.ReliableReferenceThreshold, policy.MinimumCandidateMargin }
        }), 2);
        return accepted;
    }

    /// <summary>Records the full effective policy, including the fallback used for unassigned faces.</summary>
    private static string SerializeGroupingPolicy(PersonGroupingPolicy policy, int version = PersonGroupingPolicy.AlgorithmVersion) =>
        JsonSerializer.Serialize(new { Version = version, Policy = policy });

    /// <summary>Loads ownership, the write fence and redirect-aware rejections in the same vector snapshot.</summary>
    private static GroupingState ReadGroupingState(SqliteConnection db, SqliteTransaction tx, IReadOnlySet<Guid>? photographs)
    {
        long epoch = Long(db, tx, "SELECT Epoch FROM GroupingEpoch WHERE Singleton=1");
        Dictionary<Guid, GroupOwner> owners = [];
        using (var command = Command(db, tx, $"""
            SELECT a.FaceOccurrenceId,a.PersonId,a.ConfirmedUtc IS NOT NULL,
                ({HumanGroupingConflict}),
                p.CurrentDetectionId IS o.DetectionId AND o.IsIgnored=0,
                d.OriginalPersonId,d.Policy,d.Kind,d.Evidence,o.PhotographId,
                CASE WHEN d.Kind IS NULL THEN 0 ELSE ValidDecision(d.Evidence,d.Policy,d.OriginalPersonId,d.RecognitionProviderId,
                    a.FaceOccurrenceId,d.ProcessingVersionId,d.Kind,d.Similarity,
                    (SELECT TechnicalIdentity FROM RecognitionProvider WHERE RecognitionProviderId=d.RecognitionProviderId)) END
            FROM PersonAssociation a JOIN FaceOccurrence o ON o.FaceOccurrenceId=a.FaceOccurrenceId
            JOIN Photograph p ON p.PhotographId=a.PhotographId LEFT JOIN AutomaticAssociationDecision d USING(PersonAssociationId)
            WHERE a.FaceOccurrenceId IS NOT NULL
            """, []))
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                owners.Add(Id((byte[])rows[0]), new(Id((byte[])rows[1]), rows.GetBoolean(2), rows.GetBoolean(3), rows.GetBoolean(4), OptionalId(rows, 5), Text(rows, 6),
                    rows.IsDBNull(7) ? null : (GroupingKind)rows.GetInt32(7),
                    rows.IsDBNull(8) ? null : ReadProof(rows.GetString(8)) is { } proof ?
                        rows.GetBoolean(10) ? proof : proof with { Invalidated = true } : null, Id((byte[])rows[9])));

        HashSet<(Guid, Guid)> rejected = [];
        using (var command = Command(db, tx, """
            SELECT r.FaceOccurrenceId,coalesce(m.TargetPersonId,r.PersonId)
            FROM GroupingRejection r LEFT JOIN PersonMerge m ON r.PersonId=m.SourcePersonId
            """, []))
        using (var rows = command.ExecuteReader())
            while (rows.Read()) rejected.Add((Id((byte[])rows[0]), Id((byte[])rows[1])));
        Dictionary<Guid, (string? Name, bool Unknown)> identities = [];
        using (var command = Command(db, tx, """
            SELECT p.PersonId,n.DisplayName,l.PersonId IS NOT NULL FROM Person p
            LEFT JOIN PersonName n ON n.PersonId=p.PersonId AND n.IsPrimary=1
            LEFT JOIN PersonLifecycle l ON l.PersonId=p.PersonId
            """, []))
        using (var rows = command.ExecuteReader())
            while (rows.Read()) identities.Add(Id((byte[])rows[0]), (Text(rows, 1), rows.GetBoolean(2)));
        const string count = "SELECT count(*) FROM FaceOccurrence o JOIN Photograph p USING(PhotographId) WHERE " + CurrentRecognitionFace;
        return new(epoch, owners, rejected, photographs is null ? Long(db, tx, count) :
            Long(db, tx, count + " AND o.PhotographId IN (SELECT unhex(value,'-') FROM json_each($scope))",
                ("$scope", JsonSerializer.Serialize(photographs))), identities);
    }

    /// <summary>Admits current manual and founder anchors and solid references with current recorded evidence.</summary>
    private static List<GroupReference> ResolveGroupingReferences(FaceSimilaritySnapshot snapshot, Dictionary<Guid, GroupOwner> owners,
        GroupingValidity validity) =>
        snapshot.Occurrences.Where(face => owners.TryGetValue(face.FaceOccurrenceId, out var owner) &&
            (owner.Human || owner.Kind is GroupingKind.Founder or GroupingKind.Solid) && validity.IsCurrent(face.FaceOccurrenceId))
            .OrderBy(face => face.FaceOccurrenceId).Select(face =>
            {
                var owner = owners[face.FaceOccurrenceId];
                return new GroupReference(owner.Person, face, owner.Human || owner.Kind == GroupingKind.Founder)
                { HumanAnchor = owner.Human };
            }).ToList();

    /// <summary>Rejects malformed data before following any proof edges.</summary>
    private static GroupEvidence? ReadProof(string json)
    {
        try
        {
            var proof = JsonSerializer.Deserialize<GroupEvidence>(json);
            return proof is { Target: not null, References: not null } &&
                proof.References.All(r => r?.Occurrence != null) ? proof : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Checks stored scores and roles without interpreting cosine as confidence.</summary>
    private static bool HasDecisionRoles(GroupEvidence proof, Guid winner, double? similarity, GroupingKind kind, PersonGroupingPolicy policy)
    {
        if (proof.Format != 1 || proof.References.Length is < 1 or > 4 || proof.AnchorScore is not double score ||
            !double.IsFinite(score) || score < policy.AdmissionThreshold) return false;
        foreach (var r in proof.References)
            if (r.Rank is not (1 or 2) || (r.Rank == 1) != (r.Person == winner) ||
                r.HumanAnchor is null || r.Cosine is not double cosine || !double.IsFinite(cosine) || cosine is < -1 or > 1 ||
                r.Occurrence.FaceOccurrenceId == proof.Target.FaceOccurrenceId || r.HumanAnchor == true && !r.Anchor ||
                r.SelectedAnchor == true && !r.Anchor || r.Best != true && r.SelectedAnchor != true)
                return false;
        var groups = proof.References.GroupBy(r => r.Person).OrderBy(g => g.First().Rank).ToArray();
        if (groups.Length != (proof.Margin.HasValue ? 2 : 1) || groups[0].Key != winner ||
            groups.Any(g => g.Count(r => r.Best == true) != 1 || g.Count(r => r.SelectedAnchor == true) != 1 ||
                g.Single(r => r.Best == true).Cosine < g.Single(r => r.SelectedAnchor == true).Cosine)) return false;
        double best = groups[0].Single(r => r.Best == true).Cosine!.Value;
        if (best != similarity || score != groups[0].Single(r => r.SelectedAnchor == true).Cosine ||
            (kind == GroupingKind.Solid) != (score >= policy.ReliableReferenceThreshold)) return false;
        return proof.Margin is null || proof.Margin > 0 && proof.Margin >= policy.MinimumCandidateMargin &&
            proof.Margin == best - groups[1].Single(r => r.Best == true).Cosine;
    }

    /// <summary>Shares the persisted decision contract between SQLite projections and the snapshot reader.</summary>
    private bool ValidDecision(string json, string settings, byte[] person, byte[] provider, byte[] face,
        byte[] version, long kind, double? similarity, string identity)
    {
        if (ReadProof(json) is not { Invalidated: not true } proof || proof.Catalog != CatalogId ||
            proof.Provider != Id(provider) || proof.Target.FaceOccurrenceId != Id(face) ||
            proof.Target.ProcessingVersionId != Id(version)) return false;
        try
        {
            using var document = JsonDocument.Parse(settings);
            var root = document.RootElement;
            if (!root.TryGetProperty("Version", out var value) || !value.TryGetInt32(out int algorithm)) return false;
            if (algorithm == 2) return proof.Format == null;
            if (algorithm != 3 || proof.Format != 1 || !root.TryGetProperty("Policy", out var parameters) ||
                parameters.Deserialize<PersonGroupingPolicy>() is not { } policy || policy.ProviderIdentity != identity) return false;
            policy.Validate();
            return settings == SerializeGroupingPolicy(policy) && (kind == 0 ? proof.References.Length == 0 :
                HasDecisionRoles(proof, Id(person), similarity, (GroupingKind)kind, policy));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { return false; }
    }

    /// <summary>Evaluates positive and competing proof dependencies once per campaign, conservatively rejecting long paths and cycles.</summary>
    private sealed class GroupingValidity(FaceSimilaritySnapshot snapshot, Dictionary<Guid, GroupOwner> owners, Dictionary<string, int> scoringPolicies)
    {
        private readonly Dictionary<Guid, bool> results = [];

        /// <summary>Visits each reachable association once and rejects cycles without recursive stack growth.</summary>
        public bool IsCurrent(Guid face)
        {
            if (results.TryGetValue(face, out bool known)) return known;
            var work = new Stack<(Guid Face, Guid[]? Dependencies)>();
            var visiting = new HashSet<Guid>();
            work.Push((face, null));
            while (work.TryPop(out var entry))
            {
                if (entry.Dependencies is { } dependencies)
                {
                    results[entry.Face] = dependencies.All(id => results.GetValueOrDefault(id));
                    visiting.Remove(entry.Face);
                }
                else if (!results.ContainsKey(entry.Face))
                {
                    var direct = ReadDependencies(entry.Face);
                    if (direct is null || !visiting.Add(entry.Face))
                    {
                        results[entry.Face] = false;
                        continue;
                    }
                    work.Push((entry.Face, direct));
                    foreach (var id in direct) work.Push((id, null));
                }
            }
            return results[face];
        }

        /// <summary>Accepts a recalculated founder only for the same provider, face, content and orientation.</summary>
        private Guid[]? ReadDependencies(Guid face)
        {
            if (!owners.TryGetValue(face, out var owner) || snapshot.FindOccurrence(face) is not { } current)
                return null;
            if (owner.Human) return owner.HumanConflict ? null : [];
            if (owner.Evidence is not { Invalidated: not true } evidence || evidence.Catalog != snapshot.CatalogId || evidence.Provider != snapshot.ProviderId)
                return null;
            if (owner.Kind == GroupingKind.Founder)
                return owner.Person == owner.OriginalPerson &&
                    (evidence.Target with { ProcessingVersionId = current.ProcessingVersionId }) == current ? [] : null;
            if (owner.Policy is null || !scoringPolicies.TryGetValue(owner.Policy, out int version) || evidence.Generation != snapshot.PurgeGeneration || evidence.Target != current ||
                evidence.References.Length == 0)
                return null;

            if (owner.Person != owner.OriginalPerson || evidence.Format != (version == 3 ? 1 : (int?)null))
                return null;
            // Both the winning evidence and the competing evidence used for the margin must remain valid.
            foreach (var reference in evidence.References)
            {
                var id = reference.Occurrence.FaceOccurrenceId;
                if (!owners.TryGetValue(id, out var dependency) || dependency.Person != reference.Person ||
                    !(dependency.Human || dependency.Kind is GroupingKind.Solid or GroupingKind.Founder) ||
                    snapshot.FindOccurrence(id) != reference.Occurrence ||
                    (reference.HumanAnchor == true && !dependency.Human) ||
                    (reference.Anchor && !dependency.Human && dependency.Kind != GroupingKind.Founder))
                    return null;
            }
            return evidence.References.Select(reference => reference.Occurrence.FaceOccurrenceId).Distinct().ToArray();
        }
    }

    /// <summary>Uses the occurrence key only to make an exact score tie reproducible.</summary>
    private static bool Better(GroupReference next, double score, GroupReference? current, double previous) =>
        current is null || score > previous || score == previous &&
            next.Occurrence.FaceOccurrenceId.CompareTo(current.Occurrence.FaceOccurrenceId) < 0;

    /// <summary>Ranks distinct people by their strongest score and checks stable anchors to limit drift.</summary>
    private GroupPlan DecideGrouping(FaceSimilaritySnapshot snapshot, PersonGroupingPolicy policy, SimilarityOccurrence face,
        IEnumerable<GroupReference> references, HashSet<(Guid Face, Guid Person)> rejected,
        HashSet<Guid> unavailablePeople, CancellationToken token, ref long comparisons, bool create = true)
    {
        var eligible = references.Where(reference => !rejected.Contains((face.FaceOccurrenceId, reference.Person)))
            .GroupBy(reference => reference.Person);
        var candidates = new List<(Guid Person, GroupReference Best, GroupReference Anchor, double Score, double AnchorScore)>();
        foreach (var group in eligible)
        {
            token.ThrowIfCancellationRequested();
            GroupReference? anchor = null, bestReference = null;
            double anchorScore = double.NegativeInfinity, highest = double.NegativeInfinity;
            foreach (var reference in group)
            {
                token.ThrowIfCancellationRequested();
                comparisons++;
                double score = snapshot.Compare(face.FaceOccurrenceId, reference.Occurrence.FaceOccurrenceId);
                if (Better(reference, score, bestReference, highest)) (bestReference, highest) = (reference, score);
                if (!reference.Anchor) continue;
                // Human support takes priority. A founder still participates in the raw comparison.
                if (anchor?.HumanAnchor == true && reference.HumanAnchor != true) continue;
                if (reference.HumanAnchor == true && anchor?.HumanAnchor != true || Better(reference, score, anchor, anchorScore))
                    (anchor, anchorScore) = (reference, score);
            }
            if (anchor is not null) candidates.Add((group.Key, bestReference!, anchor, highest, anchorScore));
        }
        var best = candidates.OrderByDescending(candidate => candidate.Score).ThenBy(candidate => candidate.Person).Take(2).ToArray();
        GroupEvidence Evidence(GroupReference[] used, double? margin) =>
            new(snapshot.CatalogId, snapshot.ProviderId, snapshot.PurgeGeneration, face, used, margin) { Format = 1 };
        if (best.Length == 0 || best[0].Score < policy.AdmissionThreshold)
        {
            if (!create) return new(null, false, null, null, Evidence([], null));
            bool incomplete = unavailablePeople.Any(person => !rejected.Contains((face.FaceOccurrenceId, person)));
            if (!policy.AllowNewPeopleWithoutReferences && incomplete)
                return new(null, false, null, null, Evidence([], null) with { Reason = "UnavailableReferences" });
            return new(identifiers.Next(), true, GroupingKind.Founder, null, Evidence([], null) with { Reason = incomplete ? "IncompleteCreation" : null });
        }
        var first = best[0];
        double? difference = best.Length == 2 ? first.Score - best[1].Score : null;
        var evidenceReferences = best.SelectMany((candidate, index) => (GroupReference[])
        [
            candidate.Best with { Cosine = candidate.Score, Rank = index + 1, Best = true, SelectedAnchor = candidate.Best == candidate.Anchor },
            candidate.Anchor with { Cosine = candidate.AnchorScore, Rank = index + 1, Best = candidate.Best == candidate.Anchor, SelectedAnchor = true }
        ]).Distinct().ToArray();
        if (first.AnchorScore < policy.AdmissionThreshold || difference is { } margin && (margin == 0 || margin < policy.MinimumCandidateMargin))
        {
            var causes = first.AnchorScore < policy.AdmissionThreshold ? AmbiguityCause.Anchor : AmbiguityCause.None;
            if (difference == 0) causes |= AmbiguityCause.Tie;
            else if (difference < policy.MinimumCandidateMargin) causes |= AmbiguityCause.Margin;
            return new(null, false, null, null, Evidence(evidenceReferences, difference) with { Causes = causes });
        }
        bool solid = first.Score >= policy.ReliableReferenceThreshold && first.AnchorScore >= policy.ReliableReferenceThreshold;
        return new(first.Person, false, solid ? GroupingKind.Solid : GroupingKind.Fragile, first.Score, Evidence(evidenceReferences, difference) with { AnchorScore = first.AnchorScore });
    }

    /// <summary>Applies an entire photograph under a transactionally fenced snapshot.</summary>
    private (long Epoch, bool Changed, bool Conflict, bool Invalidated) PublishGroupingPhoto(FaceSimilaritySnapshot snapshot,
        string policy, string priorPolicy, long expectedEpoch, IReadOnlyList<GroupPlan> plans, CancellationToken token, HashSet<Guid>? lost = null) =>
        WritePeople<(long Epoch, bool Changed, bool Conflict, bool Invalidated)>((db, tx) =>
        {
            long currentEpoch = Long(db, tx, "SELECT Epoch FROM GroupingEpoch WHERE Singleton=1");
            bool invalidated = RequireRecognitionProvider(db, tx, snapshot.ProviderId) != snapshot.PurgeGeneration;
            if (snapshot.CatalogId != CatalogId || currentEpoch != expectedEpoch || invalidated)
                return (currentEpoch, false, true, invalidated);
            bool changed = false;
            foreach (var plan in plans)
            {
                token.ThrowIfCancellationRequested();
                changed |= WriteGroupingPlan(db, tx, snapshot.ProviderId, policy, priorPolicy, plan);
            }
            if (lost is { Count: > 0 }) RetireReviewDependencies(db, tx, lost, token);
            return (Long(db, tx, "SELECT Epoch FROM GroupingEpoch WHERE Singleton=1"), changed, false, false);
        }, _ => lost is { Count: > 0 } ? new(CatalogPeopleChangeKind.Association,
            plans.Select(p => p.Person).OfType<Guid>().Distinct().ToArray(), [plans[0].Evidence.Target.PhotographId],
            lost.Union(plans.Select(p => p.Evidence.Target.FaceOccurrenceId)).ToArray()) :
            new(CatalogPeopleChangeKind.Association, plans.Select(plan => plan.Person).OfType<Guid>().Distinct().ToArray(),
            [plans[0].Evidence.Target.PhotographId], plans.Select(plan => plan.Evidence.Target.FaceOccurrenceId).ToArray()), token,
            outcome => outcome.Changed);

    /// <summary>Retires an unassigned evaluation while preserving the previous evidence.</summary>
    private static void RetireGroupingAmbiguity(SqliteConnection db, SqliteTransaction tx, Guid face) =>
        Execute(db, tx, """
            UPDATE GroupingAmbiguity SET Evidence=json_remove(json_set(Evidence,'$.Retired',1),'$.ManualReview')
            WHERE FaceOccurrenceId=$face AND (json_extract(Evidence,'$.Retired') IS NULL OR json_extract(Evidence,'$.ManualReview')=1)
            """, ("$face", Bytes(face)));

    /// <summary>Persists ambiguity or atomically creates the effective link and its immutable evaluation.</summary>
    private bool WriteGroupingPlan(SqliteConnection db, SqliteTransaction tx, Guid provider, string policy, string priorPolicy, GroupPlan plan)
    {
        var face = plan.Evidence.Target;
        string evidence = JsonSerializer.Serialize(plan.Evidence);
        if (plan.Review) return UpdateReview(db, tx, plan, policy, evidence);
        if (plan.Person is not { } person)
        {
            // v10 omitted presentation fields. Compare the exact old payload, including versions,
            // order and margin. A retired or partially rejected evaluation must never match.
            var prior = plan.Evidence with
            {
                Format = null,
                References = plan.Evidence.References.Select(r => r with { HumanAnchor = null }).ToArray()
            };
            var legacy = prior with
            {
                Causes = null,
                References = plan.Evidence.References.Select(r => new GroupReference(r.Person, r.Occurrence, r.Anchor)).ToArray()
            };
            return Execute(db, tx, """
                INSERT INTO GroupingAmbiguity VALUES($face,$provider,$policy,$evidence,$now)
                ON CONFLICT(FaceOccurrenceId) DO UPDATE SET RecognitionProviderId=excluded.RecognitionProviderId,
                    Policy=excluded.Policy,Evidence=excluded.Evidence,EvaluatedUtc=excluded.EvaluatedUtc
                WHERE RecognitionProviderId<>excluded.RecognitionProviderId OR
                    NOT ((Policy=excluded.Policy AND Evidence=excluded.Evidence) OR
                         (Policy=$v2 AND Evidence IN ($legacy,$prior)))
                """, ("$face", Bytes(face.FaceOccurrenceId)), ("$provider", Bytes(provider)), ("$policy", policy), ("$evidence", evidence),
                ("$v2", priorPolicy),
                ("$prior", JsonSerializer.Serialize(prior)), ("$legacy", JsonSerializer.Serialize(legacy)), ("$now", Now())) != 0;
        }

        if (plan.Create)
            Execute(db, tx, "INSERT INTO Person(PersonId,CreatedUtc,ModifiedUtc) VALUES($id,$now,$now)",
                ("$id", Bytes(person)), ("$now", Now()));
        else RequirePerson(db, tx, person);
        Guid association = identifiers.Next();
        Execute(db, tx, """
            INSERT INTO PersonAssociation(PersonAssociationId,PersonId,PhotographId,FaceOccurrenceId,Origin,ConfirmedUtc,CreatedUtc,ModifiedUtc)
            VALUES($id,$person,$photo,$face,2,NULL,$now,$now)
            """, ("$id", Bytes(association)), ("$person", Bytes(person)), ("$photo", Bytes(face.PhotographId)),
            ("$face", Bytes(face.FaceOccurrenceId)), ("$now", Now()));
        Execute(db, tx, """
            INSERT INTO AutomaticAssociationDecision VALUES($association,$provider,$face,$person,$version,$policy,$kind,$score,NULL,$evidence,$now)
            """, ("$association", Bytes(association)), ("$provider", Bytes(provider)), ("$face", Bytes(face.FaceOccurrenceId)),
            ("$person", Bytes(person)), ("$version", Bytes(face.ProcessingVersionId)), ("$policy", policy), ("$kind", (int)plan.Kind!.Value),
            ("$score", plan.Score), ("$evidence", evidence), ("$now", Now()));
        RetireGroupingAmbiguity(db, tx, face.FaceOccurrenceId);
        return true;
    }
}
