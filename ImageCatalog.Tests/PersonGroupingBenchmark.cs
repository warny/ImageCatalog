using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.FaceRecognition;
using ImageCatalog.Index;
using static ImageCatalog.Tests.RecognitionCatalogTests;

namespace ImageCatalog.Tests;

/// <summary>Measures catalog-only grouping and replay at personal collection sizes.</summary>
internal static class PersonGroupingBenchmark
{
    /// <summary>Runs isolated fixtures without requiring a recognizer or image files.</summary>
    internal static void Run(bool identities = false, bool pairs = false)
    {
        foreach (int count in (int[])[100, 500, 1000, 2500, 5000])
        {
            var folder = Directory.CreateTempSubdirectory("imagecatalog-grouping-");
            try { Measure(folder.FullName, count, identities, pairs); }
            finally { folder.Delete(recursive: true); }
        }
    }

    /// <summary>Measures a dense group and a five-occurrence incremental continuation.</summary>
    private static void Measure(string folder, int count, bool identities, bool pairs)
    {
        var store = CatalogStore.Create(Path.Combine(folder, "perf.imc"));
        var descriptor = new ProviderDescriptor("group-perf", "1", "fixture", new string('b', 64), 100, 1, 128);
        var provider = store.RegisterRecognitionProvider(descriptor).RecognitionProviderId;
        Guid root = store.GetOrAddRoot(folder).StorageRootId;
        byte[] representation = new byte[128 * 4];
        BinaryPrimitives.WriteSingleLittleEndian(representation, 1);
        using var db = Connect(store.Path);
        RecognitionCatalogBenchmark.Seed(db, root, count);
        if (pairs)
        {
            AddRepresentations(db, provider, representation, count);
            // Equal vectors force an exact tie between every pair of identities.
            Execute(db, """
                CREATE TEMP TABLE groups AS SELECT FaceOccurrenceId, (row_number() OVER (ORDER BY FaceOccurrenceId) % 20) AS bucket
                    FROM FaceOccurrence;
                CREATE TEMP TABLE owners AS SELECT DISTINCT bucket FROM groups;
                ALTER TABLE owners ADD COLUMN identityId BLOB;
                UPDATE owners SET identityId=randomblob(16);
                INSERT INTO Person(PersonId,CreatedUtc,ModifiedUtc) SELECT identityId,1,1 FROM owners;
                INSERT INTO PersonAssociation(PersonAssociationId,PersonId,PhotographId,FaceOccurrenceId,Origin,ConfirmedUtc,CreatedUtc,ModifiedUtc)
                    SELECT randomblob(16),identityId,PhotographId,FaceOccurrenceId,0,1,1,1
                    FROM groups JOIN owners USING(bucket) JOIN FaceOccurrence USING(FaceOccurrenceId);
                """);
            long start = GC.GetTotalAllocatedBytes(true);
            var watch = Stopwatch.StartNew();
            var matches = store.FindConsolidations(new(descriptor.Identity));
            if (matches.Suggestions.Count != 0 || matches.Comparisons != 19L * count * count / 40)
                throw new InvalidDataException("Unexpected reciprocal matches.");
            Console.WriteLine(JsonSerializer.Serialize(new { count, matches.Comparisons,
                milliseconds = watch.Elapsed.TotalMilliseconds, bytes = GC.GetTotalAllocatedBytes(true) - start }));
            return;
        }
        if (identities)
        {
            AddRepresentations(db, provider, representation, count);
            var faces = store.ListOccurrences(new(Limit: 52));
            var a = store.CreatePersonWithFaces("Alpha", [faces[0].FaceOccurrenceId]);
            var b = store.CreatePersonWithFaces(null, [faces[1].FaceOccurrenceId]);
            store.ChangePersonState(store.ReviewPersonState(b), ImageCatalog.Core.PersonState.Unknown);
            store.GroupPeople(new(descriptor.Identity), faces.Select(f => f.PhotographId).ToHashSet(), progress: null);
            var clock = Stopwatch.StartNew();
            double Lap() { double ms = clock.Elapsed.TotalMilliseconds; clock.Restart(); return ms; }
            var candidates = store.ListOccurrences(new(CandidatePerson: a, Limit: 50));
            var page = Lap();
            store.ReadAmbiguity(candidates.First().FaceOccurrenceId);
            var detail = Lap();
            store.ListPeople();
            var directory = Lap();
            store.SearchPeople(ImageCatalog.Core.PersonState.Unknown, null, false);
            var filter = Lap();
            store.PeopleCounts();
            store.UnknownPeopleCount();
            var counters = Lap();
            store.AssignFaces(a, candidates);
            var assign = Lap();
            store.DeletePerson(store.ReviewPersonState(a));
            var delete = Lap();
            store.ListPeople();
            store.ListOccurrences(new(PersonId: a));
            Console.WriteLine(JsonSerializer.Serialize(new { count, links = candidates.Count, page, detail, directory, filter, counters, assign, delete, refresh = Lap() }));
            return;
        }
        AddRepresentations(db, provider, representation, count - 5);
        var timer = Stopwatch.StartNew();
        long bytes = GC.GetTotalAllocatedBytes(precise: true);
        var initial = store.GroupPeople(new(descriptor.Identity));
        double initialMs = timer.Elapsed.TotalMilliseconds;
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - bytes;
        AddRepresentations(db, provider, representation, 5);
        timer.Restart();
        var incremental = store.GroupPeople(new(descriptor.Identity));
        double incrementalMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var replay = store.GroupPeople(new(descriptor.Identity));
        double replayMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var review = store.ReevaluatePeople(new(descriptor.Identity));
        double reviewMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var consolidation = store.FindConsolidations(new(descriptor.Identity));
        double consolidationMs = timer.Elapsed.TotalMilliseconds;
        if (initial.Created != 1 || incremental.Associated != 5 || replay.Transactions != 0)
            throw new InvalidDataException("Unexpected benchmark grouping.");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            count, initialMs, allocated, initial.SnapshotMilliseconds, initial.DecisionMilliseconds,
            initial.PublicationMilliseconds, initial.Transactions, incrementalMs,
            incrementalTransactions = incremental.Transactions, replayMs, initial.Comparisons, reviewMs, consolidationMs,
            reviewComparisons = review.Comparisons, pairComparisons = consolidation.Comparisons,
            replayTransactions = replay.Transactions, replay.ReferenceValidationMilliseconds
        }));
    }

    /// <summary>Populates a bounded number of missing rows with the same synthetic float32 representation.</summary>
    private static void AddRepresentations(Microsoft.Data.Sqlite.SqliteConnection db, Guid provider, byte[] representation, int count)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO RecognitionProcessing SELECT $provider,o.FaceOccurrenceId,randomblob(16),0,1,NULL,1,1,1,$blob
            FROM FaceOccurrence o LEFT JOIN RecognitionProcessing r USING(FaceOccurrenceId)
            WHERE r.FaceOccurrenceId IS NULL ORDER BY o.PhotographId LIMIT $count
            """;
        cmd.Parameters.AddWithValue("$provider", provider.ToByteArray(bigEndian: true));
        cmd.Parameters.AddWithValue("$blob", representation);
        cmd.Parameters.AddWithValue("$count", count);
        cmd.ExecuteNonQuery();
    }
}
