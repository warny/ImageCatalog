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
    long Comparisons, bool Interrupted, IReadOnlyList<PersonProposal> Suggestions);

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

    /// <summary>Rechecks assigned faces against independent roots only, never against a descendant or a staged promotion.</summary>
    public PersonAnalysis ReevaluatePeople(PersonGroupingPolicy policy, IReadOnlySet<Guid>? photographs = null,
        IProgress<PersonGroupingProgress>? progress = null, CancellationToken token = default)
    {
        policy.Validate();
        GroupingState? captured = null;
        var snapshot = ReadFaceSimilaritySnapshot(policy.ProviderIdentity, token, null,
            captureRelated: (db, tx) => captured = ReadGroupingState(db, tx, photographs));
        var state = captured!;
        var validity = new GroupingValidity(snapshot, state.Owners, CompatiblePolicies(policy));
        var roots = ResolveGroupingReferences(snapshot, state.Owners, validity).Where(r => r.Anchor).ToArray();
        var counts = state.Owners.Values.GroupBy(o => o.Person).ToDictionary(g => g.Key, g => g.Count());
        var targets = snapshot.Occurrences.Where(f => (photographs is null || photographs.Contains(f.PhotographId)) &&
            state.Owners.TryGetValue(f.FaceOccurrenceId, out var o) && !o.Human && o.Kind is GroupingKind.Fragile or GroupingKind.Solid &&
            o.Person == o.OriginalPerson && o.Evidence?.Provider == snapshot.ProviderId)
            .OrderBy(f => f.PhotographId).ThenBy(f => f.FaceOccurrenceId).ToArray();
        List<PersonProposal> suggestions = [];
        long epoch = state.Epoch, comparisons = 0;
        int examined = 0, promoted = 0, flagged = 0;
        string canonical = SerializeGroupingPolicy(policy), previous = SerializeGroupingPolicy(policy, 2);
        foreach (var photo in targets.GroupBy(f => f.PhotographId))
        {
            token.ThrowIfCancellationRequested();
            List<GroupPlan> plans = [];
            foreach (var target in photo)
            {
                var id = target.FaceOccurrenceId;
                var owner = state.Owners[id];
                var candidate = DecideGrouping(snapshot, policy, target, roots, state.Rejected, [], token, ref comparisons, false);
                if (candidate.Person == owner.Person && candidate.Kind == GroupingKind.Solid)
                {
                    if (owner.Kind == GroupingKind.Fragile || !validity.IsCurrent(id))
                        plans.Add(candidate with { Review = true, Evidence = candidate.Evidence with
                            { PreviousKind = owner.Kind, PreviousAnchorScore = owner.Evidence!.AnchorScore } });
                    continue;
                }
                if (candidate.Person is Guid other && other != owner.Person)
                {
                    var anchor = candidate.Evidence.References.Single(r => r.Rank == 1 && r.SelectedAnchor == true);
                    suggestions.Add(new(Endpoint(state, counts, id), Endpoint(state, counts, anchor.Occurrence.FaceOccurrenceId),
                        anchor.Cosine!.Value, candidate.Score!.Value, 1, state.Rejected.Contains((id, owner.Person)), true));
                }
                if (owner.Evidence!.Invalidated != true &&
                    (candidate.Person != owner.Person || owner.Kind == GroupingKind.Solid || !validity.IsCurrent(id)))
                    plans.Add(new(owner.Person, false, owner.Kind, null, owner.Evidence with { Invalidated = true }) { Review = true });
            }
            if (plans.Count > 0)
            {
                var outcome = PublishGroupingPhoto(snapshot, canonical, previous, epoch, plans, token);
                if (outcome.Conflict) return new(CatalogId, epoch, examined, promoted, flagged, comparisons, true, []);
                epoch = outcome.Epoch;
                promoted += plans.Count(p => p.Evidence.Invalidated != true);
                flagged += plans.Count(p => p.Evidence.Invalidated == true);
            }
            examined += photo.Count();
            progress?.Report(new("Réexamen", examined, targets.Length, 0, promoted, flagged, suggestions.Count, 0));
        }
        return new(CatalogId, epoch, examined, promoted, flagged, comparisons, false, suggestions);
    }

    /// <summary>Updates only the active technical proof under the photograph's epoch fence.</summary>
    private static bool UpdateReview(SqliteConnection db, SqliteTransaction tx, GroupPlan plan, string policy, string evidence)
    {
        var target = plan.Evidence.Target;
        bool invalidate = plan.Evidence.Invalidated == true;
        string assignment = invalidate ? "Evidence=json_set(Evidence,'$.Invalidated',json('true'))" :
            "Policy=$policy,Evidence=$evidence,Kind=1,Similarity=$score,ProcessingVersionId=$version,EvaluatedUtc=$now";
        Execute(db, tx, $"""
            UPDATE AutomaticAssociationDecision SET {assignment}
            WHERE OccurrenceId=$face AND OriginalPersonId=$person AND Kind IN (1,2)
              AND PersonAssociationId IN (SELECT PersonAssociationId FROM PersonAssociation
                WHERE FaceOccurrenceId=$face AND PersonId=$person AND ConfirmedUtc IS NULL)
            """, ("$face", Bytes(target.FaceOccurrenceId)), ("$person", Bytes(plan.Person!.Value)),
            ("$policy", policy), ("$score", plan.Score), ("$version", Bytes(target.ProcessingVersionId)),
            ("$now", Now()), ("$evidence", evidence));
        if (Long(db, tx, "SELECT changes()") != 1) throw new InvalidOperationException("Association modifiée pendant le réexamen.");
        return true;
    }
}
