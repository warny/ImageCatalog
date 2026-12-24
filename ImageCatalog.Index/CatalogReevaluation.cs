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
    private static PersonEndpoint Endpoint(GroupingState state, Dictionary<Guid, int> counts, Guid face)
    {
        var owner = state.Owners[face];
        var identity = state.Identities[owner.Person];
        return new(owner.Person, face, counts[owner.Person], identity.Unknown, owner.Human, identity.Name);
    }

    /// <summary>Counts every link of each person, including historical ones.</summary>
    private static Dictionary<Guid, int> CountAssociations(GroupingState state) =>
        state.Owners.Values.GroupBy(owner => owner.Person).ToDictionary(group => group.Key, group => group.Count());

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
        return new ReviewCampaign(this, policy, photographs, token).Run(progress);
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
