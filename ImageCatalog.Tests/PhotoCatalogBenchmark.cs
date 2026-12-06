using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Faces;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageMagick;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Tests;

/// <summary>Measures metadata indexing, face cache import, and independent full-text lookup on synthetic local data.</summary>
internal static class PhotoCatalogBenchmark
{
    /// <summary>Runs each dataset at its stated size with no dependency on NAS or Ollama.</summary>
    internal static async Task RunAsync()
    {
        foreach (int count in (int[])[100, 500, 5000])
            await MeasureAsync(count, count == 100);
        MeasureLargeSearch();
    }

    /// <summary>Measures sparse synthetic JPEG indexing and an optional independent face cache and portrait pass.</summary>
    private static async Task MeasureAsync(int count, bool measureFaces)
    {
        var temp = Directory.CreateTempSubdirectory("imagecatalog-index-bench-");
        try
        {
            string folder = temp.CreateSubdirectory("photos").FullName;
            string template = Path.Combine(temp.FullName, "template.jpg");
            using (var picture = new MagickImage(MagickColors.Gray, 4000, 3000))
                picture.Write(template, MagickFormat.Jpeg);
            string[] paths = Enumerable.Range(0, count).Select(i => Path.Combine(folder, $"image-{i:D6}.jpg")).ToArray();
            const string xmp = """
                <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:dc="http://purl.org/dc/elements/1.1/">
                  <rdf:Description rdf:about=""><dc:title>Montagne enneigée</dc:title>
                  <dc:description>Photographie de synthèse</dc:description>
                  <dc:subject><rdf:Bag><rdf:li>neige</rdf:li><rdf:li>hiver</rdf:li><rdf:li>montagne</rdf:li></rdf:Bag></dc:subject>
                  </rdf:Description>
                </rdf:RDF>
                """;
            foreach (var path in paths)
            {
                File.Copy(template, path);
                File.WriteAllText(Path.ChangeExtension(path, ".xmp"), xmp);
            }
            var create = Stopwatch.StartNew();
            var catalog = CatalogStore.Create(Path.Combine(temp.FullName, "bench.sqlite"));
            Report("create", count, create, catalog);
            var root = catalog.GetOrAddRoot(folder);
            foreach (var stage in (string[])["index", "repeat"])
            {
                var watch = Stopwatch.StartNew();
                double prior = catalog.WriteTime.TotalMilliseconds;
                var beforeWrites = catalog.WriteCount;
                var stats = await new CatalogIndexer(catalog, root).RunAsync(paths, default, Console.Error.WriteLine);
                if (stats.Errors != 0) throw new InvalidDataException("L’indexation de mesure a échoué.");
                Report(stage, count, watch, catalog, stats, catalog.WriteTime.TotalMilliseconds - prior,
                    transactions: catalog.WriteCount - beforeWrites);
            }
            if (measureFaces)
            {
                var cache = new XmpFaceCache();
                var face = new DetectedFace(new(.2f, .2f, .3f, .4f), .8f);
                foreach (var path in paths)
                {
                    var result = PhotoFaceDetection.FromInference(path, SourceStamp.Read(path), 4000, 3000, "fixture", [face]);
                    await cache.SaveAsync(result, default);
                }
                var watch = Stopwatch.StartNew();
                var prior = catalog.WriteTime.TotalMilliseconds;
                var beforeWrites = catalog.WriteCount;
                var imported = await new CatalogIndexer(catalog, root, detectorIdentity: "fixture").RunAsync(paths, default);
                if (imported.Errors != 0) throw new InvalidDataException("L’import de caches de mesure a échoué.");
                Report("import", count, watch, catalog, imported, catalog.WriteTime.TotalMilliseconds - prior,
                    transactions: catalog.WriteCount - beforeWrites);
                watch.Restart();
                prior = catalog.WriteTime.TotalMilliseconds;
                beforeWrites = catalog.WriteCount;
                int decodes = 0;
                var portraits = await new CatalogIndexer(catalog, root, detectorIdentity: "fixture",
                    extractor: new FacePreviewExtractor(_ => decodes++)).RunAsync(paths, default, Console.Error.WriteLine);
                if (portraits.Errors != 0 || portraits.Portraits != count) throw new InvalidDataException("Portraits de mesure incomplets.");
                Report("portraits", count, watch, catalog, portraits, catalog.WriteTime.TotalMilliseconds - prior, decodes,
                    catalog.WriteCount - beforeWrites);
                var perf = new CatalogIndexer(catalog, root, detectorIdentity: "fixture",
                    extractor: new FacePreviewExtractor(_ => decodes++));
                foreach (var stage in (string[])["all-unchanged", "missing-portraits", "changed-companion"])
                {
                    if (stage == "missing-portraits")
                    {
                        using var db = new SqliteConnection("Data Source=" + catalog.Path + ";Pooling=False");
                        db.Open();
                        using var cmd = db.CreateCommand();
                        cmd.CommandText = "DELETE FROM FacePortrait WHERE FaceOccurrenceId IN (SELECT FaceOccurrenceId FROM FacePortrait LIMIT 10)";
                        cmd.ExecuteNonQuery();
                    }
                    if (stage == "changed-companion")
                        await new XmpSidecarWriter().WriteAsync(paths[0], new("Montagne modifiée", "Description", ["hiver", "neige", "montagne"]), null, default);
                    watch.Restart();
                    prior = catalog.WriteTime.TotalMilliseconds;
                    long transactions = catalog.WriteCount;
                    decodes = 0;
                    var stats = await perf.RunAsync(paths, default, Console.Error.WriteLine);
                    if (stats.Errors != 0) throw new InvalidDataException("Mesure incrémentale interrompue.");
                    Report(stage, count, watch, catalog, stats, catalog.WriteTime.TotalMilliseconds - prior, decodes,
                        catalog.WriteCount - transactions);
                }
            }
            MeasureQueries(catalog, count);
        }
        finally { temp.Delete(recursive: true); }
    }

    /// <summary>Builds a large relational dataset without creating or opening any image files.</summary>
    private static void MeasureLargeSearch()
    {
        var temp = Directory.CreateTempSubdirectory("imagecatalog-search-bench-");
        try
        {
            const int count = 50000;
            var catalog = CatalogStore.Create(Path.Combine(temp.FullName, "bench.sqlite"));
            var root = catalog.GetOrAddRoot(temp.FullName);
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = catalog.Path, Pooling = false, ForeignKeys = true
            }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<50000)
                    INSERT INTO Photograph(PhotographId,StorageRootId,RelativePath,PathKey,FileName,FileLength,LastWriteUtc,
                        Title,Description,MetadataState,Availability,IndexedUtc)
                    SELECT randomblob(16),$root,'photo-'||i,'photo-'||i,'photo-'||i,0,0,
                        CASE WHEN i%3=0 THEN 'Montagne enneigée' ELSE 'Vallée' END,'Photographie de synthèse',1,2,0 FROM seq
                    """;
                cmd.Parameters.AddWithValue("$root", root.StorageRootId.ToByteArray(bigEndian: true));
                cmd.ExecuteNonQuery();
            }
            var watch = Stopwatch.StartNew();
            catalog.RebuildSearch();
            Report("rebuild", count, watch, catalog, transactionMs: catalog.WriteTime.TotalMilliseconds,
                transactions: 1);
            MeasureQueries(catalog, count);
        }
        finally { temp.Delete(recursive: true); }
    }

    /// <summary>Measures warm queries with deterministic pagination, each using a separate connection.</summary>
    private static void MeasureQueries(CatalogStore catalog, int count)
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++)
            if (catalog.Search(new(Text: "montagne", Limit: 20, AfterRowId: i)).Count == 0)
                throw new InvalidDataException("Recherche de mesure vide.");
        Report("20-queries", count, watch, catalog);
    }

    /// <summary>Produces one JSON line distinguishing measured time, disk space and processing counts.</summary>
    private static void Report(string stage, int count, Stopwatch watch, CatalogStore store,
        CatalogIndexResult? stats = null, double transactionMs = 0, int decodes = 0, long transactions = 0)
    {
        using var process = Process.GetCurrentProcess();
        string wal = store.Path + "-wal";
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            stage, count, ms = watch.Elapsed.TotalMilliseconds, transactionMs, transactions, stats, decodes,
            bytes = new FileInfo(store.Path).Length, walBytes = File.Exists(wal) ? new FileInfo(wal).Length : 0,
            workingSet = process.WorkingSet64, peak = process.PeakWorkingSet64
        }));
    }
}
