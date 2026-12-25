using ImageCatalog.Core;
using ImageCatalog.FaceRecognition;
using ImageCatalog.Index;
using static ImageCatalog.Tests.RecognitionCatalogTests;

namespace ImageCatalog.Tests;

/// <summary>Exercises automatic grouping, human vetoes, v9 journals and the durable write fence.</summary>
internal static class PersonGroupingTests
{
    internal static readonly ProviderDescriptor Contract = new("grouping", "1", "fixture", new string('b', 64), 100, 1, 16);
    internal static readonly PersonGroupingPolicy Policy = new(Contract.Identity);

    /// <summary>Runs independent synthetic catalogs without photos, model files or XMP.</summary>
    internal static async Task RunAsync(string directory, Action<bool, string> assert)
    {
        string work = Directory.CreateDirectory(Path.Combine(directory, "grouping")).FullName;
        var empty = CatalogStore.Create(Path.Combine(work, "empty.imc"));
        empty.RegisterRecognitionProvider(Contract);
        assert(empty.GroupPeople(Policy) is { Created: 0, Transactions: 0 }, "Empty grouping has no writes.");
        Reject<ArgumentOutOfRangeException>(() => empty.GroupPeople(Policy with { MinimumCandidateMargin = double.NaN }));
        Reject<ArgumentOutOfRangeException>(() => empty.GroupPeople(Policy with { AdmissionThreshold = .8 }));

        var vectors = new List<float[]>();
        for (int i = 0; i < 8; i++)
        {
            var vector = new float[16];
            vector[i * 2] = 1;
            vectors.Add(vector);
            if (i < 4)
            {
                double similarity = ((double[])[.375132, .466940, .475691, .435295])[i];
                var partner = new float[16];
                partner[i * 2] = (float)similarity;
                partner[i * 2 + 1] = (float)double.Sqrt(1 - similarity * similarity);
                vectors.Add(partner);
            }
        }
        var (store, faces) = Seed(work, "partitions", vectors);
        var initial = store.GroupPeople(Policy);
        assert(initial is { Created: 8, Associated: 4, Fragile: 1, Ambiguous: 0 } && store.ListPeople().Count == 8,
            "The synthetic eight-person partition includes one fragile comparison.");
        var links = store.ListOccurrences(new()).ToDictionary(face => face.FaceOccurrenceId);
        assert(Enumerable.Range(0, 4).All(i => links[faces[2 * i]].PersonId == links[faces[2 * i + 1]].PersonId) &&
            store.ListPeople().All(person => person.PrimaryName is null) &&
            store.ListPeople().Count(person => person.RequiresAssociationReview) == 1,
            "The grouping uses stable anonymous identities and exposes fragility.");
        assert(store.GroupPeople(Policy) is { Created: 0, Associated: 0, Transactions: 0, Unchanged: 12 },
            "A replay does not update the catalog.");
        var fragile = links.Values.Single(face => face.AutomaticStatus == AutomaticFaceStatus.Fragile);
        assert((await store.ReadAsync(fragile.PhotographId, default)).Count == 0,
            "Automatic associations do not enter the human-confirmed reader.");
        store.ConfirmAutomaticFaces([fragile]);
        assert((await store.ReadAsync(fragile.PhotographId, default)).Single().PersonAssociationId == fragile.AssociationId &&
            store.ListPeople().All(person => person.FragileAssociations == 0),
            "Confirmation preserves the association ID and removes the fragile alert.");
        var owner = fragile.PersonId!.Value;
        store.AddPersonName(owner, "Nom volontaire", primary: true);
        assert(store.ListOccurrences(new(PersonId: owner)).Any(face => face.FaceOccurrenceId == fragile.FaceOccurrenceId),
            "Naming does not change ownership.");
        store.Dissociate(fragile.AssociationId!.Value);
        store.GroupPeople(Policy);
        assert(store.ListOccurrences(new()).Single(face => face.FaceOccurrenceId == fragile.FaceOccurrenceId).PersonId != owner,
            "A durable rejection prevents recreating the same link.");

        var (chain, chainFaces) = Seed(work, "chain", [Axis(1, 0), Axis(.5f, .8660254f), Axis(-.5f, .8660254f)]);
        assert(chain.GroupPeople(Policy) is { Created: 1, Associated: 1, Ambiguous: 1 } &&
            chain.ListOccurrences(new()).Single(face => face.FaceOccurrenceId == chainFaces[2]).AutomaticStatus == AutomaticFaceStatus.Ambiguous &&
            chain.GroupPeople(Policy).Transactions == 0,
            "A strong bridge cannot pull an incompatible occurrence into the group; ambiguity replays without writes.");

        var (weak, weakFaces) = Seed(work, "weak", [Axis(1, 0), Axis(.375f, .9270248f), Axis(-.7f, .7141428f)]);
        assert(weak.GroupPeople(Policy) is { Created: 2, Fragile: 1 } &&
            weak.ListOccurrences(new()).Single(face => face.FaceOccurrenceId == weakFaces[2]).AutomaticStatus == AutomaticFaceStatus.Founder,
            "A fragile intermediate face cannot become a recognition anchor.");
        var (tied, tiedFaces) = Seed(work, "tied", [Axis(1, 0), Axis(1, 0), Axis(1, 0)]);
        tied.CreatePersonWithFaces("Première", [tiedFaces[0]]);
        tied.CreatePersonWithFaces("Seconde", [tiedFaces[1]]);
        assert(tied.GroupPeople(Policy) is { Created: 0, Protected: 2, Ambiguous: 1 } && tied.ListPeople().Count == 2,
            "Equal scores from distinct confirmed people do not create or assign a third identity.");

        assert(tied.ListOccurrences(new(Limit: 1, AmbiguousOnly: true)).Single().FaceOccurrenceId == tiedFaces[2],
            "The active ambiguity queue applies the freshness filter before pagination.");
        var tie = tied.ReadAmbiguity(tiedFaces[2]);
        var chosen = tie.Candidates.Last().Person;
        tied.ResolveAmbiguity(tie, chosen, true);
        var resolved = tied.ListOccurrences(new(ExactOccurrence: tiedFaces[2])).Single();
        assert(resolved.IsHumanConfirmed && resolved.PersonId == chosen && tied.GroupPeople(Policy).Transactions == 0,
            "Manual acceptance of a tied candidate is protected on replay.");
        Reject<IOException>(() => tied.ResolveAmbiguity(tie, chosen, false));

        var (race, raceFaces) = Seed(work, "race", [Axis(1, 0), Axis(1, 0)]);
        var other = CatalogStore.Open(race.Path);
        var loser = race.GroupPeople(Policy, default, () => other.GroupPeople(Policy));
        assert(loser.Conflicts == 1 && race.ListPeople().Count == 1 &&
            race.ListOccurrences(new()).Where(face => raceFaces.Contains(face.FaceOccurrenceId)).Select(face => face.PersonId).Distinct().Count() == 1,
            "An interleaved campaign cannot create a duplicate person.");
        var provider = race.FindRecognitionProvider(Contract.Identity)!;
        race.PruneRecognitionProcessing(provider.RecognitionProviderId, 1000);
        assert(race.ListPeople().Single().AssociationsToReview == 2 && race.GroupPeople(Policy).Transactions == 0,
            "Ordinary purge invalidates technical evidence but retains identity and links.");
        var (invalidation, _) = Seed(work, "invalidation", [Axis(1, 0)]);
        var registration = invalidation.FindRecognitionProvider(Contract.Identity)!;
        var vetoed = invalidation.GroupPeople(Policy, default, () => CatalogStore.Open(invalidation.Path)
            .InvalidateRecognitionProcessing(registration.RecognitionProviderId, 1));
        assert(vetoed.Invalidated == 1 && invalidation.ListPeople().Count == 0,
            "Invalidation between scoring and publication cannot orphan a created person.");
        CheckMultiAnchor(work, assert);
        var (oldProof, keys) = Seed(work, "v2-admission", [Angle(0), Angle(.2)]);
        oldProof.CreatePersonWithFaces(null, [keys[0]]);
        oldProof.GroupPeople(Policy);
        using (var db = Connect(oldProof.Path))
        {
            Execute(db, """
                UPDATE AutomaticAssociationDecision SET Policy=json_set(Policy,'$.Version',2),
                    Evidence=json_remove(Evidence,'$.Format','$.References[0].HumanAnchor')
                """);
            assert(CatalogStore.Open(oldProof.Path).GroupPeople(Policy) is { SolidReferences: 1, Transactions: 0 },
                "A v2 solid proof remains usable on reopening a v11 catalog.");
            Execute(db, "UPDATE AutomaticAssociationDecision SET Evidence=json_set(Evidence,'$.Invalidated',json('true'))");
            assert(oldProof.GroupPeople(Policy) is { SolidReferences: 0, Review: 1 }, "Legacy validation honors invalidation.");
        }
        CheckReview(work, assert);
        CheckReviewGraph(work, assert);
        CheckBrokenProofs(work, assert);
        CheckReviewMerge(work, assert);
        CheckReviewBatch(work, assert);
        CheckReviewSiblings(work, assert);
        CheckUndoProofFields(work, assert);
        var (conflicts, samplesWithVeto) = Seed(work, "conflict-lane", [Angle(0), Angle(0), Angle(.1), Angle(-.5)]);
        Guid left = conflicts.CreatePersonWithFaces(null, [samplesWithVeto[0], samplesWithVeto[1]]);
        Guid right = conflicts.CreatePersonWithFaces(null, [samplesWithVeto[2]]);
        conflicts.CreatePersonWithFaces(null, [samplesWithVeto[3]]);
        using (var db = Connect(conflicts.Path))
            Execute(db, $"INSERT INTO GroupingRejection VALUES(X'{samplesWithVeto[0]:N}',X'{right:N}',1)");
        var lanes = conflicts.FindConsolidations(Policy);
        assert(lanes.Suggestions.Count == 2 && !lanes.Suggestions[0].Conflict && lanes.Suggestions[1].Conflict,
            "A contradicted stronger pair cannot hide an ordinary reciprocal match.");
        Reject<IOException>(() => conflicts.PreviewConsolidation(lanes, left, right));
        var (pairs, samples) = Seed(work, "reciprocal", [Angle(0), Angle(.2), Angle(1.3)]);
        foreach (var sample in samples) pairs.CreatePersonWithFaces(null, [sample]);
        long pairWrites = pairs.WriteCount;
        var analysis = pairs.FindConsolidations(Policy);
        assert(analysis.Comparisons == 3 && analysis.Suggestions.Count == 1 &&
            analysis.Suggestions[0].Left.Face != samples[2] && analysis.Suggestions[0].Right.Face != samples[2] &&
            pairs.WriteCount == pairWrites && pairs.ListPeople().Count == 3 && pairs.IsAnalysisCurrent(analysis),
            "Only a direct reciprocal pair is offered and no transitive merge occurs.");
        var match = analysis.Suggestions.Single();
        var fenced = pairs.PreviewConsolidation(analysis, match.Left.Person, match.Right.Person);
        pairs.ChangePersonState(pairs.ReviewPersonState(match.Left.Person), PersonState.Unknown);
        Reject<IOException>(() => pairs.PreviewConsolidation(analysis, match.Right.Person, match.Left.Person));
        Reject<IOException>(() => pairs.MergePeople(fenced, new(), default));
        var renewed = pairs.FindConsolidations(Policy);
        var reverse = pairs.PreviewConsolidation(renewed, match.Right.Person, match.Left.Person);
        using (var db = Connect(pairs.Path))
            Execute(db, $"UPDATE RecognitionProcessing SET RecognitionProcessingVersionId=randomblob(16) WHERE FaceOccurrenceId=X'{samples[2]:N}'");
        Reject<IOException>(() => pairs.MergePeople(reverse, new(), default));
        assert(pairs.ListPeople().Count == 2 && pairs.UnknownPeopleCount() == 1, "Status and even out-of-pair representation changes fence a proposal transaction.");
        pairs.Dissociate(pairs.ListOccurrences(new()).First().AssociationId!.Value);
        assert(!pairs.IsAnalysisCurrent(analysis), "Old suggestions expire after a concurrent relationship edit.");
        CheckMarginAndAmbiguity(work, assert);
        CheckDependenciesAndReconciliation(work, assert);
        CheckHumanConflicts(work, assert);
        CheckComposedHumanConflicts(work, assert);
        CheckUnavailablePeople(work, assert);
        CheckScopedGrouping(work, assert);
        CheckLegacyCampaign(work, assert);
        CheckValidationProjections(work, assert);
        CheckCampaignEdits(work, assert);
        CheckPhotoAtomicity(work, assert);
        CheckHistoricalMerge(work, assert);
        CheckLifecycle(work, assert);
        CheckCorrections(work, assert);
        CheckDeletion(work, assert);
        CheckDeletedEvidence(work, assert);
        CheckPrunedReviews(work, assert);
        CheckMigrationRollback(work, assert);
    }

    /// <summary>Checks an almost tied competitor below admission and the lifecycle of the saved warning.</summary>
    private static void CheckMarginAndAmbiguity(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "margin", [Angle(double.Acos(.351)), Angle(-double.Acos(.349)), Angle(0)]);
        var a = store.CreatePersonWithFaces("A", [ids[0]]);
        var b = store.CreatePersonWithFaces("B", [ids[1]]);
        CatalogOccurrenceSummary Face() => store.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == ids[2]);
        assert(store.GroupPeople(Policy) is { Ambiguous: 1, Created: 0 } && Face().AutomaticStatus == AutomaticFaceStatus.Ambiguous,
            "The best score clears admission but a competitor below admission still contributes to the margin.");
        assert(store.GroupPeople(Policy).Transactions == 0, "Identical ambiguity evidence results in no write.");
        store.AssociateFaces(b, [ids[2]]);
        store.Dissociate(Face().AssociationId!.Value);
        assert(Face().AutomaticStatus == AutomaticFaceStatus.HistoricalAmbiguity,
            "A manual decision followed by dissociation cannot resurrect an old ambiguity.");
        assert(store.GroupPeople(Policy) is { Associated: 1, Fragile: 1 } && Face().PersonId == a &&
            Face().AssociationSimilarity is > .3509 and < .3511 && !Face().IsHumanConfirmed,
            "A human rejection excludes the competitor; the link exposes a cosine without claiming confirmation.");
        assert(store.GroupPeople(Policy with { MinimumCandidateMargin = .001 }) is { Review: 1, Transactions: 0 },
            "A changed policy does not redistribute an existing automatic assignment.");

        var (edges, edgeFaces) = Seed(folder, "margin-edge", [Angle(double.Acos(.351)), Angle(-double.Acos(.349)), Angle(0)]);
        edges.CreatePersonWithFaces(null, [edgeFaces[0]]);
        edges.CreatePersonWithFaces(null, [edgeFaces[1]]);
        var snapshot = edges.ReadFaceSimilaritySnapshot(Contract.Identity);
        var best = snapshot.Search(edgeFaces[2], 2)[0].Similarity;
        var runnerUp = snapshot.Search(edgeFaces[2], 2)[1].Similarity;
        assert(edges.GroupPeople(Policy with { AdmissionThreshold = best, MinimumCandidateMargin = double.BitIncrement(best - runnerUp) })
            is { Ambiguous: 1 }, "An increment above the actual margin remains ambiguous.");
        assert(edges.GroupPeople(Policy with { AdmissionThreshold = best, MinimumCandidateMargin = best - runnerUp })
            is { Associated: 1 }, "Exact positive margin and admission boundaries are inclusive.");

        var (historic, historicFaces) = Seed(folder, "ambiguity-invalidation", [Angle(0), Angle(0), Angle(0)]);
        var old = historic.CreatePersonWithFaces(null, [historicFaces[0]]);
        historic.CreatePersonWithFaces(null, [historicFaces[1]]);
        CatalogOccurrenceSummary Pending() => historic.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == historicFaces[2]);
        assert(historic.GroupPeople(Policy with { MinimumCandidateMargin = 0 }) is { Ambiguous: 1 },
            "An exact tie is ambiguous even at zero margin.");
        historic.MergePeople(historic.PreviewPersonMerge(old, historic.CreatePerson()), new(), default);
        assert(Pending().AutomaticStatus == AutomaticFaceStatus.HistoricalAmbiguity &&
            historic.GroupPeople(Policy) is { Ambiguous: 1 } && Pending().AutomaticStatus == AutomaticFaceStatus.Ambiguous,
            "Changing a candidate's owner retires the old evaluation until the next campaign.");
        historic.InvalidateRecognitionProcessing(historic.FindRecognitionProvider(Contract.Identity)!.RecognitionProviderId, 1);
        assert(Pending().AutomaticStatus == AutomaticFaceStatus.HistoricalAmbiguity,
            "Provider generation invalidation makes the ambiguity historical.");
    }

    /// <summary>Checks indirect reference loss and technical recovery of a founding anchor.</summary>
    private static void CheckDependenciesAndReconciliation(string folder, Action<bool, string> assert)
    {
        float[][] vectors = [Angle(0), Angle(.1), Angle(.44), Angle(.87), Angle(1.35)];
        var (store, ids) = Seed(folder, "dependency", vectors);
        var a = store.CreatePersonWithFaces(null, [ids[0], ids[1]]);
        using (var db = Connect(store.Path)) RemoveRepresentation(db, ids[4]);
        assert(store.GroupPeople(Policy) is { Associated: 2, Protected: 2 },
            "Multiple human anchors support a chain of solid references.");
        using (var db = Connect(store.Path))
        {
            Execute(db, "CREATE TEMP TABLE saved_grouping_evidence AS SELECT OccurrenceId,Evidence FROM AutomaticAssociationDecision");
            Execute(db, $"""
                UPDATE AutomaticAssociationDecision SET Evidence=json_set(Evidence,'$.References[0].Occurrence',
                    json((SELECT json_extract(Evidence,'$.Target') FROM saved_grouping_evidence WHERE OccurrenceId=X'{ids[3]:N}')),
                    '$.References[0].Anchor',json('false'))
                WHERE OccurrenceId=X'{ids[2]:N}'
                """);
            assert(store.GroupPeople(Policy) is { Review: 2, Transactions: 0 },
                "Cyclic proof dependencies are rejected without recursing or changing ownership.");
            Execute(db, """
                UPDATE AutomaticAssociationDecision AS decision SET Evidence=(
                    SELECT Evidence FROM saved_grouping_evidence saved WHERE saved.OccurrenceId=decision.OccurrenceId)
                """);
        }
        using (var db = Connect(store.Path)) RemoveRepresentation(db, ids[2]);
        Publish(store, ids[4], vectors[4]);
        assert(store.GroupPeople(Policy) is { Review: 2, Created: 1, Ambiguous: 0 } &&
            store.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == ids[4]).PersonId != a,
            "A solid whose intermediate dependency disappeared cannot propagate the group.");
        var (founders, faces) = Seed(folder, "reconcile", [Angle(0), Angle(.1), Angle(.2)]);
        using (var db = Connect(founders.Path)) RemoveRepresentation(db, faces[2]);
        assert(founders.GroupPeople(Policy) is { Created: 1, Associated: 1 }, "Initial founder and comparison are persisted.");
        var provider = founders.FindRecognitionProvider(Contract.Identity)!.RecognitionProviderId;
        founders.InvalidateRecognitionProcessing(provider, 1);
        founders.PruneRecognitionProcessing(provider, 1000);
        Publish(founders, faces[2], Angle(.2));
        assert(founders.GroupPeople(Policy) is { Created: 0, Deferred: 1, PeopleWithoutReferences: 1 } &&
            founders.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == faces[2]).AutomaticStatus == AutomaticFaceStatus.ReferencesUnavailable,
            "An absent foundation defers a new identity, with an explicit reason.");
        Publish(founders, faces[0], Angle(0));
        Publish(founders, faces[1], Angle(.1));
        assert(founders.GroupPeople(Policy) is { Created: 0, Associated: 1, Review: 1 } && founders.ListPeople().Count == 1,
            "Technical recalculation restores the founding anchor but does not silently revalidate a scored decision.");
        assert(founders.GroupPeople(Policy).Transactions == 0 &&
            founders.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == faces[0]).AutomaticStatus == AutomaticFaceStatus.Founder,
            "Reconciliation is stable on replay and the projection recognizes recovered founders.");
    }

    /// <summary>Deletes one fixture embedding while preserving the original face and its historical links.</summary>
    private static void RemoveRepresentation(Microsoft.Data.Sqlite.SqliteConnection db, Guid id) =>
        Execute(db, $"DELETE FROM RecognitionProcessing WHERE FaceOccurrenceId=X'{id:N}'");

    /// <summary>Publishes a replacement under the live occurrence and provider contract.</summary>
    private static void Publish(CatalogStore store, Guid face, float[] vector)
    {
        var row = store.ListOccurrences(new()).Single(item => item.FaceOccurrenceId == face);
        var provider = store.FindRecognitionProvider(Contract.Identity)!.RecognitionProviderId;
        store.PublishRecognitionPhoto(store.ReadRecognitionPhoto(provider, row.PhotographId), [new(face, vector)]);
    }

    /// <summary>Exercises redirected rejections, explicit positive precedence and v10 undo dependencies.</summary>
    private static void CheckHumanConflicts(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "human", [Angle(0), Angle(0), Angle(0)]);
        var a = store.CreatePersonWithFaces(null, [ids[0]]);
        var b = store.CreatePersonWithFaces(null, [ids[1]]);
        CatalogOccurrenceSummary Face() => store.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == ids[0]);
        store.Dissociate(Face().AssociationId!.Value);
        store.AssociateFaces(a, [ids[0]]);
        assert(Face() is { IsHumanConfirmed: true, HasHumanConflict: false }, "An explicit new positive decision overrides the same-pair veto for the active link.");
        store.ReassignMany(b, [Face().AssociationId!.Value]);
        var operation = store.MergePeople(store.PreviewPersonMerge(a, b), new(), default);
        assert(Face().HasHumanConflict, "A merge exposes a redirected veto without erasing either human decision.");
        store.UndoPersonMerge(operation);
        assert(Face() is { HasHumanConflict: false } && Face().PersonId == b && store.ResolvePersonId(a) == a,
            "Undo reverses the contradiction without losing the source veto.");
        var reversed = store.MergePeople(store.PreviewPersonMerge(b, a), new(), default);
        assert(Face().HasHumanConflict && Face().PersonId == a, "Keeping the rejecting identity also exposes the contradiction.");
        store.UndoPersonMerge(reversed);
        assert(!Face().HasHumanConflict && Face().PersonId == b, "Reversing the merge restores the previous human decision.");
        operation = store.MergePeople(store.PreviewPersonMerge(a, b), new(), default);
        assert(Face().HasHumanConflict && Face().PersonId == b &&
            store.GroupPeople(Policy) is { HumanConflicts: 1, Associated: 1 },
            "The redirected veto is surfaced; the conflicting human link is never reassigned by the campaign.");
        Reject<InvalidOperationException>(() => store.UndoPersonMerge(operation));
        store.Dissociate(store.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == ids[2]).AssociationId!.Value);
        operation = store.MergePeople(store.PreviewPersonMerge(b, store.CreatePerson()), new(), default);
        store.UndoPersonMerge(operation);
        assert(Face().HasHumanConflict && Face().PersonId == b, "Undo preserves prior redirects and their human contradictions.");

        var (automatic, faces) = Seed(folder, "automatic-undo", [Angle(0), Angle(.1), Angle(2), Angle(3)]);
        using (var db = Connect(automatic.Path)) RemoveRepresentation(db, faces[3]);
        automatic.GroupPeople(Policy);
        var rows = automatic.ListOccurrences(new()).ToDictionary(row => row.FaceOccurrenceId);
        var source = rows[faces[0]].PersonId!.Value;
        var target = rows[faces[2]].PersonId!.Value;
        var merge = automatic.MergePeople(automatic.PreviewPersonMerge(source, target), new(), default);
        automatic.UndoPersonMerge(merge);
        assert(automatic.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == faces[1]) is
            { AutomaticStatus: AutomaticFaceStatus.Solid, AssociationSimilarity: > .99 } restored && restored.PersonId == source,
            "A v10 undo restores ownership and reuses the immutable original proof.");
        merge = automatic.MergePeople(automatic.PreviewPersonMerge(source, target), new(), default);
        automatic.AssociateFaces(target, [faces[3]]);
        automatic.Dissociate(automatic.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == faces[3]).AssociationId!.Value);
        Reject<InvalidOperationException>(() => automatic.UndoPersonMerge(merge));
        assert(automatic.ResolvePersonId(source) == target,
            "A newly rejected pair blocks undo even after the visible relationships return to their post-merge state.");
    }

    /// <summary>Composes three merges in either direction and checks explicit resolutions and undo.</summary>
    private static void CheckComposedHumanConflicts(string folder, Action<bool, string> assert)
    {
        foreach (bool reverseFirst in new[] { false, true })
        foreach (bool reverseSecond in new[] { false, true })
        {
            var (store, ids) = Seed(folder, $"composition-{reverseFirst}-{reverseSecond}", [Angle(0), Angle(0)]);
            var a = store.CreatePersonWithFaces("A", [ids[0]]);
            var b = store.CreatePerson();
            var c = store.CreatePerson();
            var d = store.CreatePerson();
            CatalogOccurrenceSummary Face() => store.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == ids[0]);
            (Guid Operation, Guid Target) Merge(Guid from, Guid to, bool reverse)
            {
                if (reverse) (from, to) = (to, from);
                return (store.MergePeople(store.PreviewPersonMerge(from, to), new(), default), to);
            }
            store.ReassignMany(b, [Face().AssociationId!.Value]);
            var first = Merge(a, b, reverseFirst);
            var second = Merge(first.Target, c, reverseSecond);
            var third = Merge(second.Target, d, true);
            assert(Face().HasHumanConflict && Face().PersonId == third.Target &&
                store.GroupPeople(Policy with { AdmissionThreshold = 1, ReliableReferenceThreshold = 1 }) is { HumanConflicts: 1, Associated: 0 },
                "Composed conflicts remain visible and cannot supply automatic references.");
            store.UndoPersonMerge(third.Operation);
            store.UndoPersonMerge(second.Operation);
            assert(Face().HasHumanConflict && Face().PersonId == first.Target, "Undo preserves the first encounter.");
            store.UndoPersonMerge(first.Operation);
            assert(!Face().HasHumanConflict && Face().PersonId == b, "Undo restores distinct human decisions.");

            var inherited = Merge(a, c, false);
            var encounter = Merge(inherited.Target, b, reverseSecond);
            assert(Face().HasHumanConflict, "A veto inherited by the absorbing identity still meets the positive decision.");
            store.Dissociate(Face().AssociationId!.Value);
            store.AssociateFaces(encounter.Target, [ids[0]]);
            assert(!Face().HasHumanConflict, "Explicit confirmation after seeing a combined veto resolves the conflict.");
            var moved = Merge(encounter.Target, d, false);
            assert(!Face().HasHumanConflict && Face().PersonId == moved.Target,
                "Moving the already resolved group does not revive its veto.");
            store.UndoPersonMerge(moved.Operation);
            store.ReassignMany(store.CreatePerson(), [Face().AssociationId!.Value]);
            assert(!Face().HasHumanConflict, "A fresh explicit reassignment remains authoritative.");
        }
    }

    /// <summary>Exercises unavailable automatic and manual identities and both creation policies.</summary>
    private static void CheckUnavailablePeople(string folder, Action<bool, string> assert)
    {
        float[][] vectors = [Angle(0), Angle(1.6), Angle(3.2), Angle(4.8)];
        var (store, ids) = Seed(folder, "historical-progress", vectors);
        using (var db = Connect(store.Path))
        {
            RemoveRepresentation(db, ids[2]);
            RemoveRepresentation(db, ids[3]);
        }
        assert(store.GroupPeople(Policy) is { Created: 2 }, "Two automatic identities initially have usable foundations.");
        var historical = store.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == ids[1]);
        using (var db = Connect(store.Path))
            Execute(db, $"UPDATE Photograph SET CurrentDetectionId=NULL WHERE PhotographId=X'{historical.PhotographId:N}'");
        Publish(store, ids[2], vectors[2]);
        Publish(store, ids[3], vectors[3]);
        assert(store.GroupPeople(Policy) is { Created: 2, Deferred: 0, PeopleWithoutCurrentOccurrences: 1 } &&
            store.ListPeople().Any(row => row.PersonId == historical.PersonId),
            "A replaced occurrence does not block the catalog; the historical identity is preserved.");

        var (mixed, faces) = Seed(folder, "mixed-avail", [Angle(0), Angle(.1), Angle(1.8), Angle(3.2), Angle(4.8)]);
        mixed.CreatePersonWithFaces("Confirmée", [faces[2]]);
        mixed.CreatePerson("Profil sans visage");
        var manual = mixed.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == faces[2]);
        using (var db = Connect(mixed.Path))
        {
            RemoveRepresentation(db, faces[2]);
            RemoveRepresentation(db, faces[3]);
            RemoveRepresentation(db, faces[4]);
        }
        mixed.ChangePersonState(mixed.ReviewPersonState(manual.PersonId!.Value), PersonState.Unknown);
        var initial = mixed.GroupPeople(Policy);
        assert(initial.Blockers is [{ Unknown: true, Current: 1, Usable: 0, References: 0, Name: "Confirmée" }] &&
            initial.Blockers.Single().PersonId == manual.PersonId && initial is { CurrentOccurrences: 5, UsableRepresentations: 2, Unavailable: 3 },
            "An unknown identity blocks creation only when its missing reference matters.");
        assert(initial is { Created: 0, Deferred: 2, PeopleWithoutValidEmbeddings: 1 },
            "A current manual face without an embedding can cause the same deferral as an automatic face.");
        using (var connection = Connect(mixed.Path))
        {
            Execute(connection, $"INSERT INTO GroupingRejection VALUES(X'{faces[0]:N}',X'{manual.PersonId:N}',1)");
            var exempt = mixed.GroupPeople(Policy, new HashSet<Guid> { manual.PhotographId }, null);
            assert(exempt is { CurrentOccurrences: 1, UsableRepresentations: 0, Unavailable: 1, PeopleWithoutReferences: 1, Blockers.Count: 0 },
                "No deferred target means no effective blocker, even with missing global references.");
            Execute(connection, "DELETE FROM GroupingRejection");
        }
        Publish(mixed, faces[2], Angle(1.8));
        assert(mixed.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == faces[0]).AutomaticStatus ==
            AutomaticFaceStatus.ReferencesUnavailable, "A deferral remains a past result when a reference recovers between campaigns.");
        assert(mixed.GroupPeople(Policy) is { Created: 1, Associated: 1, Deferred: 0, PeopleWithoutReferences: 0 },
            "The subsequent campaign reconsiders the saved deferral.");
        var allowing = Policy with { AllowNewPeopleWithoutReferences = true };
        assert(mixed.GroupPeople(allowing) is { Unchanged: 2, Transactions: 0 },
            "A change to creation mode alone does not invalidate stored comparisons.");
        using (var db = Connect(mixed.Path))
            Execute(db, $"UPDATE Photograph SET Availability=2 WHERE PhotographId=X'{manual.PhotographId:N}'");
        Publish(mixed, faces[3], Angle(3.2));
        Publish(mixed, faces[4], Angle(4.8));
        assert(mixed.GroupPeople(Policy) is { Deferred: 2, Created: 0, PeopleWithoutValidEmbeddings: 1 },
            "Both unmatched faces defer with conservative settings.");
        string policyPath = Path.Combine(folder, "allow-creation.json");
        File.WriteAllText(policyPath, System.Text.Json.JsonSerializer.Serialize(allowing));
        assert(PersonGroupingPolicy.Load(policyPath) == allowing &&
            mixed.GroupPeople(allowing) is { Deferred: 0, Created: 2, IncompleteCreations: 2, Unchanged: 1, Review: 1 } &&
            mixed.GroupPeople(allowing).Transactions == 0 &&
            mixed.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == faces[2]).AssociationId == manual.AssociationId,
            "The JSON opt-in permits creation and leaves prior comparisons and unavailable human identities intact.");
        assert(mixed.FindConsolidations(allowing).IncompletePending == 2, "Unavailable roots keep the creation warning pending.");
        using (var db = Connect(mixed.Path))
            Execute(db, $"UPDATE Photograph SET Availability=0 WHERE PhotographId=X'{manual.PhotographId:N}'");
        assert(mixed.FindConsolidations(allowing).IncompleteCompared == 2, "A new search observes recovery without deleting creation history.");
        mixed.ConfirmAutomaticFaces([mixed.ListOccurrences(new()).First(f => f.IncompleteCreation)]);
        assert(mixed.FindConsolidations(allowing).IncompleteCompared == 1 &&
            mixed.ListOccurrences(new()).Any(f => f.IncompleteCreation && f.IsHumanConfirmed),
            "Confirmation resolves the active warning and preserves provenance.");
        var (switched, switches) = Seed(folder, "provider-change", [Angle(0), Angle(1.6)]);
        using (var db = Connect(switched.Path)) RemoveRepresentation(db, switches[1]);
        switched.GroupPeople(Policy);
        var alternate = new ProviderDescriptor("grouping-alternate", "1", "fixture", new string('c', 64), 100, 1, 16);
        var alternateId = switched.RegisterRecognitionProvider(alternate).RecognitionProviderId;
        foreach (var face in switched.ListOccurrences(new()))
            switched.PublishRecognitionPhoto(switched.ReadRecognitionPhoto(alternateId, face.PhotographId),
                [new(face.FaceOccurrenceId, face.FaceOccurrenceId == switches[0] ? Angle(0) : Angle(1.6))]);
        var alternatePolicy = new PersonGroupingPolicy(alternate.Identity);
        assert(switched.GroupPeople(alternatePolicy) is { PeopleWithoutAdmissibleAnchors: 1, Deferred: 1, Created: 0 } &&
            switched.GroupPeople(alternatePolicy with { AllowNewPeopleWithoutReferences = true }) is { Created: 1 },
            "A founder recalculated with a different provider is not a compatible anchor.");
    }

    /// <summary>Checks cancellation and epoch fencing when a human decision intervenes.</summary>
    private static void CheckCampaignEdits(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "campaign-edit", [Angle(0), Angle(.1)]);
        using var cancel = new CancellationTokenSource();
        assert(store.GroupPeople(Policy, cancel.Token, cancel.Cancel) is { Cancelled: true, Transactions: 0 } && store.ListPeople().Count == 0,
            "Cancellation before publication leaves the current photograph untouched.");
        var human = store.CreatePerson();
        assert(store.GroupPeople(Policy, default, () => store.AssociateFaces(human, [ids[0]])) is { Conflicts: 1, Transactions: 0 } &&
            store.GroupPeople(Policy) is { Protected: 1, Associated: 1, Created: 0 },
            "A concurrent human attachment fences the old scoring and survives the retry.");
        var (intervention, more) = Seed(folder, "intervention", [Angle(0), Angle(.1), Angle(.2)]);
        using (var db = Connect(intervention.Path)) RemoveRepresentation(db, more[2]);
        intervention.GroupPeople(Policy);
        var selected = intervention.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == more[1]);
        Publish(intervention, more[2], Angle(.2));
        assert(intervention.GroupPeople(Policy, default, () => intervention.ConfirmAutomaticFaces([selected])) is { Conflicts: 1 } &&
            intervention.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == more[1]).IsHumanConfirmed,
            "Confirmation during a campaign fences publication.");
        var newOwner = intervention.CreatePerson();
        assert(intervention.GroupPeople(Policy, default, () => intervention.ReassignMany(newOwner, [selected.AssociationId!.Value]))
            is { Conflicts: 1 } &&
            intervention.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == more[1]).PersonId == newOwner,
            "Reassignment during a campaign fences publication.");
    }

    /// <summary>Publishes multiple occurrences in one native SQLite transaction for their photograph.</summary>
    private static void CheckPhotoAtomicity(string folder, Action<bool, string> assert)
    {
        var (store, existing) = Seed(folder, "photo-atomic", [Angle(0)]);
        using (var db = Connect(store.Path))
        {
            Execute(db, """
                UPDATE Detection SET OccurrenceCount=2;
                INSERT INTO FaceOccurrence(FaceOccurrenceId,DetectionId,PhotographId,SortOrder,X,Y,Width,Height,Confidence)
                SELECT randomblob(16),DetectionId,PhotographId,1,0.2,0.2,0.5,0.5,0.8 FROM Detection
                """);
        }
        Publish(store, store.ListOccurrences(new()).Single(face => face.FaceOccurrenceId != existing[0]).FaceOccurrenceId, Angle(.1));
        assert(store.GroupPeople(Policy) is { Created: 1, Associated: 1, Transactions: 1 },
            "Two decisions for one photo are committed as one unit.");

    }

    /// <summary>Builds a unit vector at a controlled angle for boundary tests.</summary>
    private static float[] Angle(double radians) => Axis((float)double.Cos(radians), (float)double.Sin(radians));

    /// <summary>Uses references outside the write selection and reports only examined targets.</summary>
    private static void CheckScopedGrouping(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "scoped-group", [Angle(0), Angle(.01), Angle(1.7)]);
        Guid owner = store.CreatePersonWithFaces("Hors périmètre", [ids[0]]);
        var targets = new HashSet<Guid> { store.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == ids[1]).PhotographId };
        var progress = new CapturedProgress<PersonGroupingProgress>();
        assert(store.GroupPeople(Policy, targets, progress) is { Created: 0, Associated: 1, Transactions: 1 } &&
            store.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == ids[1]).PersonId == owner &&
            store.ListOccurrences(new()).Single(row => row.FaceOccurrenceId == ids[2]).AssociationId is null &&
            progress.Values.Last() is { Examined: 1, Total: 1 } &&
            store.GroupPeople(Policy, targets, null).Transactions == 0,
            "Scoped grouping uses catalog-wide anchors, leaves unselected photos untouched and replays without writes.");
    }

    /// <summary>Exercises distinct appearances with both UUID permutations.</summary>
    private static void CheckMultiAnchor(string folder, Action<bool, string> assert)
    {
        for (int i = 0; i < 2; i++)
        {
            var (store, ids) = Seed(folder, $"appearances-{i}", [Angle(0), Angle(2), Angle(0), Angle(2)]);
            Guid owner = store.CreatePersonWithFaces(null, [ids[i], ids[1-i]]);
            var report = store.GroupPeople(Policy);
            assert(report is { Associated: 2, HumanReferences: 2, Fragile: 0 } &&
                store.ListOccurrences(new()).All(f => f.PersonId == owner && (f.IsHumanConfirmed || f.AnchorSimilarity > .99)) &&
                store.GroupPeople(Policy).Transactions == 0, "Both human appearances independently support a solid link.");
        }
    }

    /// <summary>Revalidates moved roots and new provider observations while preserving undo.</summary>
    private static void CheckReviewMerge(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "review-merge", [Angle(0), Angle(.2), Angle(.1)]);
        CatalogOccurrenceSummary Face(int index) => store.ListOccurrences(new()).Single(f => f.FaceOccurrenceId == ids[index]);
        store.GroupPeople(Policy, new HashSet<Guid> { Face(0).PhotographId, Face(1).PhotographId }, null);
        var source = Face(0).PersonId!.Value;
        var link = Face(1).AssociationId;
        var target = store.CreatePersonWithFaces(null, [ids[2]]);
        var operation = store.MergePeople(store.PreviewPersonMerge(source, target), new(), default);
        assert(store.ReevaluatePeople(Policy).Promoted == 2 && Face(1).AssociationId == link &&
            Face(0).AutomaticStatus == AutomaticFaceStatus.Solid && !Face(0).IsHumanConfirmed,
            "Transferred founder and comparison require fresh independent support after merge.");
        store.UndoPersonMerge(operation);
        assert(Face(0).PersonId == source && Face(1).AssociationId == link && Face(2).IsHumanConfirmed &&
            Face(1).AutomaticStatus == AutomaticFaceStatus.NeedsReview,
            "Technical refresh allows relational undo but cannot restore stale validity.");
        store.ConfirmAutomaticFaces([Face(0)]);
        var provider = new ProviderDescriptor("new", "1", "fixture", new string('d', 64), 100, 1, 16);
        Guid key = store.RegisterRecognitionProvider(provider).RecognitionProviderId;
        for (int i = 0; i < ids.Length; i++)
            store.PublishRecognitionPhoto(store.ReadRecognitionPhoto(key, Face(i).PhotographId),
                [new(ids[i], Angle(i == 2 ? 2 : 0))]);
        var policy = new PersonGroupingPolicy(provider.Identity);
        assert(store.ReevaluatePeople(policy).Promoted == 1 && Face(1).AssociationId == link &&
            store.GroupPeople(policy).SolidReferences == 1, "A fresh provider can reestablish support without transferring a face.");
    }

    /// <summary>Ensures malformed decisions are excluded both from the gallery and future comparisons.</summary>
    private static void CheckBrokenProofs(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "broken-roles", [Angle(0), Angle(2), Angle(.1)]);
        store.CreatePersonWithFaces(null, [ids[0]]);
        store.CreatePersonWithFaces(null, [ids[1]]);
        store.GroupPeople(Policy);
        using var db = Connect(store.Path);
        Execute(db, "CREATE TEMP TABLE saved AS SELECT Evidence,Policy FROM AutomaticAssociationDecision");
        foreach (string mutation in (string[])[
            "'$.References[0].Rank',2", "'$.References[0].Cosine',0.15", "'$.Margin',0.03",
            "'$.References[0].Best',json('false')", "'$.References[0].SelectedAnchor',json('false')",
            "'$.References[0].HumanAnchor',NULL", "'$.AnchorScore',1e999", "'$.Format',7",
            "'$.Target.ContentVersion',-1", "'$.Provider',json_extract(Evidence,'$.Catalog')"])
        {
            Execute(db, $"UPDATE AutomaticAssociationDecision SET Evidence=json_set((SELECT Evidence FROM saved),{mutation})");
            assert(store.GroupPeople(Policy) is { Review: 1, SolidReferences: 0 } &&
                store.ListOccurrences(new()).Single(f => f.FaceOccurrenceId == ids[2]).AutomaticStatus == AutomaticFaceStatus.NeedsReview,
                $"Invalid decision rejected in both paths: {mutation}");
        }
        Execute(db, "UPDATE AutomaticAssociationDecision SET Evidence=(SELECT Evidence FROM saved),Policy=json_set(Policy,'$.Version',42)");
        assert(store.GroupPeople(Policy).Review == 1 && store.ListPeople().Sum(p => p.AssociationsToReview) == 1,
            "An unknown algorithm never supplies a reference.");
    }

    /// <summary>Exercises a pair of solid or fragile siblings with a common independent human root.</summary>
    private static void CheckReviewSiblings(string folder, Action<bool, string> assert)
    {
        foreach (bool fragile in (bool[])[false, true])
        {
            double angle = fragile ? 1.18 : .2;
            var (store, ids) = Seed(folder, $"siblings-{fragile}", [Angle(0), Angle(angle), Angle(fragile ? angle : .35)]);
            Guid owner = store.CreatePersonWithFaces(null, [ids[0]]);
            var photo = store.ListOccurrences(new()).Single(f => f.FaceOccurrenceId == ids[1]).PhotographId;
            var scope = new HashSet<Guid> { photo };
            var sibling = Guid.NewGuid();
            using (var db = Connect(store.Path))
                Execute(db, $"""
                    UPDATE Detection SET OccurrenceCount=2 WHERE PhotographId=X'{photo:N}';
                    INSERT INTO FaceOccurrence(FaceOccurrenceId,DetectionId,PhotographId,SortOrder,X,Y,Width,Height,Confidence)
                    SELECT X'{sibling:N}',DetectionId,PhotographId,1,0.2,0.2,0.5,0.5,0.8 FROM Detection WHERE PhotographId=X'{photo:N}';
                    """);
            Publish(store, sibling, Angle(angle));
            var initial = store.GroupPeople(Policy, scope, null);
            assert(initial.Associated == 2 && initial.Fragile == (fragile ? 2 : 0), "Sibling setup has the expected roles.");
            store.AssociateFaces(owner, [ids[2]]);
            long writes = store.WriteCount;
            var report = store.ReevaluatePeople(Policy, scope);
            assert(report.Promoted == (fragile ? 2 : 0) && store.WriteCount == writes + (fragile ? 1 : 0) &&
                store.GroupPeople(Policy, scope, null) is { SolidReferences: 2, Review: 0 } &&
                store.ReevaluatePeople(Policy, scope) is { Promoted: 0, Flagged: 0, MayNeedAnotherReview: false },
                "Neither sibling can derive a cyclic proof from the other or a staged promotion.");
        }
    }

    /// <summary>Stages a fragile link and a newly disputed support on the same photograph.</summary>
    private static void CheckReviewBatch(string folder, Action<bool, string> assert)
    {
        foreach (bool transfer in (bool[])[false, true])
        {
            var (store, ids) = Seed(folder, $"review-batch-{transfer}",
                [Angle(0), Angle(1.18), Angle(.6), Angle(.65), Angle(2.37)]);
            Guid original = store.CreatePersonWithFaces(null, [transfer ? ids[4] : ids[0]]);
            CatalogOccurrenceSummary Face(Guid id) => store.ListOccurrences(new()).Single(f => f.FaceOccurrenceId == id);
            var photo = Face(ids[1]).PhotographId;
            var scope = new HashSet<Guid> { photo };
            assert(store.GroupPeople(Policy, scope, null).Fragile == 1, "The first face is fragile before adding a support.");
            var initial = Face(ids[1]);
            Guid owner = transfer ? store.CreatePersonWithFaces(null, [ids[0]]) : original;
            var support = Guid.NewGuid();
            using (var db = Connect(store.Path))
                Execute(db, $"""
                    UPDATE Detection SET OccurrenceCount=2 WHERE PhotographId=X'{photo:N}';
                    INSERT INTO FaceOccurrence(FaceOccurrenceId,DetectionId,PhotographId,SortOrder,X,Y,Width,Height,Confidence)
                    SELECT X'{support:N}',DetectionId,PhotographId,1,0.2,0.2,0.5,0.5,0.8 FROM Detection WHERE PhotographId=X'{photo:N}';
                    """);
            Publish(store, support, Angle(.8));
            store.GroupPeople(Policy, scope, null);
            assert(Face(support).AutomaticStatus == AutomaticFaceStatus.Solid, "A second face supplies solid independent evidence.");
            store.AssociateFaces(owner, [ids[2]]);
            store.CreatePersonWithFaces(null, [ids[3]]);
            long writes = store.WriteCount;
            List<CatalogPeopleChange> changes = [];
            store.PeopleChanged += changes.Add;
            var review = store.ReevaluatePeople(Policy, scope);
            assert(store.WriteCount == writes + 1 && changes.Count == 1 && changes[0].FaceOccurrenceIds.Contains(support) &&
                review.Promoted == 0 && review.MayNeedAnotherReview && Face(support).AutomaticStatus == AutomaticFaceStatus.NeedsReview &&
                Face(ids[1]).AssociationId == initial.AssociationId && Face(ids[1]).PersonId == original,
                "One transaction retires a disputed reference without counting a dependent promotion.");
            if (!transfer)
                assert(review.Abandoned == 1 && Face(ids[1]).AutomaticStatus == AutomaticFaceStatus.Fragile &&
                    Face(ids[1]).AssociationSimilarity == initial.AssociationSimilarity,
                    "A discarded promotion leaves the previous independent proof intact.");
            else
                assert(review.Suggestions.Count == 0 && review.Flagged == 2,
                    "The final epoch cannot endorse a proposal whose winning support was retired.");
            using var check = Connect(store.Path);
            using var command = check.CreateCommand();
            command.CommandText = "PRAGMA integrity_check";
            assert((string?)command.ExecuteScalar() == "ok", "Batch integrity check.");
            command.CommandText = "PRAGMA foreign_key_check";
            assert(command.ExecuteScalar() == null, "Batch foreign keys.");
        }
    }

    /// <summary>Refuses isolated column mutations instead of normalizing a corrupted decision.</summary>
    private static void CheckUndoProofFields(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "undo-fields", [Angle(0), Angle(.2)]);
        store.GroupPeople(Policy);
        var source = store.ListPeople().Single().PersonId;
        var target = store.CreatePerson();
        var operation = store.MergePeople(store.PreviewPersonMerge(source, target), new(), default);
        using var db = Connect(store.Path);
        Execute(db, "CREATE TEMP TABLE saved AS SELECT * FROM AutomaticAssociationDecision");
        foreach (string mutation in (string[])["Confidence=50", "Similarity=.7", "Policy='{}'", "Kind=2",
            "ProcessingVersionId=randomblob(16)", "EvaluatedUtc=EvaluatedUtc+1", "Evidence='{}'",
            $"OriginalPersonId=X'{target:N}'", "OccurrenceId=randomblob(16)", "PersonAssociationId=randomblob(16)"])
        {
            Execute(db, $"UPDATE AutomaticAssociationDecision SET {mutation} WHERE Kind=1");
            Reject<InvalidOperationException>(() => store.UndoPersonMerge(operation));
            assert(store.ResolvePersonId(source) == target, $"Undo refuses {mutation} atomically.");
            Execute(db, "DELETE FROM AutomaticAssociationDecision; INSERT INTO AutomaticAssociationDecision SELECT * FROM saved");
        }
        Execute(db, "UPDATE AutomaticAssociationDecision SET Evidence=json_set(Evidence,'$.Invalidated',json('true')) WHERE Kind=1");
        store.UndoPersonMerge(operation);
        assert(store.ListOccurrences(new()).Single(f => f.FaceOccurrenceId == ids[1]).AutomaticStatus == AutomaticFaceStatus.NeedsReview,
            "An exact invalidation permits undo but never restores fresh status.");
    }

    /// <summary>Checks mixed proof chains, independent ranking and a direct replacement.</summary>
    private static void CheckReviewGraph(string folder, Action<bool, string> assert)
    {
        foreach (bool cut in (bool[])[false, true])
        {
            var (store, ids) = Seed(folder, $"cascade-{cut}", [Angle(0), Angle(.3), Angle(.6), Angle(.9), Angle(.3)]);
            store.CreatePersonWithFaces(null, [ids[0]]);
            CatalogOccurrenceSummary Face(int i) => store.ListOccurrences(new()).Single(f => f.FaceOccurrenceId == ids[i]);
            store.GroupPeople(Policy, ids.Take(4).Select((_, i) => Face(i).PhotographId).ToHashSet(), null);
            using (var db = Connect(store.Path))
                Execute(db, $"""
                    UPDATE AutomaticAssociationDecision SET Policy=json_set(Policy,'$.Version',2),
                    Evidence=json_remove(Evidence,'$.Format') WHERE OccurrenceId=X'{ids[2]:N}'
                    """);
            if (cut) store.ConfirmAutomaticFaces([Face(2)]);
            store.CreatePersonWithFaces(null, [ids[4]]);
            var result = store.ReevaluatePeople(Policy, new HashSet<Guid> { Face(1).PhotographId });
            assert(result.Propagated == (cut ? 0 : 2) && result.OutsideScope == result.Propagated,
                "The report distinguishes out-of-scope consequences from direct decisions.");
            assert(result.Flagged == 1 && Face(1).AutomaticStatus == AutomaticFaceStatus.NeedsReview &&
                (cut ? Face(2).IsHumanConfirmed && Face(3).AutomaticStatus == AutomaticFaceStatus.Solid :
                    Face(2).AutomaticStatus == AutomaticFaceStatus.NeedsReview && Face(3).AutomaticStatus == AutomaticFaceStatus.NeedsReview),
                "Mixed v2/v3 invalidation reaches grandchildren immediately and stops at confirmed roots.");
        }

        var (late, sequence) = Seed(folder, "late-support", [Angle(0), Angle(-1.18), Angle(-.1), Angle(0)]);
        late.CreatePersonWithFaces(null, [sequence[0]]);
        var subset = late.ListOccurrences(new()).Where(row => row.FaceOccurrenceId != sequence[3])
            .Select(row => row.PhotographId).ToHashSet();
        assert(late.GroupPeople(Policy, subset, null) is { Fragile: 1, Associated: 2 },
            "A fragile link predates an independent solid reference.");
        late.CreatePersonWithFaces(null, [sequence[3]]);
        assert(late.ReevaluatePeople(Policy).Flagged == 2 && late.ReevaluatePeople(Policy).Flagged == 0,
            "An ambiguous later support cannot mask an earlier fragile tie until the next run.");

        var (rank, keys) = Seed(folder, "independent-ranking",
            [Angle(double.Acos(.45)), Angle(double.Acos(.68)), Angle(0), Angle(-double.Acos(.52)), Angle(0)]);
        Guid person = rank.CreatePersonWithFaces(null, [keys[0]]);
        rank.CreatePersonWithFaces(null, [keys[3]]);
        CatalogOccurrenceSummary Row(int i) => rank.ListOccurrences(new()).Single(f => f.FaceOccurrenceId == keys[i]);
        var scope = new HashSet<Guid> { Row(2).PhotographId };
        rank.GroupPeople(Policy, new HashSet<Guid> { Row(1).PhotographId, Row(2).PhotographId }, null);
        assert(Row(2).PersonId == person && rank.ReevaluatePeople(Policy, scope) is { Flagged: 0, Suggestions.Count: 0 },
            "Independent .68 support keeps A despite B's .52 anchor exceeding A's .45.");
        rank.AssociateFaces(person, [keys[4]]);
        assert(rank.ReevaluatePeople(Policy, scope).Promoted == 1 && rank.ReevaluatePeople(Policy, scope).Promoted == 0,
            "An entirely human proof replaces an automatic chain once.");
    }

    /// <summary>Requires an independent root, stable identity and explicit approval of transfers.</summary>
    private static void CheckReview(string folder, Action<bool, string> assert)
    {
        foreach (bool same in (bool[])[true, false])
        {
            var (store, ids) = Seed(folder, $"review-{same}", [Angle(0), Angle(double.Acos(.375)), Angle(1)]);
            Guid owner = store.CreatePersonWithFaces(null, [ids[0]]);
            CatalogOccurrenceSummary Target() => store.ListOccurrences(new()).Single(f => f.FaceOccurrenceId == ids[1]);
            var scope = new HashSet<Guid> { Target().PhotographId };
            assert(store.GroupPeople(Policy, scope, null).Fragile == 1 && store.ReevaluatePeople(Policy).Promoted == 0,
                "The target cannot corroborate its own admission.");
            var link = Target().AssociationId;
            if (same) store.AssociateFaces(owner, [ids[2]]);
            else store.CreatePersonWithFaces("Other", [ids[2]]);
            var result = store.ReevaluatePeople(Policy, scope);
            assert(Target().PersonId == owner && Target().AssociationId == link && !Target().IsHumanConfirmed &&
                (same ? result.Promoted == 1 && Target().AutomaticStatus == AutomaticFaceStatus.Solid :
                    result.Flagged == 1 && result.Suggestions.Single().Right.Face == ids[2]),
                "Independent support upgrades in place or suggests a correction without moving ownership.");
            long writes = store.WriteCount;
            assert(store.ReevaluatePeople(Policy) is { Promoted: 0, Flagged: 0 } && store.WriteCount == writes,
                "Replay does not rewrite an unchanged proof.");
            if (!same)
            {
                var proposal = result.Suggestions.Single();
                store.AcceptCorrection(result, proposal, Target(), default);
                assert(Target().PersonId == proposal.Right.Person && Target().IsHumanConfirmed && !store.IsAnalysisCurrent(result),
                    "A reviewed suggestion uses the human transfer transaction and expires.");
            }
        }
    }

    /// <summary>Replays the exact score-free v10 evidence through migration without rewriting history.</summary>
    private static void CheckLegacyCampaign(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "legacy-replay", [Angle(0), Angle(0), Angle(0)]);
        store.CreatePersonWithFaces("A", [ids[0]]);
        store.CreatePersonWithFaces(null, [ids[1]]);
        store.GroupPeople(Policy);
        using (var db = Connect(store.Path))
            Execute(db, """
                UPDATE GroupingAmbiguity SET Policy=json_set(Policy,'$.Version',2),
                    Evidence=json_remove(Evidence,'$.Causes','$.Format','$.References[0].HumanAnchor','$.References[1].HumanAnchor',
                    '$.References[0].Cosine','$.References[0].Rank','$.References[0].Best','$.References[0].SelectedAnchor',
                    '$.References[1].Cosine','$.References[1].Rank','$.References[1].Best','$.References[1].SelectedAnchor');
                DROP TABLE SearchAlbum; DROP TABLE PhotographFacts; DROP TABLE PersonLifecycle;
                PRAGMA user_version=10;
                UPDATE CatalogInfo SET SchemaVersion=10;
                """);
        var migrated = CatalogStore.Open(store.Path);
        var original = migrated.ReadAmbiguity(ids[2]);
        var result = migrated.GroupPeople(Policy, migrated.CaptureRecognitionScope().Select(p => p.PhotographId).ToHashSet(), null);
        assert(result is { Transactions: 0, Protected: 2, Ambiguous: 1 } &&
            original.Version == migrated.ReadAmbiguity(ids[2]).Version,
            "An unchanged v10 ambiguity must not be republished for missing optional display fields.");
        assert(original.Candidates.All(c => c.References.All(r => r.Cosine is null)) &&
            migrated.ReadAmbiguity(ids[2]).EvaluatedUtc == original.EvaluatedUtc,
            "Replay leaves absent historical scores unavailable and preserves the evaluation time.");
        using var connection = Connect(migrated.Path);
        Execute(connection, "CREATE TEMP TABLE legacy AS SELECT Evidence FROM GroupingAmbiguity");
        string[] differences = [
            "'$.References[0].Person',json_extract(Evidence,'$.References[1].Person')",
            "'$.References[0].Anchor',json('false')",
            "'$.References[0].Occurrence.FaceOccurrenceId',json_extract(Evidence,'$.References[1].Occurrence.FaceOccurrenceId')",
            "'$.References[0].Occurrence.ProcessingVersionId',json_extract(Evidence,'$.Target.ProcessingVersionId')",
            "'$.Target.ContentVersion',-1", "'$.Margin',0.01", "'$.Provider',json_extract(Evidence,'$.Catalog')",
            "'$.Generation',-1", "'$.Invalidated',json('true')", "'$.Retired',1", "'$.ManualReview',1"
        ];
        foreach (var difference in differences)
        {
            Execute(connection, $"UPDATE GroupingAmbiguity SET Evidence=(SELECT json_set(Evidence,{difference}) FROM legacy)");
            assert(migrated.GroupPeople(Policy).Transactions == 1 && migrated.GroupPeople(Policy).Transactions == 0,
                $"A changed dependency triggers precisely one replacement: {difference}");
        }
        Execute(connection, "UPDATE GroupingAmbiguity SET Evidence=(SELECT Evidence FROM legacy)");
        var revised = Policy with { MinimumCandidateMargin = .03 };
        assert(migrated.GroupPeople(revised).Transactions == 1 && migrated.ReadAmbiguity(ids[2]).Policy == revised,
            "A real policy change is published even when the candidate tie persists.");
    }

    /// <summary>Checks SQL sorting, original provenance and precise focus before pagination.</summary>
    private static void CheckValidationProjections(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "validation-projection", [Angle(0), Axis(.375f, .927f), Angle(.1)]);
        store.GroupPeople(Policy);
        var rows = store.ListOccurrences(new()).ToDictionary(row => row.FaceOccurrenceId);
        using (var db = Connect(store.Path))
        {
            Execute(db, $"UPDATE Photograph SET CaptureDate='2024-01-03T08:30:00' WHERE PhotographId=X'{rows[ids[0]].PhotographId:N}'");
            Execute(db, $"UPDATE Photograph SET CaptureDate='2023-02-01T10:00:00' WHERE PhotographId=X'{rows[ids[2]].PhotographId:N}'");
        }
        var query = new CatalogOccurrenceQuery(PersonId: rows[ids[0]].PersonId, Limit: 1, Sort: OccurrenceSort.Chronological);
        long writes = store.WriteCount;
        assert(store.ListOccurrences(query).Single().FaceOccurrenceId == ids[2] &&
            store.ListOccurrences(query with { Offset = 1 }).Single().FaceOccurrenceId == ids[0] &&
            store.ListOccurrences(query with { Offset = 2 }).Single().FaceOccurrenceId == ids[1],
            "Dates sort across pages before paging and missing dates come last.");
        using (var db = Connect(store.Path))
            Execute(db, $"UPDATE Photograph SET CaptureDate='2022-02-31T08:30:00' WHERE PhotographId=X'{rows[ids[1]].PhotographId:N}'");
        assert(store.ListOccurrences(query with { Offset = 2 }).Single().FaceOccurrenceId == ids[1],
            "An invalid calendar date does not displace dated occurrences.");
        assert(store.ListOccurrences(query with { Sort = OccurrenceSort.Review }).Single().FaceOccurrenceId == ids[1],
            "A fragile link precedes foundership regardless of insertion order or page size.");
        var target = rows[ids[1]];
        var source = store.ReadFaceValidationSource(target.FaceOccurrenceId);
        assert(source == target.ValidationSource && source is { VerifiedGeometry: true, Orientation: 1 },
            "A metadata-only read captures the same source identity and geometry as its projection.");
        assert(store.WriteCount == writes, "Sorting and reading provenance do not write to the catalog.");
        using (var db = Connect(store.Path))
            Execute(db, $"UPDATE Photograph SET CurrentDetectionId=NULL WHERE PhotographId=X'{target.PhotographId:N}'");
        var focused = store.ListOccurrences(new(PhotographId: target.PhotographId, Current: true, Limit: 1,
            FocusedOccurrence: target.FaceOccurrenceId)).Single();
        assert(focused.FaceOccurrenceId == target.FaceOccurrenceId && !focused.IsCurrent &&
            focused.ValidationSource is { VerifiedGeometry: false } && source != focused.ValidationSource,
            "The exact historical occurrence can be inspected without offering its old geometry on the current original.");
        CatalogPeopleProjection Viewer(Guid? focus = null) => store.ReadPeopleProjection(new("", null, 0, null,
            false, new(FocusedOccurrence: focus), 0, target.PhotographId, 1, false, PeopleProjectionView.Viewer), default);
        var page = Viewer();
        var hidden = page.Associations.Single().Association.Expectation!;
        assert(page.Faces.Count == 0 && hidden.FaceOccurrenceId == target.FaceOccurrenceId &&
            !Viewer(hidden.FaceOccurrenceId).Faces.Single().CanAssociate,
            "The real viewer can expose a historical link outside the face page, without making it assignable.");
        var destination = store.CreatePerson();
        var identity = new PeopleCatalogIdentity(store.CatalogId, store.CatalogPrefix);
        store.ChangePeopleAssociations(new(identity, [hidden], destination));
        Reject<InvalidOperationException>(() => store.ChangePeopleAssociations(new(identity, [hidden], null)));
        var transferred = Viewer().Associations.Single().Association.Expectation!;
        assert(transferred.PersonId == destination && transferred.FaceOccurrenceId == hidden.FaceOccurrenceId,
            "A stale dissociation cannot override a transfer of an off-page link.");
        store.ChangePeopleAssociations(new(identity, [transferred], null));
        assert(Viewer().Associations.Count == 0, "A fresh link observation allows explicit dissociation.");
    }

    /// <summary>Seeds one ordered synthetic vector per photograph using the normal publication API.</summary>
    internal static (CatalogStore Store, Guid[] Faces) Seed(string folder, string name, IReadOnlyList<float[]> vectors)
    {
        var store = CatalogStore.Create(Path.Combine(folder, name + ".imc"));
        Guid provider = store.RegisterRecognitionProvider(Contract).RecognitionProviderId;
        Guid root = store.GetOrAddRoot(folder).StorageRootId;
        using (var db = Connect(store.Path)) RecognitionCatalogBenchmark.Seed(db, root, vectors.Count);
        var photos = new List<Guid>();
        long cursor = 0;
        while (true)
        {
            var page = store.ListRecognitionPhotographs(cursor, 1000, out cursor);
            if (page.Count == 0) break;
            photos.AddRange(page);
        }
        var faces = new List<Guid>();
        foreach (var (photo, vector) in photos.Order().Zip(vectors))
        {
            var snapshot = store.ReadRecognitionPhoto(provider, photo);
            var id = snapshot.Faces.Single().Observation.FaceOccurrenceId;
            store.PublishRecognitionPhoto(snapshot, [new(id, vector)]);
            faces.Add(id);
        }
        return (store, faces.ToArray());
    }

    /// <summary>Builds a two-plane vector in the fixture provider's declared dimension.</summary>
    private static float[] Axis(float x, float y)
    {
        var vector = new float[16];
        (vector[0], vector[1]) = (x, y);
        return vector;
    }

    /// <summary>Exercises v10 journal compatibility, exact candidate reviews and reversible lifecycle edits.</summary>
    private static void CheckLifecycle(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "lifecycle", [Angle(double.Acos(.351)), Angle(-double.Acos(.349)), Angle(0)]);
        var a = store.CreatePersonWithFaces("Alpha", [ids[0]]);
        var b = store.CreatePersonWithFaces(null, [ids[1]]);
        var merged = store.MergePeople(store.PreviewPersonMerge(a, b), new(), default);
        using (var db = Connect(store.Path))
            Execute(db, "DROP TABLE SearchAlbum; DROP TABLE PhotographFacts; DROP TABLE PersonLifecycle; PRAGMA user_version=10; UPDATE CatalogInfo SET SchemaVersion=10");
        store = CatalogStore.Open(store.Path);
        store.UndoPersonMerge(merged);
        assert(store.ListPeople().Count == 2 && store.ResolvePersonId(a) == a, "A v10 merge is still reversible after v11 migration.");
        var before = store.ReviewPersonState(b);
        store.ChangePersonState(before, PersonState.Unknown);
        Reject<IOException>(() => store.DeletePerson(before));
        assert(store.ListPeople().Single().PersonId == a && store.SearchPeople(PersonState.Unknown, null, false).Single().PersonId == b,
            "An explicit unknown remains anonymous and discoverable outside normal browsing.");
        assert(store.GroupPeople(Policy).Ambiguous == 1, "Unknown identities remain eligible references.");
        long writes = store.WriteCount;
        store.ChangePersonState(store.ReviewPersonState(b), PersonState.Unknown);
        assert(store.UnknownPeopleCount() == 1 && store.ListPeople().Single().Candidacies == 1 &&
            store.SearchPeople(PersonState.Unknown, null, false).Single().Candidacies == 1 && writes == store.WriteCount,
            "Repeated classification is inert and both candidate directories count the tie.");
        var review = store.ReadAmbiguity(ids[2]);
        assert(review.Candidates.Count == 2 && review.Candidates.SelectMany(c => c.References)
            .All(r => r.Cosine.HasValue && r.Face?.FaceOccurrenceId == r.Occurrence) &&
            store.ListOccurrences(new(CandidatePerson: b)).Single().FaceOccurrenceId == ids[2] && writes == store.WriteCount,
            "Both candidates expose actual references and reverse lookup without a catalog write.");
        store.ResolveAmbiguity(review, b, false);
        assert(store.ListOccurrences(new(AmbiguousOnly: true)).Count == 1 &&
            store.ReadAmbiguity(ids[2]).Target.AutomaticStatus == AutomaticFaceStatus.HistoricalAmbiguity,
            "Partial rejection stays in the manual queue with a historical proof.");
        Reject<IOException>(() => store.ResolveAmbiguity(review, a, true));
        store.ResolveAmbiguity(store.ReadAmbiguity(ids[2]), a, false);
        assert(store.ListOccurrences(new(AmbiguousOnly: true)).Count == 0 && store.ReadAmbiguity(ids[2]).Target.CanAssociate,
            "Rejecting all candidates returns the free face to ordinary review.");
        var veto = store.ListRejections(ids[2]).Single(item => item.Person == a);
        store.WithdrawRejection(veto);
        Reject<IOException>(() => store.WithdrawRejection(veto));
        assert(store.ListRejections(ids[2]).Single().Person == b, "Correction preserves the other independent veto.");
        store.GroupPeople(Policy);
        CatalogOccurrenceSummary Face(int index) => store.ListOccurrences(new(ExactOccurrence: ids[index])).Single();
        assert(Face(2).PersonId == a, "A veto excludes the rejected candidate on replay.");
        store.ChangePersonState(store.ReviewPersonState(b), PersonState.Active);
        store.SetRepresentative(a, ids[0]);
        string path = Face(0).ValidationSource!.Path;
        var dependency = store.ReadConfirmedContext(path)!.DependencyKey;
        assert(dependency != null && store.Search(new(Text: "Alpha")).Count == 1, "A named human association contributes to FTS and context.");
        var impact = store.ReviewPersonState(a);
        store.DeletePerson(impact);
        assert(store.ReadConfirmedContext(path)!.DependencyKey == null && store.Search(new(Text: "Alpha")).Count == 0,
            "Deleted people cannot contribute to FTS or the confirmed name context.");
        assert(Face(0).CanAssociate && Face(2).CanAssociate && store.ListPeople().All(row => row.PersonId != a),
            "Physical deletion releases both automatic and confirmed faces.");
        Reject<InvalidOperationException>(() => store.AssociateFaces(a, [ids[0]]));
        assert(store.Suggest(new("Alpha", "test", a)).Count == 0, "Deleted explicit identities are not offered as suggestions.");
        var stale = Face(0);
        store.AssignFaces(b, [stale, Face(1)]);
        Reject<IOException>(() => store.AssignFaces(b, [Face(2), stale]));
        assert(Face(0).PersonId == b && Face(2).CanAssociate, "Conflicting undo and stale batches never partially apply.");
        var c = store.CreatePerson();
        store.AssignFaces(c, [Face(0), Face(2)]);
        assert(Face(0).PersonId == c && Face(2).PersonId == c && Face(0).IsHumanConfirmed,
            "A mixed assignment moves and attaches in one reviewed operation.");
        Reject<IOException>(() => store.AssignFaces(b, [Face(2) with { CatalogId = Guid.NewGuid() }]));
        store.AssignFaces(b, [Face(2)]);
        assert(store.ListRejections(ids[2]).All(item => item.Person != b) &&
            store.ListRejections(ids[2]).Any(item => item.Person == c) && Face(2).IsHumanConfirmed,
            "An explicit move corrects only the destination veto and protects the new owner.");
        var observed = Face(2);
        writes = store.WriteCount;
        store.AssignFaces(b, [observed]);
        assert(store.WriteCount == writes, "A repeated reviewed assignment is inert.");
    }

    /// <summary>Checks human-only continuation, veto scope and exactly-once post-commit notifications.</summary>
    private static void CheckCorrections(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "manual-continuation", [Angle(0), Angle(0), Angle(0)]);
        var a = store.CreatePersonWithFaces("Alpha", [ids[0]]);
        var b = store.CreatePersonWithFaces("Bravo", [ids[1]]);
        store.GroupPeople(Policy);
        var original = store.ReadAmbiguity(ids[2]);
        store.ResolveAmbiguity(original, a, false);
        var review = store.ReadAmbiguity(ids[2]);
        assert(!review.Current && review.CanResolve && review.Candidates.Single(c => c.Person == a).Rejected &&
            review.Target.CanAssociate && review.EvaluatedUtc == original.EvaluatedUtc && review.Margin == original.Margin,
            "Rejecting one candidate leaves the proof historical and the other candidate manually actionable.");
        Reject<IOException>(() => store.ResolveAmbiguity(original, b, true));
        store.ResolveAmbiguity(review, b, true);
        assert(store.GroupPeople(Policy).Transactions == 0 && store.ListOccurrences(new(AmbiguousOnly: true)).Count == 0 &&
            store.ReadAmbiguity(ids[2]).Target is { IsHumanConfirmed: true } target && target.PersonId == b,
            "Manual acceptance of the remaining candidate survives replay.");

        var c = store.CreatePerson();
        var independent = store.CreatePerson();
        CatalogOccurrenceSummary Face() => store.ListOccurrences(new(ExactOccurrence: ids[2])).Single();
        store.ReassignMany(independent, [Face().AssociationId!.Value]);
        store.ReassignMany(c, [Face().AssociationId!.Value]);
        var destination = store.CreatePerson();
        store.MergePeople(a, b);
        store.MergePeople(b, destination);
        var operation = store.MergePeople(store.PreviewPersonMerge(c, destination), new(), default);
        assert(Face().HasHumanConflict && store.ListRejections(ids[2]).Count == 3,
            "Two absorbed vetoes conflict with the human owner while an unrelated veto remains.");
        long writes = store.WriteCount;
        int notifications = 0;
        store.PeopleChanged += change =>
        {
            if (change.Kind == CatalogPeopleChangeKind.Association && change.FaceOccurrenceIds.Contains(ids[2])) notifications++;
        };
        var unchanged = Face();
        store.AssignFaces(destination, [unchanged]);
        assert(store.WriteCount == writes + 1 && notifications == 1 && !Face().HasHumanConflict &&
            Face().LinkModifiedUtc == unchanged.LinkModifiedUtc && store.ListRejections(ids[2]).Single().Person == independent &&
            store.ListPeople().Single(p => p.PersonId == destination).HumanConflicts == 0,
            "Only effective destination vetoes are cleared and notified without rewriting a confirmed link.");
        store.AssignFaces(destination, [Face()]);
        assert(store.WriteCount == writes + 1 && notifications == 1, "The second confirmation is a true no-op.");
        Reject<InvalidOperationException>(() => store.UndoPersonMerge(operation));
        using var db = Connect(store.Path);
        Execute(db, $"INSERT INTO GroupingRejection VALUES(x'{Convert.ToHexString(ids[2].ToByteArray(true))}',x'{Convert.ToHexString(destination.ToByteArray(true))}',1)");
        store.AssociateFaces(destination, [ids[2]]);
        assert(store.ListRejections(ids[2]).Single().Person == independent && notifications == 2 && store.WriteCount == writes + 2,
            "Clearing a direct veto alone also commits and notifies.");
    }

    /// <summary>Checks physical removal, rollback and the preservation of independent catalog data.</summary>
    private static void CheckDeletion(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "irreversible", [Angle(0), Angle(0), Angle(0)]);
        using var db = Connect(store.Path);
        object? Value(string sql)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }
        var a = store.CreatePersonWithFaces("Alpha", [ids[0]]);
        var b = store.CreatePerson();
        var c = store.CreatePerson();
        var preview = store.PreviewPersonMerge(a, b);
        Reject<IOException>(() => store.MergePeople(preview with { TargetState = PersonState.Unknown }, new(), default));
        store.ChangePersonState(store.ReviewPersonState(a), PersonState.Unknown);
        Reject<IOException>(() => store.MergePeople(preview, new(), default));
        store.ChangePersonState(store.ReviewPersonState(b), PersonState.Unknown);
        var first = store.MergePeople(store.PreviewPersonMerge(a, b), new(), default);
        store.UndoPersonMerge(first);
        assert(store.UnknownPeopleCount() == 2, "Undo preserves both unknown classifications.");
        store.MergePeople(a, b);
        var last = store.MergePeople(store.PreviewPersonMerge(b, c), new(), default);
        assert(store.ListPeople().Single().PersonId == c, "The visible destination remains visible.");
        store.ChangePersonState(store.ReviewPersonState(c), PersonState.Unknown);
        Reject<InvalidOperationException>(() => store.UndoPersonMerge(last));
        var unrelated = store.MergePeople(store.PreviewPersonMerge(store.CreatePerson(), store.CreatePerson()), new(), default);
        var survivor = store.CreatePersonWithFaces("Bravo", [ids[1]]);
        store.GroupPeople(Policy);
        var proof = store.ReadAmbiguity(ids[2]);
        store.ResolveAmbiguity(proof, survivor, false);
        store.SetRepresentative(c, ids[0]);
        Execute(db, """
            INSERT INTO FacePortrait SELECT FaceOccurrenceId,x'01',1,1,'PNG',0,'test' FROM FaceOccurrence;
            INSERT INTO PersonAssociation
            SELECT randomblob(16),PersonId,PhotographId,NULL,0,1,1,1,NULL FROM PersonAssociation
            WHERE PersonId IN (SELECT TargetPersonId FROM PersonMerge);
            """);
        var removal = store.ReviewPersonState(c);
        assert(removal is { Redirects: 2, Links: 2, Confirmed: 2, WholePhotos: 1, Historical: 1 },
            "The review includes absorbed people, historical whole-photo links and human links.");
        var writes = store.WriteCount;
        int events = 0;
        store.PeopleChanged += _ => events++;
        Execute(db, "CREATE TRIGGER stop_delete BEFORE DELETE ON Person BEGIN SELECT RAISE(ABORT,'rollback'); END");
        Reject<Microsoft.Data.Sqlite.SqliteException>(() => store.DeletePerson(removal));
        Execute(db, "DROP TRIGGER stop_delete");
        assert(store.WriteCount == writes && events == 0 && store.ReviewPersonState(c) == removal &&
            store.ReadAmbiguity(ids[2]).Candidates.Count == 2, "Late failure rolls back proof pruning, links, journals and notifications.");
        store.DeletePerson(removal);
        assert(events == 1 && store.WriteCount == writes + 1 && Value("SELECT count(*) FROM Person") is 3L &&
            Value("SELECT count(*) FROM PersonLifecycle") is 0L && Value("SELECT count(*) FROM PersonName WHERE DisplayName='Alpha'") is 0L &&
            Value("SELECT count(*) FROM PersonMerge") is 1L && Value("SELECT count(*) FROM PersonOperation") is 1L,
            "All three merged identities are physically absent and the independent operation survives.");
        assert(Value("PRAGMA foreign_key_check") == null && Value("PRAGMA integrity_check") is "ok" &&
            Value("SELECT count(*) FROM FacePortrait") is 3L && Value("SELECT count(*) FROM Photograph") is 3L &&
            Value("SELECT count(*) FROM Detection") is 3L && Value("SELECT count(*) FROM RecognitionProcessing WHERE Representation IS NOT NULL") is 3L,
            "Physical deletion preserves indexed photos, detections, portraits and embeddings.");
        var after = store.ReadAmbiguity(ids[2]);
        assert(!after.Current && !after.CanResolve && after.Candidates.Single().Person == survivor && after.Target.CanAssociate &&
            store.ListRejections(ids[2]).Single().Person == survivor, "Deletion never promotes the other candidate or erases an unrelated rejection.");
        Reject<InvalidOperationException>(() => store.UndoPersonMerge(last));
        Reject<InvalidOperationException>(() => store.ResolvePersonId(a));
        Reject<IOException>(() => store.ResolveAmbiguity(proof, c, true));
        store.UndoPersonMerge(unrelated);
        var empty = store.CreatePerson();
        var stale = store.PreviewPersonMerge(empty, survivor);
        store.DeletePerson(store.ReviewPersonState(empty));
        Reject<InvalidOperationException>(() => store.MergePeople(stale, new(), default));
        var split = store.SplitPerson(survivor, null, [store.ListOccurrences(new(PersonId: survivor)).Single().AssociationId!.Value]);
        store.DeletePerson(store.ReviewPersonState(split));
        assert(store.PersonOperations(survivor).Count == 0, "Dependent split operations are removed.");

        var (race, faces) = Seed(folder, "delete-race", [Angle(0), Angle(0)]);
        var person = race.CreatePersonWithFaces(null, [faces[0]]);
        var other = CatalogStore.Open(race.Path);
        var report = race.GroupPeople(Policy, default, () => other.DeletePerson(other.ReviewPersonState(person)));
        assert(report.Conflicts == 1 && race.ListOccurrences(new()).All(face => face.CanAssociate) &&
            race.GroupPeople(Policy).Created == 1 && race.ListPeople().Single().PersonId != person,
            "An old campaign cannot publish after deletion and a new campaign can reuse released faces.");
    }

    /// <summary>Separates incomplete automatic evidence from an ongoing manual decision.</summary>
    private static void CheckPrunedReviews(string folder, Action<bool, string> assert)
    {
        for (int rank = 1; rank <= 2; rank++)
        {
            var (store, ids) = Seed(folder, $"pruned-{rank}", [Angle(0), Angle(0), Angle(0)]);
            store.CreatePersonWithFaces("A", [ids[0]]);
            store.CreatePersonWithFaces("B", [ids[1]]);
            store.GroupPeople(Policy);
            var original = store.ReadAmbiguity(ids[2]);
            var rejected = original.Candidates.Single(c => c.Rank == rank).Person;
            var survivor = original.Candidates.Single(c => c.Person != rejected);
            store.ResolveAmbiguity(original, rejected, false);
            var pending = store.ReadAmbiguity(ids[2]);
            store.DeletePerson(store.ReviewPersonState(rejected));
            var review = store.ReadAmbiguity(ids[2]);
            assert(review is { Current: false, Invalidated: true, CandidatesRemoved: true, CanResolve: true } &&
                review.Margin == original.Margin && review.Candidates.Single().References.Select(r => r.Cosine)
                    .SequenceEqual(survivor.References.Select(r => r.Cosine)) &&
                store.ListOccurrences(new(AmbiguousOnly: true)).Single().FaceOccurrenceId == ids[2],
                "Deleting either rejected candidate preserves original scores and manual review.");
            Reject<IOException>(() => store.ResolveAmbiguity(pending, survivor.Person, true));
            if (rank == 1)
            {
                store.ResolveAmbiguity(review, survivor.Person, true);
                store.GroupPeople(Policy);
                assert(store.ReadAmbiguity(ids[2]).Target.IsHumanConfirmed, "Replay respects the remaining manual choice.");
            }
            else
            {
                store.DeletePerson(store.ReviewPersonState(survivor.Person));
                assert(store.ReadAmbiguity(ids[2]) is { CanResolve: false, Candidates.Count: 0, Target.CanAssociate: true } &&
                    store.ListOccurrences(new(AmbiguousOnly: true)).Count == 0, "No phantom candidate survives both deletions.");
            }
        }
        var (corrected, targets) = Seed(folder, "corrected-review", [Angle(0), Angle(0), Angle(0)]);
        var a = corrected.CreatePersonWithFaces("A", [targets[0]]);
        var b = corrected.CreatePersonWithFaces("B", [targets[1]]);
        corrected.GroupPeople(Policy);
        corrected.ResolveAmbiguity(corrected.ReadAmbiguity(targets[2]), a, false);
        var veto = corrected.ListRejections(targets[2], a).Single();
        Reject<IOException>(() => corrected.WithdrawRejection(veto, active: b));
        corrected.WithdrawRejection(veto, active: a);
        var parent = corrected.CreatePerson();
        corrected.MergePeople(b, parent);
        corrected.DeletePerson(corrected.ReviewPersonState(parent));
        var remaining = corrected.ReadAmbiguity(targets[2]);
        assert(remaining.CanResolve && !remaining.Current && remaining.Candidates.Single().Person == a,
            "The corrected candidate survives deletion of a merged competitor.");
        corrected.ResolveAmbiguity(remaining, a, true);

        var (catalog, faces) = Seed(folder, "indirect-review", [Angle(0), Angle(2), Angle(.2), Angle(1), Angle(.6)]);
        catalog.CreatePersonWithFaces("A", [faces[0]]);
        var competitor = catalog.CreatePersonWithFaces("Indirect", [faces[1]]);
        void Group(int index) => catalog.GroupPeople(Policy, new HashSet<Guid>
            { catalog.ListOccurrences(new(ExactOccurrence: faces[index])).Single().PhotographId }, null);
        Group(2);
        catalog.CreatePersonWithFaces("B", [faces[3]]);
        Group(4);
        var before = catalog.ReadAmbiguity(faces[4]);
        catalog.DeletePerson(catalog.ReviewPersonState(competitor));
        var after = catalog.ReadAmbiguity(faces[4]);
        assert(after is { Invalidated: true, CandidatesRemoved: false, Current: false } &&
            after.Candidates.Count == 2 && before.Margin == after.Margin, "Indirect loss does not remove either candidate.");
    }

    /// <summary>Exercises margin and second-order reference loss without erasing another person's links.</summary>
    private static void CheckDeletedEvidence(string folder, Action<bool, string> assert)
    {
        var (store, ids) = Seed(folder, "deleted-evidence", [Angle(0), Angle(2), Angle(.2), Angle(.3)]);
        var keep = store.CreatePersonWithFaces("Keep", [ids[0]]);
        var remove = store.CreatePersonWithFaces("Remove", [ids[1], ids[3]]);
        CatalogOccurrenceSummary Face(int index) => store.ListOccurrences(new(ExactOccurrence: ids[index])).Single();
        store.Dissociate(Face(3).AssociationId!.Value);
        store.GroupPeople(Policy);
        var direct = Face(2);
        var indirect = Face(3);
        assert(direct.AutomaticStatus == AutomaticFaceStatus.Solid && indirect.AutomaticStatus == AutomaticFaceStatus.Solid,
            "The competitor contributes to the first decision only and its winner supplies the next reference.");
        store.DeletePerson(store.ReviewPersonState(remove));
        assert(Face(2).AssociationId == direct.AssociationId && Face(3).AssociationId == indirect.AssociationId &&
            Face(2).AssociationSimilarity == direct.AssociationSimilarity && Face(3).AssociationSimilarity == indirect.AssociationSimilarity &&
            Face(2).AutomaticStatus == AutomaticFaceStatus.NeedsReview && Face(3).AutomaticStatus == AutomaticFaceStatus.NeedsReview &&
            store.ListPeople().Single().AssociationsToReview == 2 && Face(0).IsHumanConfirmed,
            "Direct and indirect dependencies need review while scores, links and human decisions survive.");
        var moved = store.CreatePerson();
        var independent = store.CreatePerson();
        store.ReassignMany(independent, [direct.AssociationId!.Value]);
        store.ReassignMany(moved, [Face(2).AssociationId!.Value]);
        var confirmed = Face(2);
        store.DeletePerson(store.ReviewPersonState(keep));
        assert(Face(2).PersonId == moved && Face(2).IsHumanConfirmed && Face(3).CanAssociate,
            "Deleting the original owner cannot delete another person's manual reassignment.");

        assert(Face(2).AssociationId == confirmed.AssociationId && Face(2).AssociationSimilarity is null &&
            store.ListRejections(ids[2]).Any(r => r.Person == independent),
            "Removing original provenance preserves the human link and independent veto.");
        store.GroupPeople(Policy, new HashSet<Guid> { Face(3).PhotographId }, null);
        assert(Face(3).PersonId == moved, "The confirmed link remains an admissible human reference.");

        var old = CatalogStore.Create(Path.Combine(folder, "early-v11.imc"));
        var person = old.CreatePersonWithFaces("Unchanged", []);
        old.ChangePersonState(old.ReviewPersonState(person), PersonState.Unknown);
        using var db = Connect(old.Path);
        Execute(db, "ALTER TABLE PersonLifecycle ADD COLUMN State INTEGER NOT NULL DEFAULT 1");
        Reject<InvalidDataException>(() => CatalogStore.Open(old.Path));
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT DisplayName FROM PersonName JOIN PersonLifecycle USING(PersonId) WHERE State=1";
        assert(cmd.ExecuteScalar() is "Unchanged", "An incompatible development v11 is refused without rewriting its identities.");
    }

    /// <summary>Checks that v9 merge journals keep their original fingerprints across migration.</summary>
    private static void CheckHistoricalMerge(string folder, Action<bool, string> assert)
    {
        var (store, faces) = Seed(folder, "historical", [Axis(1, 0), Axis(0, 1)]);
        var source = store.CreatePersonWithFaces(null, [faces[0]]);
        var target = store.CreatePersonWithFaces("Identité historique", [faces[1]]);
        Guid undo = store.MergePeople(store.PreviewPersonMerge(source, target), new(), default, includeGrouping: false);
        Guid otherSource = store.CreatePerson(), otherTarget = store.CreatePerson();
        Guid blocked = store.MergePeople(store.PreviewPersonMerge(otherSource, otherTarget), new(), default, includeGrouping: false);
        store.AddPersonName(otherTarget, "Après la fusion", primary: true);
        using (var db = Connect(store.Path)) RestoreV9PersonTables(db);
        var upgraded = CatalogStore.Open(store.Path);
        assert(Directory.GetFiles(folder, "historical.imc.avant-v9-*.sqlite").Length == 1 &&
            upgraded.ListOccurrences(new(PersonId: target)).Count == 2,
            "The migration backs up v9 and preserves merged associations and their records.");
        Reject<InvalidOperationException>(() => upgraded.UndoPersonMerge(blocked));
        upgraded.UndoPersonMerge(undo);
        assert(upgraded.ListOccurrences(new(PersonId: source)).Single().FaceOccurrenceId == faces[0] &&
            upgraded.ListPeople().Any(person => person.PersonId == source && person.PrimaryName is null),
            "Previously admissible undo still works and previously stale undo remains refused.");
    }

    /// <summary>Forces a late migration DDL collision and checks that legacy identities remain intact.</summary>
    private static void CheckMigrationRollback(string folder, Action<bool, string> assert)
    {
        var collision = CatalogStore.Create(Path.Combine(folder, "v11-rollback.imc"));
        collision.CreatePerson();
        using (var old = Connect(collision.Path))
        {
            Execute(old, "DROP TABLE SearchAlbum; DROP TABLE PhotographFacts; DROP TABLE PersonLifecycle; PRAGMA user_version=10; UPDATE CatalogInfo SET SchemaVersion=10; CREATE TABLE PersonLifecycle(Unexpected INTEGER)");
            Reject<Microsoft.Data.Sqlite.SqliteException>(() => CatalogStore.Open(collision.Path));
            using var check = old.CreateCommand();
            check.CommandText = "SELECT SchemaVersion=10 AND (SELECT user_version FROM pragma_user_version)=10 AND (SELECT count(*) FROM Person)=1 FROM CatalogInfo";
            assert((long)check.ExecuteScalar()! == 1, "A v11 migration failure preserves both version markers and all people.");
        }
        var store = CatalogStore.Create(Path.Combine(folder, "rollback.imc"));
        store.CreatePerson();
        using var db = Connect(store.Path);
        RestoreV9PersonTables(db);
        Execute(db, "CREATE TABLE GroupingEpoch(Unexpected INTEGER)");
        Reject<Microsoft.Data.Sqlite.SqliteException>(() => CatalogStore.Open(store.Path));
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT SchemaVersion=9 AND (SELECT count(*) FROM Person)=1 AND " +
            "NOT EXISTS(SELECT 1 FROM sqlite_schema WHERE name='PersonAssociationPrevious') FROM CatalogInfo";
        assert((long)cmd.ExecuteScalar()! == 1, "A late v10 schema error rolls back the association rebuild and version update.");
    }

    /// <summary>Requires a specified failure without accepting unrelated exceptions.</summary>
    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidDataException($"Expected {typeof(T).Name}.");
    }
}


/// <summary>Captures synchronous progress in engine tests independently of a dispatcher.</summary>
internal sealed class CapturedProgress<T> : IProgress<T>
{
    internal List<T> Values { get; } = [];

    /// <inheritdoc />
    public void Report(T value) => Values.Add(value);
}
