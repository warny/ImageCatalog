using ImageCatalog.FaceRecognition;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Rechecks automatic links photograph by photograph and propagates the loss of their supports.</summary>
    private sealed class ReviewCampaign
    {
        private readonly CatalogStore store;
        private readonly PersonGroupingPolicy policy;
        private readonly string canonicalPolicy, previousPolicy;
        private readonly IReadOnlySet<Guid>? photographs;
        private readonly CancellationToken token;
        private readonly FaceSimilaritySnapshot snapshot;
        private readonly GroupingState state;
        private readonly GroupingValidity validity;
        private readonly List<GroupReference> references;
        private readonly Dictionary<Guid, int> counts;
        private readonly SimilarityOccurrence[] targets;
        private readonly ReviewGraph graph = new();
        private readonly HashSet<Guid> retired = [], unavailable = [], promoted = [], propagated = [];
        private readonly List<PersonProposal> suggestions = [];
        private long epoch, comparisons;
        private int examined, flagged, abandoned;

        /// <summary>Captures one consistent observation before any decision.</summary>
        public ReviewCampaign(CatalogStore store, PersonGroupingPolicy policy, IReadOnlySet<Guid>? photographs, CancellationToken token)
        {
            this.store = store;
            this.policy = policy;
            this.photographs = photographs;
            this.token = token;
            canonicalPolicy = SerializeGroupingPolicy(policy);
            previousPolicy = SerializeGroupingPolicy(policy, 2);
            (snapshot, state) = store.CaptureGrouping(policy, photographs, token);
            epoch = state.Epoch;
            validity = new(snapshot, state.Owners, CompatiblePolicies(policy));
            references = ResolveGroupingReferences(snapshot, state.Owners, validity);
            counts = CountAssociations(state);
            foreach (var (face, link) in state.Owners)
                if (!link.Human && link.Evidence is { } proof) graph.Replace(face, proof);
            targets = snapshot.Occurrences.Where(IsTarget)
                .OrderBy(face => face.PhotographId).ThenBy(face => face.FaceOccurrenceId).ToArray();
        }

        /// <summary>Publishes each photograph in a single transaction and stops on a concurrent change.</summary>
        public PersonAnalysis Run(IProgress<PersonGroupingProgress>? progress)
        {
            // Retire unsafe supports before evaluating photos containing only fragile links.
            foreach (var photo in targets.GroupBy(face => face.PhotographId)
                .OrderByDescending(group => group.Any(face => state.Owners[face.FaceOccurrenceId].Kind == GroupingKind.Solid)))
            {
                token.ThrowIfCancellationRequested();
                var plans = photo.Select(Review).OfType<GroupPlan>().ToList();
                if (plans.Count > 0 && !Publish(plans)) return Report(true);
                examined += photo.Count();
                progress?.Report(new("Réexamen", examined, targets.Length, 0, promoted.Count, flagged, suggestions.Count, 0));
            }
            bool interrupted = suggestions.Count > 0 && epoch != state.Epoch && !RefreshSuggestions();
            return Report(interrupted);
        }

        /// <summary>Selects automatic links whose owner can still be reviewed.</summary>
        private bool IsTarget(SimilarityOccurrence face) =>
            (photographs is null || photographs.Contains(face.PhotographId)) &&
            state.Owners.TryGetValue(face.FaceOccurrenceId, out var owner) && !owner.Human && owner.Evidence is not null &&
            (owner.Kind is GroupingKind.Fragile or GroupingKind.Solid ||
                owner.Kind == GroupingKind.Founder && owner.Person != owner.OriginalPerson);

        /// <summary>Decides again without the target, its descendants or lost supports.</summary>
        /// <returns>A promotion, an invalidation, or null when the link is unchanged.</returns>
        private GroupPlan? Review(SimilarityOccurrence target)
        {
            var id = target.FaceOccurrenceId;
            var owner = state.Owners[id];
            var excluded = graph.Closure(id);
            var independent = references.Where(reference => !excluded.Contains(reference.Occurrence.FaceOccurrenceId) &&
                !unavailable.Contains(reference.Occurrence.FaceOccurrenceId));
            var candidate = store.DecideGrouping(snapshot, policy, target, independent, state.Rejected, [], token, ref comparisons, false);
            if (candidate.Person == owner.Person && candidate.Kind == GroupingKind.Solid)
                return ImprovesProof(id, owner, candidate) ? Promote(owner, candidate) : null;
            if (candidate.Person is { } other && other != owner.Person)
                suggestions.Add(SuggestTransfer(id, owner, candidate));
            bool keepsOwner = candidate.Person == owner.Person && owner.Kind != GroupingKind.Solid && validity.IsCurrent(id);
            if (retired.Contains(id) || owner.Evidence!.Invalidated == true || keepsOwner) return null;
            return new(owner.Person, false, owner.Kind, null, owner.Evidence with { Invalidated = true }) { Review = true };
        }

        /// <summary>Accepts a stronger status or a direct human proof that replaces an automatic chain.</summary>
        private bool ImprovesProof(Guid face, GroupOwner owner, GroupPlan candidate)
        {
            bool replacesChain = candidate.Evidence.References.All(reference => reference.HumanAnchor == true) &&
                owner.Evidence!.References.Any(reference =>
                    !state.Owners.TryGetValue(reference.Occurrence.FaceOccurrenceId, out var parent) || !parent.Human);
            return replacesChain || retired.Contains(face) || owner.Kind == GroupingKind.Fragile || !validity.IsCurrent(face);
        }

        /// <summary>Keeps the previous status and creation reason in the new proof.</summary>
        private static GroupPlan Promote(GroupOwner owner, GroupPlan candidate) => candidate with
        {
            Review = true,
            Evidence = candidate.Evidence with
            {
                PreviousKind = owner.Kind,
                PreviousAnchorScore = owner.Evidence!.AnchorScore,
                Reason = owner.Evidence.Reason
            }
        };

        /// <summary>Describes a possible transfer without authorizing it.</summary>
        private PersonProposal SuggestTransfer(Guid face, GroupOwner owner, GroupPlan candidate)
        {
            var anchor = SelectedAnchor(candidate);
            return new(Endpoint(state, counts, face), Endpoint(state, counts, anchor.Occurrence.FaceOccurrenceId),
                anchor.Cosine!.Value, candidate.Score!.Value, 1, state.Rejected.Contains((face, owner.Person)), true);
        }

        /// <summary>Returns the anchor that supports the winning person.</summary>
        private static GroupReference SelectedAnchor(GroupPlan plan) =>
            plan.Evidence.References.Single(reference => reference.Rank == 1 && reference.SelectedAnchor == true);

        /// <summary>Writes the consistent decisions of one photograph and updates the campaign state.</summary>
        /// <returns>False when another writer changed the catalog.</returns>
        private bool Publish(List<GroupPlan> plans)
        {
            foreach (var plan in plans.Where(IsPromotion)) graph.Replace(Target(plan), plan.Evidence);
            int discarded = DiscardUnsupported(plans, out var lost);
            lost.RemoveWhere(id => retired.Contains(id) || state.Owners[id].Evidence?.Invalidated == true && !promoted.Contains(id));
            var outcome = store.PublishGroupingPhoto(snapshot, canonicalPolicy, previousPolicy, epoch, plans, token, lost);
            if (outcome.Conflict) return false;

            epoch = outcome.Epoch;
            abandoned += discarded;
            var invalidated = plans.Where(plan => !IsPromotion(plan)).Select(Target).ToHashSet();
            propagated.UnionWith(lost.Except(invalidated));
            retired.UnionWith(lost);
            unavailable.UnionWith(lost);
            promoted.ExceptWith(lost);
            foreach (var id in plans.Where(IsPromotion).Select(Target))
            {
                promoted.Add(id);
                retired.Remove(id);
            }
            flagged += invalidated.Count;
            return true;
        }

        /// <summary>Drops the promotions that lose an input and restores their historical edges.</summary>
        /// <remarks>
        /// Only an all-human replacement can edit a reference in the initial pool. All other promotions are leaves
        /// for this batch, so the closure needs a single retry.
        /// </remarks>
        private int DiscardUnsupported(List<GroupPlan> plans, out HashSet<Guid> lost)
        {
            var affected = LostFaces(plans);
            var discarded = plans.Where(plan => IsPromotion(plan) && affected.Contains(Target(plan))).ToArray();
            foreach (var plan in discarded)
            {
                graph.Replace(Target(plan), state.Owners[Target(plan)].Evidence!);
                plans.Remove(plan);
            }
            lost = discarded.Length > 0 ? LostFaces(plans) : affected;
            return discarded.Length;
        }

        /// <summary>Follows the invalidated decisions to every dependent face.</summary>
        private HashSet<Guid> LostFaces(IEnumerable<GroupPlan> plans) =>
            plans.Where(plan => !IsPromotion(plan)).SelectMany(plan => graph.Closure(Target(plan))).ToHashSet();

        /// <summary>Distinguishes a renewed proof from an invalidation.</summary>
        private static bool IsPromotion(GroupPlan plan) => plan.Evidence.Invalidated != true;

        /// <summary>Identifies the reviewed occurrence.</summary>
        private static Guid Target(GroupPlan plan) => plan.Evidence.Target.FaceOccurrenceId;

        /// <summary>Rechecks the proposed transfers with the final ownership and proof graph.</summary>
        /// <remarks>A changed competitor can affect the margin even if the winning anchor survived.</remarks>
        /// <returns>False when another writer changed the catalog.</returns>
        private bool RefreshSuggestions()
        {
            var (final, latest) = store.CaptureGrouping(policy, photographs, token);
            if (latest.Epoch != epoch || final.ProviderId != snapshot.ProviderId ||
                final.PurgeGeneration != snapshot.PurgeGeneration || final.CatalogId != snapshot.CatalogId) return false;
            var usable = ResolveGroupingReferences(final, latest.Owners,
                new GroupingValidity(final, latest.Owners, CompatiblePolicies(policy)));
            var proposals = suggestions.ToArray();
            suggestions.Clear();
            foreach (var proposal in proposals)
            {
                token.ThrowIfCancellationRequested();
                var excluded = graph.Closure(proposal.Left.Face);
                if (final.FindOccurrence(proposal.Left.Face) is not { } face) continue;
                var current = store.DecideGrouping(final, policy, face,
                    usable.Where(reference => !excluded.Contains(reference.Occurrence.FaceOccurrenceId)), latest.Rejected,
                    [], token, ref comparisons, false);
                if (current.Person != proposal.Right.Person) continue;
                var anchor = SelectedAnchor(current);
                suggestions.Add(proposal with
                {
                    Right = Endpoint(latest, counts, anchor.Occurrence.FaceOccurrenceId),
                    Score = anchor.Cosine!.Value,
                    BestReferenceScore = current.Score!.Value
                });
            }
            return true;
        }

        /// <summary>Summarizes the published transactions. An interrupted campaign exposes no proposal.</summary>
        private PersonAnalysis Report(bool interrupted) => new(snapshot.CatalogId, epoch, examined, promoted.Count, flagged,
            comparisons, interrupted, interrupted ? [] : suggestions)
        {
            Propagated = propagated.Count,
            OutsideScope = propagated.Count(id => photographs != null && !photographs.Contains(state.Owners[id].Photo)),
            Abandoned = abandoned,
            MayNeedAnotherReview = interrupted || abandoned > 0 || propagated.Count > 0 ||
                targets.Length > 1 && (retired.Count > 0 || promoted.Count > 0)
        };
    }
}
