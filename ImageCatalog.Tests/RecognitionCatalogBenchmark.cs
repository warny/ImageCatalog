using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.Index;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Tests;

/// <summary>Measures SQLite migration and the public recognition persistence path on synthetic catalogs.</summary>
internal static class RecognitionCatalogBenchmark
{
    /// <summary>Runs independent local scenarios without opening any photographs.</summary>
    internal static void Run()
    {
        foreach (int count in new[] { 100, 500, 5000, 50000 })
        {
            var directory = Directory.CreateTempSubdirectory("imagecatalog-recognition-benchmark-");
            try { Measure(directory.FullName, count); }
            finally { directory.Delete(recursive: true); }
        }
    }

    /// <summary>Separately measures creation, backup and full automatic migration.</summary>
    private static void Measure(string folder, int count)
    {
        string path = Path.Combine(folder, "synthetic.imc");
        var timer = Stopwatch.StartNew();
        var catalog = CatalogStore.Create(path);
        double createMs = timer.Elapsed.TotalMilliseconds;
        Guid root = catalog.GetOrAddRoot(folder).StorageRootId;
        using (var db = RecognitionCatalogTests.Connect(path))
        {
            RecognitionCatalogTests.Downgrade(db);
            Seed(db, root, count);
        }
        Checkpoint(path);
        long oldSize = new FileInfo(path).Length;
        timer.Restart();
        using (var source = RecognitionCatalogTests.Connect(path))
        using (var backup = new SqliteConnection("Data Source=" + Path.Combine(folder, "measurement.sqlite")))
        {
            backup.Open();
            source.BackupDatabase(backup);
        }
        double rawBackupMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        catalog = CatalogStore.Open(path);
        double migrationMs = timer.Elapsed.TotalMilliseconds;
        Checkpoint(path);
        long migratedSize = new FileInfo(path).Length;

        timer.Restart();
        Guid provider = catalog.RegisterRecognitionProvider(RecognitionCatalogTests.Descriptor).RecognitionProviderId;
        double registerMs = timer.Elapsed.TotalMilliseconds;
        Guid[] occurrences = ReadSample(path);
        var observations = occurrences.Select(face => catalog.ObserveRecognition(face)!).ToArray();
        timer.Restart();
        foreach (var observation in observations) catalog.RecordRecognitionProcessing(provider, observation, null);
        double writeMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        foreach (var observation in observations)
            if (catalog.ReadRecognitionProcessing(provider, observation).State != RecognitionProcessingState.Completed)
                throw new InvalidDataException("A benchmark attempt could not be read.");
        double readMs = timer.Elapsed.TotalMilliseconds;
        long beforeReplay = catalog.WriteCount;
        timer.Restart();
        foreach (var observation in observations)
            if (catalog.RecordRecognitionProcessing(provider, observation, null) != RecognitionWriteResult.Unchanged)
                throw new InvalidDataException("A benchmark replay was not idempotent.");
        double replayMs = timer.Elapsed.TotalMilliseconds;
        Checkpoint(path);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            count, attempts = observations.Length, createMs, rawBackupMs, migrationMs, registerMs, writeMs, readMs, replayMs,
            schemaBytes = migratedSize - oldSize, attemptBytes = new FileInfo(path).Length - migratedSize,
            commits = catalog.WriteCount, replayCommits = catalog.WriteCount - beforeReplay
        }));
    }

    /// <summary>Seeds one synthetic indexed photo and current occurrence per row using a bounded database fixture.</summary>
    internal static void Seed(SqliteConnection db, Guid root, int count)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<$count)
            INSERT INTO Photograph(PhotographId,StorageRootId,RelativePath,PathKey,FileName,FileLength,LastWriteUtc,MetadataState,Availability,IndexedUtc)
            SELECT randomblob(16),$root,'photo-'||i,$prefix||i,'photo-'||i,0,0,0,0,0 FROM n;
            INSERT INTO Detection(DetectionId,PhotographId,VersionKey,DetectorIdentity,SourceLength,SourceLastWriteUtc,Width,Height,CreatedUtc,Origin,OccurrenceCount)
            SELECT randomblob(16),PhotographId,randomblob(32),'fixture',0,0,20,20,0,0,1 FROM Photograph;
            UPDATE Photograph SET CurrentDetectionId=(SELECT DetectionId FROM Detection WHERE Detection.PhotographId=Photograph.PhotographId);
            INSERT INTO FaceOccurrence(FaceOccurrenceId,DetectionId,PhotographId,SortOrder,X,Y,Width,Height,Confidence)
            SELECT randomblob(16),DetectionId,PhotographId,0,0.1,0.1,0.5,0.5,0.8 FROM Detection
            """;
        cmd.Parameters.AddWithValue("$root", root.ToByteArray(bigEndian: true));
        cmd.Parameters.AddWithValue("$count", count);
        // PathKey follows the native path comparison policy of the catalog.
        cmd.Parameters.AddWithValue("$prefix", OperatingSystem.IsWindows() ? "PHOTO-" : "photo-");
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    /// <summary>Reads a fixed-size sample of occurrences for operation latency comparisons.</summary>
    private static Guid[] ReadSample(string path)
    {
        using var db = RecognitionCatalogTests.Connect(path);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT FaceOccurrenceId FROM FaceOccurrence ORDER BY FaceOccurrenceId LIMIT 100";
        using var rows = cmd.ExecuteReader();
        var result = new List<Guid>();
        while (rows.Read()) result.Add(new((byte[])rows[0], bigEndian: true));
        return result.ToArray();
    }

    /// <summary>Checkpoint fixture writes before measuring on-disk database size.</summary>
    private static void Checkpoint(string path)
    {
        using var db = RecognitionCatalogTests.Connect(path);
        RecognitionCatalogTests.Execute(db, "PRAGMA wal_checkpoint(TRUNCATE)");
    }
}
