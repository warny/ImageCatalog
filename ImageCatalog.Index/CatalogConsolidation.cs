namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Finds reciprocal nearest identities using direct root pairs and reports corroborating raw scores.</summary>
    public PersonAnalysis FindConsolidations(PersonGroupingPolicy policy, IReadOnlySet<Guid>? photographs = null,
        IProgress<PersonGroupingProgress>? progress = null, CancellationToken token = default)
    {
        policy.Validate();
        GroupingState? captured = null;
        var snapshot = ReadFaceSimilaritySnapshot(policy.ProviderIdentity, token, null,
            captureRelated: (db, tx) => captured = ReadGroupingState(db, tx, photographs));
        var state = captured!;
        var validity = new GroupingValidity(snapshot, state.Owners, CompatiblePolicies(policy));
        var groups = ResolveGroupingReferences(snapshot, state.Owners, validity).GroupBy(r => r.Person)
            .Where(g => g.Any(r => r.Anchor)).OrderBy(g => g.Key)
            .Select(g => (Id: g.Key, Items: g.ToArray(), Human: g.Any(r => r.HumanAnchor == true),
                Selected: photographs is null || g.Any(r => photographs.Contains(r.Occurrence.PhotographId)))).ToArray();
        var selected = groups.Where(g => g.Selected).Select(g => g.Id).ToHashSet();
        if (selected.Count == 0) return new(CatalogId, state.Epoch, 0, 0, 0, 0, false, []);
        var counts = state.Owners.Values.GroupBy(o => o.Person).ToDictionary(g => g.Key, g => g.Count());
        var conflicts = state.Rejected.Where(v => state.Owners.ContainsKey(v.Face))
            .Select(v => (state.Owners[v.Face].Person, v.Person)).ToHashSet();
        Dictionary<Guid, PersonProposal> nearest = [];
        Dictionary<Guid, double> runner = [];
        long comparisons = 0;
        // Keep only the best proposal and the runner-up score per identity.
        void Offer(Guid person, PersonProposal proposal)
        {
            if (!nearest.TryGetValue(person, out var previous)) nearest[person] = proposal;
            else
            {
                if (previous.Score < proposal.Score) nearest[person] = proposal;
                runner[person] = Math.Max(runner.GetValueOrDefault(person, double.NegativeInfinity),
                    Math.Min(previous.Score, proposal.Score));
            }
        }
        for (int i = 0; i < groups.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var a = groups[i];
            for (int j = i + 1; j < groups.Length; j++)
            {
                var b = groups[j];
                // Out-of-scope identities can still defeat a reciprocal match.
                double strongest = double.NegativeInfinity, raw = strongest;
                Guid left = default, right = default;
                int support = 0;
                foreach (var x in a.Items)
                foreach (var y in b.Items)
                {
                    token.ThrowIfCancellationRequested();
                    var l = x.Occurrence.FaceOccurrenceId;
                    var r = y.Occurrence.FaceOccurrenceId;
                    if (state.Rejected.Contains((l, b.Id)) || state.Rejected.Contains((r, a.Id))) continue;
                    double score = snapshot.Compare(l, r);
                    comparisons++;
                    raw = Math.Max(raw, score);
                    if (!x.Anchor || !y.Anchor || a.Human && x.HumanAnchor != true || b.Human && y.HumanAnchor != true) continue;
                    if (score >= policy.ReliableReferenceThreshold) support++;
                    if (score > strongest) (strongest, left, right) = (score, l, r);
                }
                if (strongest < policy.AdmissionThreshold) continue;
                var proposal = new PersonProposal(Endpoint(state, counts, left), Endpoint(state, counts, right),
                    strongest, raw, support, conflicts.Contains((a.Id, b.Id)) || conflicts.Contains((b.Id, a.Id)), false);
                Offer(a.Id, proposal);
                Offer(b.Id, proposal);
            }
            progress?.Report(new("Rapprochements", i + 1, groups.Length, 0, 0, 0, 0, 0));
        }
        bool Clear(Guid id, PersonProposal pair) => nearest[id] == pair && (!runner.TryGetValue(id, out double next) ||
            pair.Score > next && pair.Score - next >= policy.MinimumCandidateMargin);
        var results = nearest.Where(kv => kv.Key == kv.Value.Left.Person).Select(kv => kv.Value)
            .Where(p => selected.Contains(p.Left.Person) || selected.Contains(p.Right.Person))
            .Where(p => p.Score >= policy.ReliableReferenceThreshold && Clear(p.Left.Person, p) && Clear(p.Right.Person, p))
            .OrderByDescending(p => p.Score).ThenBy(p => p.Left.Person).ToArray();
        return new(CatalogId, state.Epoch, selected.Count, 0, 0, comparisons, false, results);
    }
}
