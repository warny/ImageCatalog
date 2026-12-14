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
        var incomplete = state.Owners.Where(row => !row.Value.Human && row.Value.Evidence?.Reason == "IncompleteCreation" &&
            (photographs is null || photographs.Contains(row.Value.Photo))).ToArray();
        if (selected.Count == 0) return new PersonAnalysis(CatalogId, state.Epoch, 0, 0, 0, 0, false, [])
            { IncompletePending = incomplete.Length };
        var counts = state.Owners.Values.GroupBy(o => o.Person).ToDictionary(g => g.Key, g => g.Count());
        var conflicts = state.Rejected.Where(v => state.Owners.ContainsKey(v.Face))
            .Select(v => (state.Owners[v.Face].Person, v.Person)).ToHashSet();
        Dictionary<(Guid Person, bool Conflict), PersonProposal> nearest = [];
        Dictionary<(Guid Person, bool Conflict), double> runner = [];
        long comparisons = 0;
        // Keep only the best proposal and the runner-up score per identity.
        void Offer(Guid id, PersonProposal proposal)
        {
            var person = (id, proposal.Conflict);
            if (!nearest.TryGetValue(person, out var previous)) nearest[person] = proposal;
            else
            {
                if (previous.Score < proposal.Score) nearest[person] = proposal;
                runner[person] = double.Max(runner.GetValueOrDefault(person, double.NegativeInfinity),
                    double.Min(previous.Score, proposal.Score));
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
                    if (!x.Anchor || !y.Anchor || a.Human && x.HumanAnchor != true || b.Human && y.HumanAnchor != true) continue;
                    var l = x.Occurrence.FaceOccurrenceId;
                    var r = y.Occurrence.FaceOccurrenceId;
                    if (state.Rejected.Contains((l, b.Id)) || state.Rejected.Contains((r, a.Id))) continue;
                    double score = snapshot.Compare(l, r);
                    comparisons++;
                    raw = double.Max(raw, score);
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
        bool Clear(Guid id, PersonProposal pair) => nearest[(id, pair.Conflict)] == pair && (!runner.TryGetValue((id, pair.Conflict), out double next) ||
            pair.Score > next && pair.Score - next >= policy.MinimumCandidateMargin);
        var results = nearest.Where(kv => kv.Key.Person == kv.Value.Left.Person).Select(kv => kv.Value)
            .Where(p => selected.Contains(p.Left.Person) || selected.Contains(p.Right.Person))
            .Where(p => p.Score >= policy.ReliableReferenceThreshold && Clear(p.Left.Person, p) && Clear(p.Right.Person, p))
            .OrderBy(p => p.Conflict).ThenByDescending(p => p.Score).ThenBy(p => p.Left.Person).ToArray();
        // Non-anchor scores are display-only. Compute them only for surviving pairs.
        var byPerson = groups.ToDictionary(g => g.Id);
        for (int i = 0; i < results.Length; i++)
        {
            var pair = results[i];
            var a = byPerson[pair.Left.Person];
            var b = byPerson[pair.Right.Person];
            double raw = pair.Score;
            foreach (var x in a.Items)
            foreach (var y in b.Items)
            {
                token.ThrowIfCancellationRequested();
                if (x.Anchor && y.Anchor && (!a.Human || x.HumanAnchor == true) && (!b.Human || y.HumanAnchor == true)) continue;
                var l = x.Occurrence.FaceOccurrenceId;
                var r = y.Occurrence.FaceOccurrenceId;
                if (state.Rejected.Contains((l, b.Id)) || state.Rejected.Contains((r, a.Id))) continue;
                raw = double.Max(raw, snapshot.Compare(l, r));
                comparisons++;
            }
            results[i] = pair with { BestReferenceScore = raw };
        }
        // Preserve the creation reason. Availability is an observation of this run, not a human decision.
        var available = groups.Select(g => g.Id).ToHashSet();
        var missing = state.Owners.Values.Where(o => o.HasCurrentOccurrence && !available.Contains(o.Person))
            .Select(o => o.Person).Distinct().ToArray();
        var proposed = results.SelectMany(pair => (Guid[])[pair.Left.Person, pair.Right.Person]).ToHashSet();
        int pending = incomplete.Count(row => !validity.IsCurrent(row.Key) ||
            missing.Any(person => !state.Rejected.Contains((row.Key, person))));
        return new PersonAnalysis(CatalogId, state.Epoch, selected.Count, 0, 0, comparisons, false, results)
        {
            IncompletePending = pending,
            IncompleteCompared = incomplete.Length - pending,
            IncompleteMatches = incomplete.Count(row => proposed.Contains(row.Value.Person))
        };
    }
}
