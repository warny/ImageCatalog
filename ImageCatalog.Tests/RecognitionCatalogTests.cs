using ImageCatalog.Core;
using ImageCatalog.FaceRecognition;
using ImageCatalog.Index;
using ImageMagick;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Tests;

/// <summary>Exercises the additive recognition migration and the catalog-only optimistic protocol.</summary>
internal static class RecognitionCatalogTests
{
    internal static readonly ProviderDescriptor Descriptor = new("fixture", "1", "model", new string('a', 64), 100, 1);

    /// <summary>Uses synthetic data and removes the original before recognition operations.</summary>
    internal static async Task RunAsync(string temporary, Action<bool, string> assert)
    {
        string folder = Directory.CreateDirectory(Path.Combine(temporary, "recognition-catalog")).FullName;
        string original = Path.Combine(folder, "fixture.jpg");
        using (var picture = new MagickImage(MagickColors.White, 20, 20))
        {
            picture.Write(original);
            string companion = Path.ChangeExtension(original, ".xmp");
            const string xmp = """
                <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:dc="http://purl.org/dc/elements/1.1/">
                  <rdf:Description rdf:about=""><dc:title>persistancefixture</dc:title></rdf:Description>
                </rdf:RDF>
                """;
            File.WriteAllText(companion, xmp);
            var store = CatalogStore.Create(Path.Combine(folder, "history.imc"));
            var root = store.GetOrAddRoot(folder);
            await new CatalogIndexer(store, root).RunAsync([original], default);
            Guid photo = store.FindPhotographId(original)!.Value;
            var face = new DetectedFace(new(.1f, .1f, .5f, .5f), .8f);
            var stamp = SourceStamp.Read(original);
            Guid old = store.ImportDetection(photo, PhotoFaceDetection.FromInference(original, stamp, 20, 20, "old", [face]))
                .Single().FaceOccurrenceId;
            var source = store.CreatePersonWithFaces("Source", [old]);
            var target = store.CreatePersonWithFaces("Destination", []);
            store.SetRepresentative(source, old);
            store.MergePeople(source, target);
            byte[] portrait = picture.ToByteArray(MagickFormat.Png);
            store.SavePortraits([(old, portrait)]);
            Guid current = store.ImportDetection(photo, PhotoFaceDetection.FromInference(original, stamp, 20, 20, "current", [face, face]))
                .First().FaceOccurrenceId;
            Guid association = (await store.ReadAsync(photo, default)).Single().PersonAssociationId;
            var journal = store.PersonOperations(target).Single();
            File.Delete(original);

            using (var uncheckpointed = Connect(store.Path))
            {
                Downgrade(uncheckpointed);
                Execute(uncheckpointed, "UPDATE Person SET Notes='WAL fixture' WHERE Notes IS NULL");
                var migrated = CatalogStore.Open(store.Path);
                string backup = Directory.GetFiles(folder, "history.imc.avant-v7-*.sqlite").Single();
                using var saved = Connect(backup);
                assert((long)Scalar(saved, "PRAGMA user_version")! == 7 &&
                    (long)Scalar(saved, "SELECT count(*) FROM Person WHERE Notes='WAL fixture'")! == 2 &&
                    ((byte[])Scalar(saved, "SELECT CatalogId FROM CatalogInfo")!).SequenceEqual(store.CatalogId.ToByteArray(bigEndian: true)) &&
                    (long)Scalar(saved, "SELECT CatalogPrefix FROM CatalogInfo")! == store.CatalogPrefix &&
                    (string?)Scalar(saved, "PRAGMA quick_check") == "ok",
                    "The automatic backup is validated v7 and contains committed WAL data, catalog ID and prefix.");
                assert(migrated.CatalogId == store.CatalogId && migrated.CatalogPrefix == store.CatalogPrefix &&
                    migrated.ResolvePersonId(source) == target && migrated.PersonOperations(target).Single() == journal &&
                    (await migrated.ReadAsync(photo, default)).Single().PersonAssociationId == association &&
                    migrated.Search(new(Text: "persistancefixture")).Single().PhotographId == photo &&
                    File.ReadAllText(companion) == xmp &&
                    migrated.GetPortrait(old)!.Png.SequenceEqual(portrait) && migrated.ObserveRecognition(old) is null,
                    "Migration preserves identities, journal, historical occurrences, links, portraits and search.");

                await CheckPersistenceAsync(migrated, current, photo, association, assert);
                assert(migrated.PruneDetections().Detections == 0 && migrated.GetPortrait(old) is not null,
                    "Detection cleanup still preserves the historical occurrence linked to a confirmed person.");
            }
        }
        CheckMigrationFailures(folder, assert);
    }

    /// <summary>Checks two independent connections, causal versioning and selective cleanup.</summary>
    private static async Task CheckPersistenceAsync(CatalogStore store, Guid face, Guid photo, Guid association, Action<bool, string> assert)
    {
        var other = CatalogStore.Open(store.Path);
        int notifications = 0;
        store.PeopleChanged += _ => notifications++;
        var providers = await Task.WhenAll(Task.Run(() => store.RegisterRecognitionProvider(Descriptor)),
            Task.Run(() => other.RegisterRecognitionProvider(Descriptor)));
        Guid id = providers[0].RecognitionProviderId;
        assert(providers[0] == providers[1] && store.WriteCount + other.WriteCount == 1 &&
            other.FindRecognitionProvider(Descriptor.Identity) == providers[0] &&
            new CatalogIdGenerator(store.CatalogPrefix).Apply(id) == id && id.Version == 7,
            "Concurrent registration is canonical, idempotent and uses the catalog UUID generator.");
        Reject<InvalidDataException>(() => other.RegisterRecognitionProvider(new("fixture", "1", "model", Descriptor.Sha256, 101, 1)));
        var observation = store.ObserveRecognition(face)!;
        assert(observation.PhotographId == photo && store.ReadRecognitionProcessing(id, observation).State == RecognitionProcessingState.Missing,
            "An unprocessed current occurrence has no persistent state.");
        Reject<ArgumentOutOfRangeException>(() => store.RecordRecognitionProcessing(id, observation, null, (RecognitionFailure)99));
        Reject<SqliteException>(() => store.RecordRecognitionProcessing(Guid.NewGuid(), observation, null));
        Reject<ArgumentOutOfRangeException>(() => store.PruneRecognitionProcessing(id, 1001));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Reject<OperationCanceledException>(() => store.RecordRecognitionProcessing(id, observation, null, token: cancelled.Token));
        assert(store.ReadRecognitionProcessing(id, observation).State == RecognitionProcessingState.Missing,
            "Invalid, foreign and cancelled writes leave no attempt behind.");
        assert(store.RecordRecognitionProcessing(id, observation, null, RecognitionFailure.OperationFailed) == RecognitionWriteResult.Saved,
            "A retryable failure is stored without reopening a missing original.");
        var failed = other.ReadRecognitionProcessing(id, observation);
        long writes = other.WriteCount;
        assert(failed is { State: RecognitionProcessingState.RetryableFailure, Failure: RecognitionFailure.OperationFailed } &&
            other.RecordRecognitionProcessing(id, observation, null, RecognitionFailure.OperationFailed) == RecognitionWriteResult.Unchanged &&
            other.ReadRecognitionProcessing(id, observation) == failed && other.WriteCount == writes,
            "Replay preserves the existing timestamp and version and publishes no write.");
        assert(other.RecordRecognitionProcessing(id, observation, null) == RecognitionWriteResult.Conflict &&
            other.RecordRecognitionProcessing(id, observation, failed.VersionId) == RecognitionWriteResult.Saved,
            "An independent writer needs the matching prior version to replace the state.");
        var firstCompletion = store.ReadRecognitionProcessing(id, observation);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var competitors = new[] { store, other }.Select((connection, index) => Task.Run(async () =>
        {
            await start.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return connection.RecordRecognitionProcessing(id, observation, firstCompletion.VersionId,
                index == 0 ? RecognitionFailure.ResourceUnavailable : RecognitionFailure.IncompatibleOutput);
        })).ToArray();
        start.SetResult();
        var outcomes = await Task.WhenAll(competitors).WaitAsync(TimeSpan.FromSeconds(10));
        assert(outcomes.Count(result => result == RecognitionWriteResult.Saved) == 1 &&
            outcomes.Count(result => result == RecognitionWriteResult.Conflict) == 1,
            "Two writes with the same prior version admit exactly one conflicting replacement.");
        string backupPath = Path.ChangeExtension(store.Path, ".backup.imc");
        store.BackupTo(backupPath);
        var restored = CatalogStore.Restore(backupPath, Path.ChangeExtension(store.Path, ".restored.imc"));
        assert(restored.FindRecognitionProvider(Descriptor.Identity) == providers[0] &&
            restored.ReadRecognitionProcessing(id, observation) == store.ReadRecognitionProcessing(id, observation),
            "A v8 online backup and restore preserve registry entries and technical versions.");
        using (var db = Connect(store.Path)) Execute(db, "UPDATE Photograph SET Revision=Revision+1");
        var latest = other.ObserveRecognition(face)!;
        assert(store.ReadRecognitionProcessing(id, observation).State == RecognitionProcessingState.Obsolete &&
            store.ReadRecognitionProcessing(id, latest).State == RecognitionProcessingState.Obsolete &&
            store.RecordRecognitionProcessing(id, observation, firstCompletion.VersionId) == RecognitionWriteResult.Obsolete,
            "A new photo revision makes prior state obsolete and refuses deferred publication.");
        var competing = other.RegisterRecognitionProvider(new("fixture", "2", "model", Descriptor.Sha256, 100, 1));
        assert(other.RecordRecognitionProcessing(competing.RecognitionProviderId, latest, null) == RecognitionWriteResult.Saved &&
            store.PruneRecognitionProcessing(id, 1) == 1 && store.PruneRecognitionProcessing(id, 1) == 0 &&
            store.ReadRecognitionProcessing(competing.RecognitionProviderId, latest).State == RecognitionProcessingState.Completed &&
            (await store.ReadAsync(photo, default)).Single().PersonAssociationId == association && notifications == 0,
            "Scoped cleanup retains other providers, confirmed links and quiet UI notifications.");
    }

    /// <summary>Forces deterministic backup and late upgrade failures and rejects incompatible v8 DDL.</summary>
    private static void CheckMigrationFailures(string folder, Action<bool, string> assert)
    {
        var late = CatalogStore.Create(Path.Combine(folder, "late.imc"));
        using (var db = Connect(late.Path))
        {
            Downgrade(db);
            Execute(db, "CREATE TABLE RecognitionProcessing (Unexpected INTEGER)");
            Reject<SqliteException>(() => CatalogStore.Open(late.Path));
            assert((long)Scalar(db, "PRAGMA user_version")! == 7 &&
                (long)Scalar(db, "SELECT count(*) FROM sqlite_schema WHERE name='RecognitionProvider'")! == 0,
                "A failure after the first additive statement rolls the migration back to v7.");
        }

        // The original filename fits; the generated sibling backup exceeds the filesystem component limit.
        var blocked = CatalogStore.Create(Path.Combine(folder, new string('b', 235) + ".imc"));
        using (var db = Connect(blocked.Path))
        {
            Downgrade(db);
            Reject<IOException>(() => CatalogStore.Open(blocked.Path));
            assert((long)Scalar(db, "PRAGMA user_version")! == 7 &&
                (long)Scalar(db, "SELECT SchemaVersion FROM CatalogInfo")! == 7, "Backup failure prevents any upgrade.");
        }

        var direct = CatalogStore.Create(Path.Combine(folder, "direct.imc"));
        assert(CatalogStore.Open(direct.Path).CatalogId == direct.CatalogId,
            "A directly created v8 catalog passes the same structural validation as a migration.");
        using (var db = Connect(direct.Path))
            Reject<SqliteException>(() => Execute(db, """
                INSERT INTO RecognitionProvider VALUES(randomblob(16),'fixture','1','model','not-a-hash',100,1,'bad')
                """));

        var six = CatalogStore.Create(Path.Combine(folder, "historical-six.imc"));
        Guid historicalPerson = six.CreatePersonWithFaces("Historique", []);
        using (var db = Connect(six.Path))
        {
            Downgrade(db);
            Execute(db, "DROP TABLE PersonOperation; DROP TABLE PersonMerge; PRAGMA user_version=6; UPDATE CatalogInfo SET SchemaVersion=6");
        }
        var migrated = CatalogStore.Open(six.Path);
        assert(migrated.CatalogId == six.CatalogId && migrated.CatalogPrefix == six.CatalogPrefix &&
            migrated.SearchPeople("Historique", true).Single().PersonId == historicalPerson &&
            migrated.PersonOperations(historicalPerson).Count == 0 &&
            migrated.RegisterRecognitionProvider(Descriptor).Descriptor == Descriptor,
            "The supported v6 migration installs both later schemas without replacing existing identities.");

        var bad = CatalogStore.Create(Path.Combine(folder, "bad.imc"));
        using (var db = Connect(bad.Path))
        {
            Execute(db, "DROP INDEX IX_RecognitionProcessing_FaceOccurrence");
            Reject<InvalidDataException>(() => CatalogStore.Open(bad.Path));
            assert((long)Scalar(db, "PRAGMA user_version")! == 8, "An incompatible v8 index is rejected without repair or version change.");
        }
    }

    /// <summary>Produces a v7 fixture from equivalent business DDL by removing only the two additive tables.</summary>
    internal static void Downgrade(SqliteConnection db) =>
        Execute(db, "DROP TABLE RecognitionProcessing; DROP TABLE RecognitionProvider; PRAGMA user_version=7; UPDATE CatalogInfo SET SchemaVersion=7");

    /// <summary>Opens a non-pooled fixture connection with foreign keys enabled.</summary>
    internal static SqliteConnection Connect(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, ForeignKeys = true }.ToString());
        db.Open();
        return db;
    }

    /// <summary>Runs a fixture SQL statement and disposes its command.</summary>
    internal static void Execute(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Reads one fixture scalar.</summary>
    private static object? Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    /// <summary>Requires a typed failure rather than silently accepting an invalid operation.</summary>
    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
