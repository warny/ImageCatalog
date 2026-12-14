using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>Identifies one end of a proposed correction or consolidation without exporting display names.</summary>
public sealed record PersonEndpoint(Guid Person, Guid Face, int Count, bool Unknown, bool Human,
    [property: JsonIgnore] string? Name);

/// <summary>Reports direct observations only. No proposal authorizes a write.</summary>
public sealed record PersonProposal(PersonEndpoint Left, PersonEndpoint Right, double Score,
    double BestReferenceScore, int SupportingAnchors, bool Conflict, bool Correction);

/// <summary>Summarizes a scoped campaign and fences its short-lived proposals.</summary>
public sealed record PersonAnalysis(Guid Catalog, long Epoch, int Examined, int Promoted, int Flagged,
    long Comparisons, bool Interrupted, IReadOnlyList<PersonProposal> Suggestions)
{
    public int Propagated { get; init; }
    public int OutsideScope { get; init; }
    public int Abandoned { get; init; }
    public bool MayNeedAnotherReview { get; init; }
    public int IncompletePending { get; init; }
    public int IncompleteCompared { get; init; }
    public int IncompleteMatches { get; init; }
}

public sealed partial class CatalogStore
{
    /// <summary>Captures display information alongside the observations used for comparison.</summary>
    private static PersonEndpoint Endpoint(GroupingState state, Dictionary<Guid,int> counts, Guid face)
    {
        var owner = state.Owners[face];
        var identity = state.Identities[owner.Person];
        return new(owner.Person, face, counts[owner.Person], identity.Unknown, owner.Human, identity.Name);
    }

    /// <summary>Checks proposal freshness before opening the normal transactional editing workflow.</summary>
    public bool IsAnalysisCurrent(PersonAnalysis result)
    {
        using var db = Connect(readOnly: true);
        return result.Catalog == CatalogId && !result.Interrupted &&
            Long(db, null, "SELECT Epoch FROM GroupingEpoch WHERE Singleton=1") == result.Epoch;
    }

    /// <summary>Indexes automatic proof edges only. Human confirmations start independent paths.</summary>
    private sealed class ReviewGraph
    {
        private readonly Dictionary<Guid, List<Guid>> reverse = [];
        private readonly Dictionary<Guid, Guid[]> parents = [];

        /// <summary>Updates just the edges of a replaced decision.</summary>
        public void Replace(Guid face, GroupEvidence proof)
        {
            if (parents.TryGetValue(face, out var old))
                foreach (var id in old) reverse[id].Remove(face);
            parents[face] = proof.References.Select(r => r.Occurrence.FaceOccurrenceId).Distinct().ToArray();
            foreach (var id in parents[face])
            {
                if (!reverse.TryGetValue(id, out var list)) reverse[id] = list = [];
                list.Add(face);
            }
        }

        /// <summary>Excludes the target and every path back to it, including cycles.</summary>
        public HashSet<Guid> Closure(Guid face)
        {
            HashSet<Guid> affected = [face];
            ExpandLostReferences(reverse, affected);
            return affected;
        }
    }

    /// <summary>Rechecks assigned faces without using the target, descendants or staged promotions.</summary>
    public PersonAnalysis ReevaluatePeople(PersonGroupingPolicy policy, IReadOnlySet<Guid>? photographs = null,
        IProgress<PersonGroupingProgress>? progress = null, CancellationToken token = default)
    {
        policy.Validate();
        GroupingState? captured = null;
        var snapshot = ReadFaceSimilaritySnapshot(policy.ProviderIdentity, token, null,
            captureRelated: (db, tx) => captured = ReadGroupingState(db, tx, photographs));
        var state = captured!;
        var validity = new GroupingValidity(snapshot, state.Owners, CompatiblePolicies(policy));
        var references = ResolveGroupingReferences(snapshot, state.Owners, validity);
        var graph = new ReviewGraph();
        foreach (var (face, link) in state.Owners)
            if (!link.Human && link.Evidence is { } proof) graph.Replace(face, proof);
        HashSet<Guid> retired = [], unavailable = [];
        var counts = state.Owners.Values.GroupBy(o => o.Person).ToDictionary(g => g.Key, g => g.Count());
        var targets = snapshot.Occurrences.Where(f => (photographs is null || photographs.Contains(f.PhotographId)) &&
            state.Owners.TryGetValue(f.FaceOccurrenceId, out var o) && !o.Human && o.Evidence is not null &&
            (o.Kind is GroupingKind.Fragile or GroupingKind.Solid ||
                o.Kind == GroupingKind.Founder && o.Person != o.OriginalPerson))
            .OrderBy(f => f.PhotographId).ThenBy(f => f.FaceOccurrenceId).ToArray();
        List<PersonProposal> suggestions = [];
        HashSet<Guid> promotedFaces = [], propagated = [];
        int abandoned = 0;
        long epoch = state.Epoch, comparisons = 0;
        int examined = 0, flagged = 0;
        PersonAnalysis Report(bool interrupted) => new(CatalogId, epoch, examined, promotedFaces.Count, flagged,
            comparisons, interrupted, interrupted ? [] : suggestions)
        {
            Propagated = propagated.Count,
            OutsideScope = propagated.Count(id => photographs != null && !photographs.Contains(state.Owners[id].Photo)),
            Abandoned = abandoned,
            MayNeedAnotherReview = interrupted || abandoned > 0 || propagated.Count > 0 ||
                targets.Length > 1 && (retired.Count > 0 || promotedFaces.Count > 0)
        };
        string canonical = SerializeGroupingPolicy(policy), previous = SerializeGroupingPolicy(policy, 2);
        // Retire unsafe supports before evaluating photos containing only fragile links.
        // Keep all decisions for a photograph in a single transaction.
        foreach (var photo in targets.GroupBy(f => f.PhotographId)
            .OrderByDescending(group => group.Any(f => state.Owners[f.FaceOccurrenceId].Kind == GroupingKind.Solid)))
        {
            token.ThrowIfCancellationRequested();
            List<GroupPlan> plans = [];
            foreach (var target in photo)
            {
                var id = target.FaceOccurrenceId;
                var owner = state.Owners[id];
                var excluded = graph.Closure(id);
                var independent = references.Where(r => !excluded.Contains(r.Occurrence.FaceOccurrenceId) &&
                    !unavailable.Contains(r.Occurrence.FaceOccurrenceId));
                var candidate = DecideGrouping(snapshot, policy, target, independent, state.Rejected, [], token, ref comparisons, false);
                if (candidate.Person == owner.Person && candidate.Kind == GroupingKind.Solid)
                {
                    // A direct human proof may replace an automatic chain even when both were solid.
                    bool direct = candidate.Evidence.References.All(r => r.HumanAnchor == true) &&
                        owner.Evidence!.References.Any(r => !state.Owners.TryGetValue(r.Occurrence.FaceOccurrenceId, out var parent) || !parent.Human);
                    if (direct || retired.Contains(id) || owner.Kind == GroupingKind.Fragile || !validity.IsCurrent(id))
                        plans.Add(candidate with { Review = true, Evidence = candidate.Evidence with
                            { PreviousKind = owner.Kind, PreviousAnchorScore = owner.Evidence!.AnchorScore,
                              Reason = owner.Evidence.Reason } });
                    continue;
                }
                if (candidate.Person is Guid other && other != owner.Person)
                {
                    var anchor = candidate.Evidence.References.Single(r => r.Rank == 1 && r.SelectedAnchor == true);
                    suggestions.Add(new(Endpoint(state, counts, id), Endpoint(state, counts, anchor.Occurrence.FaceOccurrenceId),
                        anchor.Cosine!.Value, candidate.Score!.Value, 1, state.Rejected.Contains((id, owner.Person)), true));
                }
                if (!retired.Contains(id) && owner.Evidence!.Invalidated != true &&
                    (candidate.Person != owner.Person || owner.Kind == GroupingKind.Solid || !validity.IsCurrent(id)))
                    plans.Add(new(owner.Person, false, owner.Kind, null, owner.Evidence with { Invalidated = true }) { Review = true });
            }
            if (plans.Count > 0)
            {
                foreach (var plan in plans.Where(p => p.Evidence.Invalidated != true))
                    graph.Replace(plan.Evidence.Target.FaceOccurrenceId, plan.Evidence);
                var lost = plans.Where(p => p.Evidence.Invalidated == true)
                    .SelectMany(p => graph.Closure(p.Evidence.Target.FaceOccurrenceId)).ToHashSet();
                // Only an all-human replacement can edit a reference in the initial pool.
                // All other promotions are leaves for this batch. Drop a proposed proof
                // losing an input, restore its historical edges and retry the closure.
                var discarded = plans.Where(p => p.Evidence.Invalidated != true &&
                    lost.Contains(p.Evidence.Target.FaceOccurrenceId)).ToArray();
                foreach (var plan in discarded)
                {
                    var id = plan.Evidence.Target.FaceOccurrenceId;
                    graph.Replace(id, state.Owners[id].Evidence!);
                    plans.Remove(plan);
                }
                if (discarded.Length > 0)
                    lost = plans.Where(p => p.Evidence.Invalidated == true)
                        .SelectMany(p => graph.Closure(p.Evidence.Target.FaceOccurrenceId)).ToHashSet();
                lost.RemoveWhere(id => retired.Contains(id) || state.Owners[id].Evidence?.Invalidated == true &&
                    !promotedFaces.Contains(id));
                var outcome = PublishGroupingPhoto(snapshot, canonical, previous, epoch, plans, token, lost);
                if (outcome.Conflict) return Report(true);
                epoch = outcome.Epoch;
                abandoned += discarded.Length;
                var directLoss = plans.Where(p => p.Evidence.Invalidated == true)
                    .Select(p => p.Evidence.Target.FaceOccurrenceId).ToHashSet();
                propagated.UnionWith(lost.Except(directLoss));
                retired.UnionWith(lost);
                unavailable.UnionWith(lost);
                promotedFaces.ExceptWith(lost);
                foreach (var plan in plans.Where(p => p.Evidence.Invalidated != true))
                {
                    var id = plan.Evidence.Target.FaceOccurrenceId;
                    promotedFaces.Add(id);
                    retired.Remove(id);
                }
                flagged += plans.Count(p => p.Evidence.Invalidated == true);
            }
            examined += photo.Count();
            progress?.Report(new("Réexamen", examined, targets.Length, 0, promotedFaces.Count, flagged, suggestions.Count, 0));
        }
        if (suggestions.Count > 0 && epoch != state.Epoch)
        {
            // A changed competitor can affect the margin even if the winning anchor survived.
            // Recheck only proposed transfers, using the final ownership and proof graph.
            GroupingState? latest = null;
            var final = ReadFaceSimilaritySnapshot(policy.ProviderIdentity, token, null,
                captureRelated: (db, tx) => latest = ReadGroupingState(db, tx, photographs));
            if (latest!.Epoch != epoch || final.ProviderId != snapshot.ProviderId ||
                final.PurgeGeneration != snapshot.PurgeGeneration || final.CatalogId != snapshot.CatalogId)
                return Report(true);
            var usable = ResolveGroupingReferences(final, latest.Owners,
                new GroupingValidity(final, latest.Owners, CompatiblePolicies(policy)));
            var proposals = suggestions.ToArray();
            suggestions.Clear();
            foreach (var proposal in proposals)
            {
                token.ThrowIfCancellationRequested();
                Guid id = proposal.Left.Face;
                var excluded = graph.Closure(id);
                if (final.FindOccurrence(id) is not { } face) continue;
                var current = DecideGrouping(final, policy, face,
                    usable.Where(r => !excluded.Contains(r.Occurrence.FaceOccurrenceId)), latest.Rejected,
                    [], token, ref comparisons, false);
                if (current.Person != proposal.Right.Person) continue;
                var anchor = current.Evidence.References.Single(r => r.Rank == 1 && r.SelectedAnchor == true);
                suggestions.Add(proposal with { Right = Endpoint(latest, counts, anchor.Occurrence.FaceOccurrenceId),
                    Score = anchor.Cosine!.Value, BestReferenceScore = current.Score!.Value });
            }
        }
        return Report(false);
    }

    /// <summary>Marks dependent decisions and ambiguities stale without deleting historical candidates or scores.</summary>
    private static void RetireReviewDependencies(SqliteConnection db, SqliteTransaction tx, HashSet<Guid> lost, CancellationToken token)
    {
        foreach (var face in lost)
        {
            token.ThrowIfCancellationRequested();
            Execute(db, tx, """
                UPDATE AutomaticAssociationDecision SET Evidence=json_set(Evidence,'$.Invalidated',json('true'))
                WHERE OccurrenceId=$face AND json_extract(Evidence,'$.Invalidated') IS NOT 1
                    AND EXISTS(SELECT 1 FROM PersonAssociation a WHERE a.PersonAssociationId=AutomaticAssociationDecision.PersonAssociationId
                        AND a.ConfirmedUtc IS NULL AND a.FaceOccurrenceId=$face)
                """, ("$face", Bytes(face)));
        }
        Execute(db, tx, """
            UPDATE GroupingAmbiguity SET Evidence=json_set(Evidence,'$.Invalidated',json('true'),'$.Retired',1)
            WHERE json_extract(Evidence,'$.Invalidated') IS NOT 1 AND EXISTS(
                SELECT 1 FROM json_each(GroupingAmbiguity.Evidence,'$.References') r
                WHERE json_extract(r.value,'$.Occurrence.FaceOccurrenceId') IN (SELECT value FROM json_each($lost)))
            """, ("$lost", System.Text.Json.JsonSerializer.Serialize(lost)));
    }

    /// <summary>Updates only the active technical proof under the photograph's epoch fence.</summary>
    private static bool UpdateReview(SqliteConnection db, SqliteTransaction tx, GroupPlan plan, string policy, string evidence)
    {
        var target = plan.Evidence.Target;
        bool invalidate = plan.Evidence.Invalidated == true;
        string assignment = invalidate ? "Evidence=json_set(Evidence,'$.Invalidated',json('true'))" :
            "RecognitionProviderId=$provider,OriginalPersonId=$person,Policy=$policy,Evidence=$evidence,Kind=1,Similarity=$score,ProcessingVersionId=$version,EvaluatedUtc=$now";
        Execute(db, tx, $"""
            UPDATE AutomaticAssociationDecision SET {assignment}
            WHERE OccurrenceId=$face AND Kind IN (0,1,2)
              AND PersonAssociationId IN (SELECT PersonAssociationId FROM PersonAssociation
                WHERE FaceOccurrenceId=$face AND PersonId=$person AND ConfirmedUtc IS NULL)
            """, ("$face", Bytes(target.FaceOccurrenceId)), ("$person", Bytes(plan.Person!.Value)),
            ("$provider", Bytes(plan.Evidence.Provider)), ("$policy", policy), ("$score", plan.Score), ("$version", Bytes(target.ProcessingVersionId)),
            ("$now", Now()), ("$evidence", evidence));
        if (Long(db, tx, "SELECT changes()") != 1) throw new InvalidOperationException("Association modifiée pendant le réexamen.");
        return true;
    }
}
