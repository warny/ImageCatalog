using ImageCatalog.FaceRecognition;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Finds reciprocal nearest identities using direct root pairs and reports corroborating raw scores.</summary>
    public PersonAnalysis FindConsolidations(PersonGroupingPolicy policy, IReadOnlySet<Guid>? photographs = null,
        IProgress<PersonGroupingProgress>? progress = null, CancellationToken token = default)
    {
        policy.Validate();
        var (snapshot, state) = CaptureGrouping(policy, photographs, token);
        return new ConsolidationSearch(snapshot, state, policy, photographs, token).Run(progress);
    }

    /// <summary>Compares anchored identities without writing to the catalog.</summary>
    private sealed class ConsolidationSearch(FaceSimilaritySnapshot snapshot, GroupingState state, PersonGroupingPolicy policy,
        IReadOnlySet<Guid>? photographs, CancellationToken token)
    {
        /// <summary>One identity with its admissible references. Human anchors, when present, are the only ones used.</summary>
        private sealed record AnchoredPerson(Guid Id, GroupReference[] References, bool Human, bool Selected)
        {
            /// <summary>Indicates whether a reference may support a proposal for this identity.</summary>
            public bool IsAnchor(GroupReference reference) => reference.Anchor && (!Human || reference.HumanAnchor == true);
        }

        private readonly GroupingValidity validity = new(snapshot, state.Owners, CompatiblePolicies(policy));
        private readonly Dictionary<Guid, int> counts = CountAssociations(state);
        private readonly HashSet<(Guid, Guid)> conflicts = state.Rejected.Where(veto => state.Owners.ContainsKey(veto.Face))
            .Select(veto => (state.Owners[veto.Face].Person, veto.Person)).ToHashSet();
        private readonly ProposalRanking ranking = new(policy.MinimumCandidateMargin);
        private long comparisons;

        /// <summary>Compares every pair, then keeps the clear reciprocal choices of the selection.</summary>
        public PersonAnalysis Run(IProgress<PersonGroupingProgress>? progress)
        {
            var people = ReadPeople();
            var selected = people.Where(person => person.Selected).Select(person => person.Id).ToHashSet();
            var incomplete = state.Owners.Where(row => !row.Value.Human && row.Value.Evidence?.Reason == "IncompleteCreation" &&
                (photographs is null || photographs.Contains(row.Value.Photo))).ToArray();
            if (selected.Count == 0) return Report(0, [], incomplete.Length, 0, 0);

            ComparePeople(people, progress);
            var results = AddRawScores(ranking.Reciprocal(selected, policy.ReliableReferenceThreshold), people);
            var proposed = results.SelectMany(pair => (Guid[])[pair.Left.Person, pair.Right.Person]).ToHashSet();
            int pending = CountPending(incomplete.Select(row => row.Key), people);
            return Report(selected.Count, results, pending, incomplete.Length - pending,
                incomplete.Count(row => proposed.Contains(row.Value.Person)));
        }

        /// <summary>Groups the references of identities that have at least one anchor.</summary>
        private AnchoredPerson[] ReadPeople() =>
            ResolveGroupingReferences(snapshot, state.Owners, validity).GroupBy(reference => reference.Person)
                .Where(group => group.Any(reference => reference.Anchor)).OrderBy(group => group.Key)
                .Select(group => new AnchoredPerson(group.Key, group.ToArray(), group.Any(reference => reference.HumanAnchor == true),
                    photographs is null || group.Any(reference => photographs.Contains(reference.Occurrence.PhotographId)))).ToArray();

        /// <summary>Offers each admissible pair to both identities. Out-of-scope identities can still defeat a reciprocal match.</summary>
        private void ComparePeople(AnchoredPerson[] people, IProgress<PersonGroupingProgress>? progress)
        {
            for (int i = 0; i < people.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                for (int j = i + 1; j < people.Length; j++)
                    if (Propose(people[i], people[j]) is { } proposal)
                    {
                        ranking.Offer(people[i].Id, proposal);
                        ranking.Offer(people[j].Id, proposal);
                    }
                progress?.Report(new("Rapprochements", i + 1, people.Length, 0, 0, 0, 0, 0));
            }
        }

        /// <summary>Selects the strongest anchor pair and counts the reliable ones.</summary>
        private PersonProposal? Propose(AnchoredPerson a, AnchoredPerson b)
        {
            double strongest = double.NegativeInfinity;
            Guid left = default, right = default;
            int support = 0;
            foreach (var pair in Compare(a, b, anchors: true))
            {
                if (pair.Score >= policy.ReliableReferenceThreshold) support++;
                if (pair.Score > strongest) (left, right, strongest) = pair;
            }
            if (strongest < policy.AdmissionThreshold) return null;
            return new(Endpoint(state, counts, left), Endpoint(state, counts, right), strongest, strongest, support,
                conflicts.Contains((a.Id, b.Id)) || conflicts.Contains((b.Id, a.Id)), false);
        }

        /// <summary>Compares either the anchor pairs or the remaining pairs, always excluding explicit rejections.</summary>
        private IEnumerable<(Guid Left, Guid Right, double Score)> Compare(AnchoredPerson a, AnchoredPerson b, bool anchors)
        {
            foreach (var x in a.References)
            foreach (var y in b.References)
            {
                token.ThrowIfCancellationRequested();
                if ((a.IsAnchor(x) && b.IsAnchor(y)) != anchors) continue;
                var left = x.Occurrence.FaceOccurrenceId;
                var right = y.Occurrence.FaceOccurrenceId;
                if (state.Rejected.Contains((left, b.Id)) || state.Rejected.Contains((right, a.Id))) continue;
                comparisons++;
                yield return (left, right, snapshot.Compare(left, right));
            }
        }

        /// <summary>Adds the display-only scores of non-anchor pairs to the surviving proposals.</summary>
        private PersonProposal[] AddRawScores(PersonProposal[] proposals, AnchoredPerson[] people)
        {
            var byPerson = people.ToDictionary(person => person.Id);
            return proposals.Select(proposal => proposal with
            {
                BestReferenceScore = Compare(byPerson[proposal.Left.Person], byPerson[proposal.Right.Person], anchors: false)
                    .Aggregate(proposal.Score, (best, pair) => double.Max(best, pair.Score))
            }).ToArray();
        }

        /// <summary>Counts incomplete creations that still lack a comparable identity.</summary>
        /// <remarks>Availability is an observation of this run, not a human decision. The creation reason is preserved.</remarks>
        private int CountPending(IEnumerable<Guid> incomplete, AnchoredPerson[] people)
        {
            var available = people.Select(person => person.Id).ToHashSet();
            var missing = state.Owners.Values.Where(owner => owner.HasCurrentOccurrence && !available.Contains(owner.Person))
                .Select(owner => owner.Person).Distinct().ToArray();
            return incomplete.Count(face => !validity.IsCurrent(face) ||
                missing.Any(person => !state.Rejected.Contains((face, person))));
        }

        /// <summary>Builds a report fenced by the captured epoch.</summary>
        private PersonAnalysis Report(int examined, PersonProposal[] proposals, int pending, int compared, int matches) =>
            new(snapshot.CatalogId, state.Epoch, examined, 0, 0, comparisons, false, proposals)
            {
                IncompletePending = pending,
                IncompleteCompared = compared,
                IncompleteMatches = matches
            };
    }

    /// <summary>Keeps only the best proposal and the runner-up score per identity.</summary>
    private sealed class ProposalRanking(double minimumMargin)
    {
        private readonly Dictionary<(Guid Person, bool Conflict), PersonProposal> nearest = [];
        private readonly Dictionary<(Guid Person, bool Conflict), double> runnerUp = [];

        /// <summary>Ranks a proposal separately from those that contradict a rejection.</summary>
        public void Offer(Guid person, PersonProposal proposal)
        {
            var key = (person, proposal.Conflict);
            if (!nearest.TryGetValue(key, out var previous))
            {
                nearest[key] = proposal;
                return;
            }
            if (previous.Score < proposal.Score) nearest[key] = proposal;
            runnerUp[key] = double.Max(runnerUp.GetValueOrDefault(key, double.NegativeInfinity),
                double.Min(previous.Score, proposal.Score));
        }

        /// <summary>Returns the reliable pairs chosen clearly by both identities.</summary>
        public PersonProposal[] Reciprocal(HashSet<Guid> selected, double reliableScore) =>
            nearest.Where(entry => entry.Key.Person == entry.Value.Left.Person).Select(entry => entry.Value)
                .Where(pair => selected.Contains(pair.Left.Person) || selected.Contains(pair.Right.Person))
                .Where(pair => pair.Score >= reliableScore && IsClear(pair.Left.Person, pair) && IsClear(pair.Right.Person, pair))
                .OrderBy(pair => pair.Conflict).ThenByDescending(pair => pair.Score).ThenBy(pair => pair.Left.Person).ToArray();

        /// <summary>Requires the best rank and a sufficient margin over the runner-up.</summary>
        private bool IsClear(Guid person, PersonProposal pair) =>
            nearest[(person, pair.Conflict)] == pair && (!runnerUp.TryGetValue((person, pair.Conflict), out double next) ||
                pair.Score > next && pair.Score - next >= minimumMargin);
    }
}
