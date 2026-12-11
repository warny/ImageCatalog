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
        CheckHistoricalMerge(work, assert);
        CheckMigrationRollback(work, assert);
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

    /// <summary>Checks that v9 merge journals keep their original fingerprints across migration.</summary>
    private static void CheckHistoricalMerge(string folder, Action<bool, string> assert)
    {
        var (store, faces) = Seed(folder, "historical", [Axis(1, 0), Axis(0, 1)]);
        var source = store.CreatePersonWithFaces(null, [faces[0]]);
        var target = store.CreatePersonWithFaces("Identité historique", [faces[1]]);
        Guid undo = store.MergePeople(store.PreviewPersonMerge(source, target), new(), default);
        Guid otherSource = store.CreatePerson(), otherTarget = store.CreatePerson();
        Guid blocked = store.MergePeople(store.PreviewPersonMerge(otherSource, otherTarget), new(), default);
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
