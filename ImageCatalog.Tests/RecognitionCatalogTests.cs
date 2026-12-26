using ImageCatalog.Core;
using ImageCatalog.FaceRecognition;
using ImageCatalog.Index;
using ImageMagick;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Tests;

/// <summary>Exercises the additive recognition migration and the catalog-only optimistic protocol.</summary>
internal static class RecognitionCatalogTests
{
    internal static readonly ProviderDescriptor Descriptor = new("fixture", "1", "model", new string('a', 64), 100, 1, 2);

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
        await CheckBusinessInvalidationAsync(folder, assert);
        CheckCleanupBoundary(folder, assert);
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
        Guid unknown = Guid.NewGuid();
        long beforeUnknown = store.WriteCount;
        assert(store.FindRecognitionProvider("unknown") is null, "Unknown identity lookup returns no provider.");
        Reject<KeyNotFoundException>(() => store.ReadRecognitionProcessing(unknown, observation));
        Reject<KeyNotFoundException>(() => store.RecordRecognitionProcessing(unknown, observation, null));
        Reject<KeyNotFoundException>(() => store.PruneRecognitionProcessing(unknown, 1));
        assert(store.WriteCount == beforeUnknown, "Unknown providers are rejected by all technical operations without a commit.");
        using (var db = Connect(store.Path))
        {
            try
            {
                Execute(db, $"""
                    INSERT INTO RecognitionProcessing(RecognitionProviderId,FaceOccurrenceId,RecognitionProcessingVersionId,PhotographRevision,State,Diagnostic,UpdatedUtc) VALUES({SqlId(unknown)},{SqlId(face)},randomblob(16),0,1,NULL,1)
                    """);
                assert(false, "SQLite must reject direct attempts with an unknown provider.");
            }
            catch (SqliteException ex)
            {
                assert(ex.SqliteExtendedErrorCode == 787, "The raw write is still protected by the provider foreign key.");
            }
        }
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
        assert(other.RecordRecognitionProcessing(id, observation, null) == RecognitionWriteResult.Conflict,
            "An independent writer needs the matching prior version to replace the state.");
        var shared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var equivalent = new[] { store, other }.Select(connection => Task.Run(async () =>
        {
            await shared.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return connection.RecordRecognitionProcessing(id, observation, failed.VersionId);
        })).ToArray();
        shared.SetResult();
        var equivalentResults = await Task.WhenAll(equivalent).WaitAsync(TimeSpan.FromSeconds(10));
        assert(equivalentResults.Count(result => result == RecognitionWriteResult.Saved) == 1 &&
            equivalentResults.Count(result => result == RecognitionWriteResult.Unchanged) == 1,
            "Two writes targeting the same state produce one commit and one equivalent result.");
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
        var intermediate = other.ReadRecognitionProcessing(id, observation);
        assert(other.RecordRecognitionProcessing(id, observation, intermediate.VersionId) == RecognitionWriteResult.Saved,
            "The state can return to a previous value using the current token.");
        var returned = store.ReadRecognitionProcessing(id, observation);
        assert(returned.VersionId != firstCompletion.VersionId &&
            store.RecordRecognitionProcessing(id, observation, failed.VersionId) == RecognitionWriteResult.Unchanged &&
            store.ReadRecognitionProcessing(id, observation) == returned &&
            store.RecordRecognitionProcessing(id, observation, failed.VersionId, RecognitionFailure.OperationFailed) == RecognitionWriteResult.Conflict,
            "An old token may observe an equivalent state but never changes the new version or its timestamp.");
        string backupPath = Path.ChangeExtension(store.Path, ".backup.imc");
        store.BackupTo(backupPath);
        var restored = CatalogStore.Restore(backupPath, Path.ChangeExtension(store.Path, ".restored.imc"));
        assert(restored.FindRecognitionProvider(Descriptor.Identity) == providers[0] &&
            restored.ReadRecognitionProcessing(id, observation) == store.ReadRecognitionProcessing(id, observation),
            "A v9 online backup and restore preserve registry entries and technical versions.");
        using (var db = Connect(store.Path)) Execute(db, "UPDATE Photograph SET Revision=Revision+1");
        var latest = other.ObserveRecognition(face)!;
        assert(store.ReadRecognitionProcessing(id, observation).State == RecognitionProcessingState.Obsolete &&
            store.ReadRecognitionProcessing(id, latest) == returned &&
            store.RecordRecognitionProcessing(id, observation, returned.VersionId) == RecognitionWriteResult.Obsolete,
            "A new photo revision preserves fresh state while refusing publication from the old observation.");
        var competing = other.RegisterRecognitionProvider(new("fixture", "2", "model", Descriptor.Sha256, 100, 1));
        assert(other.RecordRecognitionProcessing(competing.RecognitionProviderId, other.ObserveRecognition(face)!, null) == RecognitionWriteResult.Saved &&
            store.PruneRecognitionProcessing(id, 1) == 1 && store.PruneRecognitionProcessing(id, 1) == 0 &&
            store.ReadRecognitionProcessing(competing.RecognitionProviderId, latest).State == RecognitionProcessingState.Completed &&
            (await store.ReadAsync(photo, default)).Single().PersonAssociationId == association && notifications == 0,
            "Scoped cleanup retains other providers, confirmed links and quiet UI notifications.");
    }

    /// <summary>Uses the supported catalog APIs to invalidate observations and exercise protected history.</summary>
    private static async Task CheckBusinessInvalidationAsync(string parent, Action<bool, string> assert)
    {
        string folder = Directory.CreateDirectory(Path.Combine(parent, "business")).FullName;
        string original = Path.Combine(folder, "original.jpg");
        string moved = Path.Combine(folder, "moved.jpg");
        using var picture = new MagickImage(MagickColors.White, 20, 20);
        picture.Write(original);
        var store = CatalogStore.Create(Path.Combine(folder, "business.imc"));
        var root = store.GetOrAddRoot(folder);
        await new CatalogIndexer(store, root).RunAsync([original], default);
        Guid photo = store.FindPhotographId(original)!.Value;
        var provider = store.RegisterRecognitionProvider(Descriptor).RecognitionProviderId;
        var second = store.RegisterRecognitionProvider(new("alternative", "1", "model", Descriptor.Sha256, 100, 1)).RecognitionProviderId;
        var geometry = new DetectedFace(new(.1f, .1f, .5f, .5f), .8f);

        RecognitionObservation DetectAndRecord(string file)
        {
            var detection = PhotoFaceDetection.FromInference(file, SourceStamp.Read(file), 20, 20, "fixture", [geometry]);
            var face = store.ImportDetection(photo, detection).Single().FaceOccurrenceId;
            var observation = store.ObserveRecognition(face)!;
            assert(store.RecordRecognitionProcessing(provider, observation, null) == RecognitionWriteResult.Saved &&
                store.RecordRecognitionProcessing(second, observation, null) == RecognitionWriteResult.Saved,
                "Both providers record their state before the next detection is published.");
            return observation;
        }

        var eligible = DetectAndRecord(original);
        var protectedFace = DetectAndRecord(original);
        Guid person = store.CreatePersonWithFaces("Protégé", [protectedFace.FaceOccurrenceId]);
        byte[] portrait = picture.ToByteArray(MagickFormat.Png);
        store.SavePortraits([(protectedFace.FaceOccurrenceId, portrait)]);
        var current = DetectAndRecord(original);
        foreach (var invalid in new[] { eligible, current with { CatalogId = CatalogStore.Create(Path.Combine(folder, "other.imc")).CatalogId },
            current with { PhotographId = Guid.NewGuid() }, current with { DetectionId = Guid.NewGuid() } })
        {
            assert(store.ReadRecognitionProcessing(provider, invalid).State == RecognitionProcessingState.Obsolete &&
                store.RecordRecognitionProcessing(provider, invalid, null) == RecognitionWriteResult.Obsolete,
                "Detection replacement and incompatible catalog, photo or detection IDs prevent publication.");
        }

        assert(store.PruneDetections() is { Detections: 1, Occurrences: 1 }, "Only the unprotected historical detection is eligible.");
        using (var db = Connect(store.Path))
        {
            assert(CountAttempts(db, eligible.FaceOccurrenceId) == 0 &&
                (long)Scalar(db, $"SELECT count(*) FROM FaceOccurrence WHERE FaceOccurrenceId={SqlId(eligible.FaceOccurrenceId)}")! == 0 &&
                CountAttempts(db, protectedFace.FaceOccurrenceId) == 2 && CountAttempts(db, current.FaceOccurrenceId) == 2 &&
                (long)Scalar(db, "SELECT count(*) FROM RecognitionProvider")! == 2,
                "Pruning the eligible occurrence cascades to both providers and retains protected and current states.");
        }
        assert(store.PruneRecognitionProcessing(provider, 1000) == 2 &&
            store.ReadRecognitionProcessing(second, current).State == RecognitionProcessingState.Completed &&
            store.ListPeople().Single().PersonId == person &&
            (await store.ReadAsync(photo, default)).Single().FaceOccurrenceId == protectedFace.FaceOccurrenceId.ToString("N") &&
            store.GetPortrait(protectedFace.FaceOccurrenceId)!.Png.SequenceEqual(portrait) &&
            store.ListOccurrences(new()).Count == 2,
            "An explicit technical purge leaves all protected business data and the other provider intact.");

        var oldVersion = store.ReadRecognitionProcessing(second, current).VersionId;
        assert(store.PruneRecognitionProcessing(second, 1000) == 2 &&
            store.RecordRecognitionProcessing(second, current, null) == RecognitionWriteResult.Saved &&
            store.ReadRecognitionProcessing(second, current).VersionId != oldVersion &&
            store.RecordRecognitionProcessing(second, current, oldVersion, RecognitionFailure.OperationFailed) == RecognitionWriteResult.Conflict,
            "Deletion and recreation rotate the version and reject a stale token that would change the state.");

        await store.HashOriginalAsync(root, original, default);
        store.MovePhotograph(photo, root, "moved.jpg");
        assert(store.ObserveRecognition(current.FaceOccurrenceId) is null &&
            store.ListOccurrences(new(Current: true, VerificationPending: true)).Single().FaceOccurrenceId == current.FaceOccurrenceId &&
            store.RecordRecognitionProcessing(second, current, null) == RecognitionWriteResult.Obsolete,
            "Pending source continuity temporarily blocks technical publication while retaining current geometry.");
        File.Move(original, moved);
        var indexer = new CatalogIndexer(store, root, detectorIdentity: "fixture");
        assert((await indexer.RunAsync([moved], default)).Errors == 0, "The moved photo is indexed without errors.");
        var verified = store.ObserveRecognition(current.FaceOccurrenceId)!;
        assert(verified != current && store.ReadRecognitionProcessing(second, verified).State == RecognitionProcessingState.Completed,
            "Continuity verification produces a fresh observation and preserves technical state.");

        using var replacement = new MagickImage(MagickColors.Black, 20, 20);
        replacement.Write(moved);
        File.SetLastWriteTimeUtc(moved, File.GetLastWriteTimeUtc(moved).AddMinutes(1));
        await indexer.RunAsync([moved], default);
        assert(store.ObserveRecognition(verified.FaceOccurrenceId) is null &&
            store.RecordRecognitionProcessing(second, verified, null) == RecognitionWriteResult.Obsolete,
            "Reindexing modified pixels invalidates the previously verified occurrence.");
        var fresh = DetectAndRecord(moved);
        assert(fresh.FaceOccurrenceId != verified.FaceOccurrenceId &&
            store.ReadRecognitionProcessing(second, fresh).State == RecognitionProcessingState.Completed,
            "A new current detection can publish a fresh technical state.");
    }

    /// <summary>Seeds more technical rows than a purge may remove, without creating original or XMP files.</summary>
    private static void CheckCleanupBoundary(string folder, Action<bool, string> assert)
    {
        string work = Directory.CreateDirectory(Path.Combine(folder, "cleanup")).FullName;
        var store = CatalogStore.Create(Path.Combine(work, "bounded.imc"));
        var root = store.GetOrAddRoot(work);
        Guid first = store.RegisterRecognitionProvider(Descriptor).RecognitionProviderId;
        Guid second = store.RegisterRecognitionProvider(new("alternative", "1", "model", Descriptor.Sha256, 100, 1)).RecognitionProviderId;
        using var db = Connect(store.Path);
        RecognitionCatalogBenchmark.Seed(db, root.StorageRootId, 1001);
        Execute(db, $"""
            INSERT INTO RecognitionProcessing(RecognitionProviderId,FaceOccurrenceId,RecognitionProcessingVersionId,PhotographRevision,State,Diagnostic,UpdatedUtc) SELECT {SqlId(first)},FaceOccurrenceId,randomblob(16),0,1,NULL,1 FROM FaceOccurrence;
            INSERT INTO RecognitionProcessing(RecognitionProviderId,FaceOccurrenceId,RecognitionProcessingVersionId,PhotographRevision,State,Diagnostic,UpdatedUtc) SELECT {SqlId(second)},FaceOccurrenceId,randomblob(16),0,1,NULL,1
                FROM FaceOccurrence ORDER BY FaceOccurrenceId LIMIT 3
            """);
        int notifications = 0;
        store.PeopleChanged += _ => notifications++;
        store.FaceRegionsChanged += _ => notifications++;
        Reject<ArgumentOutOfRangeException>(() => store.PruneRecognitionProcessing(first, 0));
        Reject<ArgumentOutOfRangeException>(() => store.PruneRecognitionProcessing(first, 1001));
        var before = store.WriteCount;
        assert(store.PruneRecognitionProcessing(first, 1000) == 1000 &&
            store.PruneRecognitionProcessing(first, 1000) == 1 &&
            store.PruneRecognitionProcessing(first, 1000) == 0 && store.WriteCount == before + 2,
            "The purge observes its upper bound and the empty pass does not commit.");
        assert((long)Scalar(db, $"SELECT count(*) FROM RecognitionProcessing WHERE RecognitionProviderId={SqlId(second)}")! == 3 &&
            (long)Scalar(db, "SELECT count(*) FROM RecognitionProvider")! == 2 &&
            (long)Scalar(db, "SELECT count(*) FROM Photograph")! == 1001 &&
            (long)Scalar(db, "SELECT count(*) FROM FaceOccurrence")! == 1001 &&
            Directory.GetFiles(work, "*.xmp").Length == 0 && notifications == 0,
            "The purge preserves every business row and other provider state with no source files or gallery notifications.");
        assert(store.PruneRecognitionProcessing(second, 1) == 1, "The lower valid batch size removes exactly one row.");
    }

    /// <summary>Counts technical states of a fixture occurrence directly, including historical data.</summary>
    private static long CountAttempts(SqliteConnection db, Guid face) =>
        (long)Scalar(db, $"SELECT count(*) FROM RecognitionProcessing WHERE FaceOccurrenceId={SqlId(face)}")!;

    /// <summary>Formats a generated fixture UUID as a network-order SQL blob literal.</summary>
    private static string SqlId(Guid value) => $"x'{Convert.ToHexString(value.ToByteArray(bigEndian: true))}'";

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

        // Occupy the actual backup destination so CreateNew fails regardless of path limits.
        var blocked = CatalogStore.Create(Path.Combine(folder, "blocked.imc"));
        Guid backupId = Guid.NewGuid();
        string blockedBackup = blocked.Path + $".avant-v7-{backupId:N}.sqlite";
        File.WriteAllText(blockedBackup, "occupied");
        using (var db = Connect(blocked.Path))
        {
            Downgrade(db);
            Reject<IOException>(() => CatalogStore.Open(blocked.Path, integrityCheck: true, migrate: true, migrationBackupId: backupId));
            assert((long)Scalar(db, "PRAGMA user_version")! == 7 &&
                (long)Scalar(db, "SELECT SchemaVersion FROM CatalogInfo")! == 7 &&
                File.ReadAllText(blockedBackup) == "occupied", "Backup failure prevents any upgrade and preserves the existing destination.");
        }

        var direct = CatalogStore.Create(Path.Combine(folder, "direct.imc"));
        assert(CatalogStore.Open(direct.Path).CatalogId == direct.CatalogId,
            "A directly created v11 catalog passes the same structural validation as a migration.");
        using (var db = Connect(direct.Path))
            Reject<SqliteException>(() => Execute(db, """
                INSERT INTO RecognitionProvider(RecognitionProviderId,Provider,ImplementationVersion,Model,ModelSha256,ModelBytes,ContractVersion,TechnicalIdentity) VALUES(randomblob(16),'fixture','1','model','not-a-hash',100,1,'bad')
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
            assert((long)Scalar(db, "PRAGMA user_version")! == 12, "An incompatible v12 index is rejected without repair or version change.");
        }
    }

    /// <summary>Produces a v7 fixture from equivalent business DDL by removing only the two additive tables.</summary>
    internal static void Downgrade(SqliteConnection db)
    {
        RestoreV9PersonTables(db);
        Execute(db, "DROP TABLE RecognitionProcessing; DROP TABLE RecognitionProvider; PRAGMA user_version=7; UPDATE CatalogInfo SET SchemaVersion=7");
    }

    /// <summary>Restores the exact legacy DDL for migration fixtures built using the current API.</summary>
    internal static void RestoreV9PersonTables(SqliteConnection db)
    {
        if (Scalar(db, "SELECT 1 FROM sqlite_schema WHERE name='GroupingEpoch'") is null) return;
        var assembly = typeof(CatalogStore).Assembly;
        string Read(string name)
        {
            using var stream = assembly.GetManifestResourceStream(assembly.GetManifestResourceNames().Single(resource => resource.EndsWith(name)))!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        string tables = Read(".005.sql"), objects = Read(".005-objects.sql");
        var names = new List<string>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_schema WHERE type='trigger' AND name GLOB 'GroupingEpoch_*'";
            using var rows = command.ExecuteReader();
            while (rows.Read()) names.Add(rows.GetString(0));
        }
        foreach (var name in names) Execute(db, "DROP TRIGGER " + name);
        Execute(db, """
            DROP VIEW GroupingAssociationReview;
            DROP TABLE SearchAlbum; DROP TABLE PhotographFacts; DROP TABLE PersonLifecycle;
            DROP TABLE GroupingAmbiguity;
            DROP TABLE GroupingRejection;
            DROP TABLE AutomaticAssociationDecision;
            DROP TABLE GroupingEpoch;
            DROP VIEW ApplicablePersonAssociation;
            DROP TRIGGER Person_Representative;
            DROP TRIGGER Person_RepresentativeInsert;
            DROP TRIGGER PersonAssociation_RepresentativeDelete;
            DROP TRIGGER PersonAssociation_RepresentativeUpdate;
            ALTER TABLE PersonAssociation RENAME TO PersonAssociationPrevious;
            """);
        Execute(db, tables[tables.IndexOf("CREATE TABLE PersonAssociation", StringComparison.Ordinal)..
            tables.IndexOf("CREATE TABLE Keyword", StringComparison.Ordinal)]);
        Execute(db, "INSERT INTO PersonAssociation SELECT * FROM PersonAssociationPrevious; DROP TABLE PersonAssociationPrevious");
        Execute(db, objects[objects.IndexOf("CREATE UNIQUE INDEX UX_PersonAssociation_Face", StringComparison.Ordinal)..
            objects.IndexOf("CREATE INDEX IX_PhotographKeyword_Keyword", StringComparison.Ordinal)]);
        Execute(db, objects[objects.IndexOf("CREATE TRIGGER Person_Representative BEFORE", StringComparison.Ordinal)..
            objects.IndexOf("CREATE TRIGGER Photograph_SearchDelete", StringComparison.Ordinal)]);
        Execute(db, objects[objects.IndexOf("CREATE VIEW ApplicablePersonAssociation", StringComparison.Ordinal)..
            objects.IndexOf("CREATE INDEX IX_Photograph_CurrentDetection", StringComparison.Ordinal)]);
        Execute(db, "PRAGMA user_version=9; UPDATE CatalogInfo SET SchemaVersion=9");
    }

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
