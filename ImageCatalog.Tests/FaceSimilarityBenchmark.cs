using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ImageCatalog.FaceRecognition;
using ImageCatalog.Index;
using static ImageCatalog.Tests.RecognitionCatalogTests;

namespace ImageCatalog.Tests;

/// <summary>Measures the local exact-search path on 128-dimensional synthetic representations.</summary>
internal static class FaceSimilarityBenchmark
{
    /// <summary>Measures first access and repeated warm scans over personal catalog sizes.</summary>
    internal static void Run()
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription,
            RuntimeInformation.ProcessArchitecture, Environment.ProcessorCount
        }));
        foreach (int count in (int[])[100, 500, 1000, 2500, 5000])
        {
            var directory = Directory.CreateTempSubdirectory("imagecatalog-similarity-");
            try { Measure(directory.FullName, count); }
            finally { directory.Delete(recursive: true); }
        }
    }

    /// <summary>Seeds one synthetic representation per photo and measures the detached query, ranks and memory.</summary>
    private static void Measure(string folder, int count)
    {
        var store = CatalogStore.Create(Path.Combine(folder, "similarity.imc"));
        var descriptor = new ProviderDescriptor("benchmark", "1", "fixture", new string('b', 64), 100, 1, 128);
        Guid provider = store.RegisterRecognitionProvider(descriptor).RecognitionProviderId;
        Guid root = store.GetOrAddRoot(folder).StorageRootId;
        Guid target;
        using (var db = Connect(store.Path))
        {
            RecognitionCatalogBenchmark.Seed(db, root, count);
            using var command = db.CreateCommand();
            command.CommandText = """
                INSERT INTO RecognitionProcessing(RecognitionProviderId,FaceOccurrenceId,RecognitionProcessingVersionId,
                    PhotographRevision,State,UpdatedUtc,ContentVersion,EffectiveOrientation,Representation)
                SELECT $provider,FaceOccurrenceId,randomblob(16),0,1,1,1,1,$blob FROM FaceOccurrence
                """;
            byte[] blob = new byte[128 * sizeof(float)];
            for (int i = 0; i < 128; i++) BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(i * 4), i + 1);
            command.Parameters.AddWithValue("$provider", provider.ToByteArray(bigEndian: true));
            command.Parameters.AddWithValue("$blob", blob);
            command.ExecuteNonQuery();
            using (var first = db.CreateCommand())
            {
                first.CommandText = "SELECT FaceOccurrenceId FROM FaceOccurrence LIMIT 1";
                target = new((byte[])first.ExecuteScalar()!, bigEndian: true);
            }
            if (count == 5000)
            {
                command.CommandText = "EXPLAIN QUERY PLAN " + CatalogStore.SimilarityRowsSql;
                command.Parameters.AddWithValue("$bytes", blob.Length);
                using var rows = command.ExecuteReader();
                while (rows.Read()) Console.WriteLine(rows.GetString(3));
            }
        }

        long started = Stopwatch.GetTimestamp();
        store = CatalogStore.Open(store.Path, integrityCheck: false, migrate: false);
        double open = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var samples = new List<double[]>();
        for (int i = 0; i < 10; i++)
        {
            var phases = new Dictionary<string, TimeSpan>();
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            var snapshot = store.ReadFaceSimilaritySnapshot(descriptor.Identity, default, null, (phase, duration) => phases.Add(phase, duration));
            long snapshotBytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (snapshot.Count != count) throw new InvalidDataException("Unexpected benchmark snapshot size.");
            started = Stopwatch.GetTimestamp();
            snapshot.Search(target, 10);
            double single = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            started = Stopwatch.GetTimestamp();
            for (int j = 0; j < 20; j++) snapshot.Search(target, 10);
            double repeated = Stopwatch.GetElapsedTime(started).TotalMilliseconds / 20;
            started = Stopwatch.GetTimestamp();
            snapshot.Search(target, count);
            double all = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            samples.Add([phases["read"].TotalMilliseconds, phases["decode"].TotalMilliseconds,
                phases["prepare"].TotalMilliseconds, single, repeated, all, snapshotBytes]);
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            count, open, first = samples[0], median = Quantile(samples.Skip(1), .5),
            p90 = Quantile(samples.Skip(1), .9), metrics = (string[])["readMs", "decodeMs", "prepareMs",
                "top10Ms", "twentyMeanMs", "allRanksMs", "snapshotAllocatedBytes"]
        }));
    }

    /// <summary>Computes a nearest-rank summary per measurement column.</summary>
    private static double[] Quantile(IEnumerable<double[]> samples, double quantile)
    {
        double[][] rows = samples.ToArray();
        int rank = (int)double.Ceiling(rows.Length * quantile) - 1;
        return Enumerable.Range(0, rows[0].Length).Select(i => rows.Select(row => row[i]).Order().ElementAt(rank)).ToArray();
    }
}
