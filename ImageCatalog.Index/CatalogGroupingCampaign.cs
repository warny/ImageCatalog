using System.Diagnostics;
using ImageCatalog.FaceRecognition;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Assigns free faces photograph by photograph from one captured observation.</summary>
    private sealed class GroupingCampaign(CatalogStore store, PersonGroupingPolicy policy, IReadOnlySet<Guid>? photographs,
        IProgress<PersonGroupingProgress>? progress, Action? beforePublish, CancellationToken token)
    {
        private readonly string canonicalPolicy = SerializeGroupingPolicy(policy);
        private readonly string previousPolicy = SerializeGroupingPolicy(policy, 2);
        private readonly HashSet<Guid> deferredFaces = [];
        private int examined, created, associated, fragile, ambiguous, unchanged, manual, review, conflicts, invalidated, incomplete;
        private long transactions, comparisons;
        private double decisionMs, publicationMs;

        /// <summary>Validates the references, then runs the campaign until completion, conflict or cancellation.</summary>
        public PersonGroupingReport Run()
        {
            long started = Stopwatch.GetTimestamp();
            progress?.Report(new("Instantané", 0, null, 0, 0, 0, 0, 0));
            var (snapshot, state) = store.CaptureGrouping(policy, photographs, token);
            double snapshotMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            started = Stopwatch.GetTimestamp();
            progress?.Report(new("Validation des références", 0, null, 0, 0, 0, 0, 0));
            var validity = new GroupingValidity(snapshot, state.Owners, CompatiblePolicies(policy));
            var pool = new ReferencePool(snapshot, state, ResolveGroupingReferences(snapshot, state.Owners, validity));
            double referenceMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            review = state.Owners.Count(pair => !pair.Value.Human && IsSelected(pair.Value.Photo) && snapshot.FindOccurrence(pair.Key) is null);
            var targets = snapshot.Occurrences.Where(face => IsSelected(face.PhotographId))
                .OrderBy(face => face.PhotographId).ThenBy(face => face.FaceOccurrenceId).ToArray();
            bool cancelled = false;
            try { ProcessPhotographs(snapshot, state, validity, pool, targets); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { cancelled = true; }
            return new(policy, created, associated, fragile, ambiguous, manual, unchanged, review,
                checked((int)(state.AvailableFaces - targets.Length)), conflicts, invalidated, transactions,
                snapshotMs, decisionMs, publicationMs, cancelled, state.Owners.Values.Count(owner => owner.HumanConflict),
                pool.Blockers.Count + pool.WithoutOccurrence, deferredFaces.Count, referenceMs,
                pool.WithoutOccurrence, pool.WithoutEmbedding, pool.WithoutAnchor)
            {
                Comparisons = comparisons,
                IncompleteCreations = incomplete,
                CurrentOccurrences = state.AvailableFaces,
                UsableRepresentations = targets.Length,
                AdmissibleReferences = pool.AdmissibleReferences,
                AnchoredPeople = pool.AnchoredPeople,
                HumanReferences = pool.HumanReferences,
                FounderReferences = pool.FounderReferences,
                SolidReferences = pool.AdmissibleReferences - pool.FounderReferences - pool.HumanReferences,
                InvalidatedProofs = state.Owners.Values.Count(owner => owner.Evidence?.Invalidated == true),
                Blockers = EffectiveBlockers(state, pool)
            };
        }

        /// <summary>Tests the optional photograph scope.</summary>
        private bool IsSelected(Guid photograph) => photographs is null || photographs.Contains(photograph);

        /// <summary>Publishes each photograph separately and stops at the first concurrent change.</summary>
        private void ProcessPhotographs(FaceSimilaritySnapshot snapshot, GroupingState state, GroupingValidity validity,
            ReferencePool pool, SimilarityOccurrence[] targets)
        {
            var epoch = state.Epoch;
            foreach (var photo in targets.GroupBy(face => face.PhotographId))
            {
                token.ThrowIfCancellationRequested();
                long started = Stopwatch.GetTimestamp();
                List<GroupReference> staged = [];
                var plans = Decide(snapshot, state, validity, pool, photo, staged);
                decisionMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                examined += photo.Count();
                if (plans.Count > 0)
                {
                    beforePublish?.Invoke();
                    started = Stopwatch.GetTimestamp();
                    var outcome = store.PublishGroupingPhoto(snapshot, canonicalPolicy, previousPolicy, epoch, plans, token);
                    publicationMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (outcome.Conflict)
                    {
                        conflicts += plans.Count;
                        if (outcome.Invalidated) invalidated += plans.Count;
                        return;
                    }
                    epoch = outcome.Epoch;
                    if (outcome.Changed) transactions++;
                    pool.References.AddRange(staged);
                    Count(plans);
                }
                progress?.Report(new("Regroupement", examined, targets.Length, created, associated, fragile, ambiguous, deferredFaces.Count));
            }
        }

        /// <summary>Plans the free faces of a photograph and stages the references they establish.</summary>
        private List<GroupPlan> Decide(FaceSimilaritySnapshot snapshot, GroupingState state, GroupingValidity validity,
            ReferencePool pool, IEnumerable<SimilarityOccurrence> photo, List<GroupReference> staged)
        {
            var plans = new List<GroupPlan>();
            foreach (var face in photo)
            {
                if (state.Owners.TryGetValue(face.FaceOccurrenceId, out var owner))
                {
                    if (owner.Human) manual++;
                    else if (validity.IsCurrent(face.FaceOccurrenceId)) unchanged++;
                    else review++;
                    continue;
                }
                var plan = store.DecideGrouping(snapshot, policy, face, pool.References.Concat(staged), state.Rejected,
                    pool.Blockers.Keys, token, ref comparisons);
                plans.Add(plan);
                if (plan.Person is { } person && plan.Kind is GroupingKind.Founder or GroupingKind.Solid)
                    staged.Add(new(person, face, plan.Kind == GroupingKind.Founder) { HumanAnchor = false });
            }
            return plans;
        }

        /// <summary>Counts the decisions of a validated transaction.</summary>
        private void Count(List<GroupPlan> plans)
        {
            incomplete += plans.Count(plan => plan.Evidence.Reason == "IncompleteCreation");
            created += plans.Count(plan => plan.Create);
            associated += plans.Count(plan => plan.Kind is GroupingKind.Solid or GroupingKind.Fragile);
            fragile += plans.Count(plan => plan.Kind == GroupingKind.Fragile);
            ambiguous += plans.Count(plan => plan.Person is null && plan.Evidence.Reason is null);
            deferredFaces.UnionWith(plans.Where(plan => plan.Evidence.Reason == "UnavailableReferences")
                .Select(plan => plan.Evidence.Target.FaceOccurrenceId));
        }

        /// <summary>Keeps the people who blocked at least one creation. A veto exempts a person only for that target.</summary>
        private GroupingBlocker[] EffectiveBlockers(GroupingState state, ReferencePool pool)
        {
            var exempt = state.Rejected.Where(pair => deferredFaces.Contains(pair.Face))
                .GroupBy(pair => pair.Person).ToDictionary(group => group.Key, group => group.Count());
            return pool.Blockers.Values.Where(item => exempt.GetValueOrDefault(item.PersonId) < deferredFaces.Count)
                .OrderBy(item => item.PersonId).ToArray();
        }
    }

    /// <summary>Describes the initial references and the people who cannot be compared.</summary>
    private sealed class ReferencePool
    {
        /// <summary>Counts the available supports before any new decision.</summary>
        public ReferencePool(FaceSimilaritySnapshot snapshot, GroupingState state, List<GroupReference> references)
        {
            References = references;
            HumanReferences = references.Count(reference => state.Owners[reference.Occurrence.FaceOccurrenceId].Human);
            FounderReferences = references.Count(reference => reference.Anchor) - HumanReferences;
            var anchored = references.Where(reference => reference.Anchor).Select(reference => reference.Person).ToHashSet();
            AnchoredPeople = anchored.Count;
            AdmissibleReferences = references.Count(reference => anchored.Contains(reference.Person));
            var counts = references.GroupBy(reference => reference.Person).ToDictionary(group => group.Key, group => group.Count());
            foreach (var person in state.Owners.GroupBy(pair => pair.Value.Person).Where(group => !anchored.Contains(group.Key)))
            {
                if (!person.Any(pair => pair.Value.HasCurrentOccurrence))
                {
                    WithoutOccurrence++;
                    continue;
                }
                int usable = person.Count(pair => snapshot.FindOccurrence(pair.Key) is not null);
                if (usable == 0) WithoutEmbedding++;
                else WithoutAnchor++;
                var (name, unknown) = state.Identities[person.Key];
                Blockers.Add(person.Key, new(person.Key, name, unknown, person.Count(pair => pair.Value.HasCurrentOccurrence),
                    usable, counts.GetValueOrDefault(person.Key), Explain(person.Key, person.Select(pair => pair.Value).ToArray(), usable)));
            }
        }

        /// <summary>Gets the references, extended after each published photograph.</summary>
        public List<GroupReference> References { get; }

        /// <summary>Gets the people with a current occurrence but no usable anchor.</summary>
        public Dictionary<Guid, GroupingBlocker> Blockers { get; } = [];

        public int HumanReferences { get; }
        public int FounderReferences { get; }
        public int AnchoredPeople { get; }
        public int AdmissibleReferences { get; }
        public int WithoutOccurrence { get; }
        public int WithoutEmbedding { get; }
        public int WithoutAnchor { get; }

        /// <summary>Gives the first applicable reason for a missing anchor.</summary>
        private static string Explain(Guid person, GroupOwner[] links, int usable)
        {
            if (usable == 0) return "Aucune représentation exploitable";
            if (links.Any(link => link.HumanConflict)) return "Contradiction humaine";
            if (links.Any(link => link.Evidence?.Invalidated == true)) return "Preuve invalidée";
            if (links.All(link => link.Kind == GroupingKind.Fragile)) return "Associations fragiles uniquement";
            if (links.Any(link => link.OriginalPerson is { } original && original != person)) return "Propriétaire modifié";
            return "Aucun ancrage humain ou fondateur admissible";
        }
    }
}
