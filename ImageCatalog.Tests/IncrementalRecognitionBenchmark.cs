using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.Index;
using static ImageCatalog.Tests.RecognitionCatalogTests;

namespace ImageCatalog.Tests;

/// <summary>Measures the photo-scoped SQLite protocol independently of file I/O and inference.</summary>
internal static class IncrementalRecognitionBenchmark
{
    /// <summary>Measures small, mixed and large catalogs using bounded samples.</summary>
    internal static void Run()
    {
        foreach (var (photos, faces, sample) in ((int, int, int)[])[(1,1,1),(1,5,1),(1,20,1),(500,1,500),(50000,1,100)])
        {
            var folder = Directory.CreateTempSubdirectory("imagecatalog-r3b-benchmark-");
            try { Measure(folder.FullName, photos, faces, sample); }
            finally { folder.Delete(recursive: true); }
        }
    }

    /// <summary>Measures selection, read, write, fresh replay and a sparse resume on a synthetic fixture.</summary>
    private static void Measure(string folder, int photos, int faces, int sample)
    {
        var catalog = CatalogStore.Create(Path.Combine(folder, "bench.imc"));
        var root = catalog.GetOrAddRoot(folder);
        using (var db = Connect(catalog.Path))
        {
            RecognitionCatalogBenchmark.Seed(db, root.StorageRootId, photos);
            if (faces > 1)
            {
                Execute(db, $"""
                    UPDATE Detection SET OccurrenceCount={faces};
                    WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<{faces}-1)
                    INSERT INTO FaceOccurrence(FaceOccurrenceId,DetectionId,PhotographId,SortOrder,X,Y,Width,Height,Confidence)
                    SELECT randomblob(16),DetectionId,PhotographId,n.i,0.1,0.1,0.5,0.5,0.8 FROM Detection CROSS JOIN n
                    """);
            }
        }
        Guid provider = catalog.RegisterRecognitionProvider(Descriptor).RecognitionProviderId;
        var timer = Stopwatch.StartNew();
        var ids = catalog.ListRecognitionPhotographs(0, sample, out _);
        double selectionMs = timer.Elapsed.TotalMilliseconds;
        long before = catalog.WriteCount;
        long memory = Environment.WorkingSet;
        double readMs = 0, publishMs = 0;
        foreach (Guid id in ids)
        {
            timer.Restart();
            var photo = catalog.ReadRecognitionPhoto(provider, id);
            readMs += timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            catalog.PublishRecognitionPhoto(photo, Work(photo));
            publishMs += timer.Elapsed.TotalMilliseconds;
        }
        long commits = catalog.WriteCount - before;
        timer.Restart();
        foreach (Guid id in ids)
            if (Work(catalog.ReadRecognitionPhoto(provider, id)).Length != 0)
                throw new InvalidDataException("A fresh fixture unexpectedly requires work.");
        double replayMs = timer.Elapsed.TotalMilliseconds;
        catalog.PruneRecognitionProcessing(provider, 1);
        timer.Restart();
        int resumed = 0;
        foreach (Guid id in ids)
        {
            var photo = catalog.ReadRecognitionPhoto(provider, id);
            var work = Work(photo);
            resumed += work.Length;
            catalog.PublishRecognitionPhoto(photo, work);
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            photos, faces, sample, selectionMs, readMs, publishMs, replayMs, commits, resumed,
            resumeMs = timer.Elapsed.TotalMilliseconds, workingSetDelta = Environment.WorkingSet - memory
        }));
    }

    /// <summary>Builds a fixed synthetic representation only for rows requiring work.</summary>
    private static RecognitionPrepared[] Work(RecognitionPhoto photo) =>
        photo.Faces.Where(face => !face.Processing.HasRepresentation).Select(face =>
            new RecognitionPrepared(face.Observation.FaceOccurrenceId, [1f, 2f])).ToArray();
}
