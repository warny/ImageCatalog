using ImageCatalog.Core;
using ImageCatalog.FaceRecognition;
using ImageCatalog.FaceRecognition.SFace;
using System.Security.Cryptography;
using ImageCatalog.Index;
using ImageCatalog.RecognitionPipeline;
using ImageMagick;
using static ImageCatalog.Tests.RecognitionCatalogTests;

namespace ImageCatalog.Tests;

/// <summary>Exercises the photo-scoped protocol with deterministic interruptions and synthetic outputs.</summary>
internal static class IncrementalRecognitionTests
{
    private static readonly FaceLandmarks Landmarks = new(new(.342f,.462f), new(.656f,.460f),
        new(.5f,.64f), new(.371f,.825f), new(.631f,.823f));
    private static readonly DetectedFace Face = new(new(.2f,.3f,.6f,.6f), .9f, Landmarks);

    /// <summary>Verifies grouping, fresh replay, purge invalidation and conflict isolation.</summary>
    internal static async Task RunAsync(string directory, Action<bool, string> assert)
    {
        string folder = Directory.CreateDirectory(Path.Combine(directory, "incremental")).FullName;
        string original = Path.Combine(folder, "photo.png");
        using (var picture = new MagickImage(MagickColors.Red, 112, 112)) picture.Write(original);
        var catalog = CatalogStore.Create(Path.Combine(folder, "incremental.imc"));
        var root = catalog.GetOrAddRoot(folder);
        await new CatalogIndexer(catalog, root).RunAsync([original], default);
        Guid photo = catalog.FindPhotographId(original)!.Value;
        catalog.ImportDetection(photo, PhotoFaceDetection.FromInference(original, SourceStamp.Read(original), 112, 112,
            "fixture", [Face, Face, Face]));
        var provider = new SyntheticProvider();
        Guid id = catalog.RegisterRecognitionProvider(provider.Descriptor).RecognitionProviderId;
        var other = CatalogStore.Open(catalog.Path);
        int reads = 0;
        var pipeline = new IncrementalRecognition(catalog, provider, async (observation, token) =>
        {
            reads++;
            // An independent writer can reserve and commit while the raster is being acquired.
            other.RegisterRecognitionProvider(new("second", "1", "model", Descriptor.Sha256, 100, 1), token);
            return await AlignedFaceImage.OpenAsync(observation, token);
        });

        var empty = catalog.ReadRecognitionPhoto(id, photo);
        var legacyEmpty = catalog.ObserveRecognition(empty.Faces[0].Observation.FaceOccurrenceId)!;
        long before = catalog.WriteCount;
        assert(catalog.PruneRecognitionProcessing(id, 1) == 0 && catalog.WriteCount == before,
            "Empty maintenance does not commit or change the generation.");
        assert(other.InvalidateRecognitionProcessing(id, 1) == 0 && other.WriteCount == 1 &&
            catalog.PublishRecognitionPhoto(empty, Results(empty, 1)).Values.All(x => x == RecognitionWriteResult.Purged) &&
            catalog.RecordRecognitionProcessing(id, legacyEmpty, null) == RecognitionWriteResult.Purged,
            "An empty invalidation commits and prevents grouped and legacy publication with a null expected token.");
        var reopened = CatalogStore.Open(catalog.Path);
        assert(reopened.PublishRecognitionPhoto(empty, Results(empty, 1)).Values.All(x => x == RecognitionWriteResult.Purged),
            "Generation survives reopening.");

        var initial = await pipeline.RunAsync();
        assert(initial is { Persisted: 3, Calculated: 3, Reused: 0 } && reads == 1 && provider.Calls == 3 &&
            catalog.WriteCount == before + 1, "Three faces reuse one raster and commit one transaction.");
        var fresh = catalog.ReadRecognitionPhoto(id, photo);
        var freshFace = fresh.Faces[0];
        Guid freshId = freshFace.Observation.FaceOccurrenceId;
        assert(catalog.RecordRecognitionProcessing(id, catalog.ObserveRecognition(freshId)!, freshFace.Processing.VersionId,
                RecognitionFailure.OperationFailed) == RecognitionWriteResult.AlreadyFresh &&
            catalog.PublishRecognitionPhoto(fresh, [new(freshId, [1, 2])])[freshId] == RecognitionWriteResult.Unchanged &&
            catalog.PublishRecognitionPhoto(fresh, [new(freshId, [2, 1])])[freshId] == RecognitionWriteResult.AlreadyFresh &&
            catalog.WriteCount == before + 1,
            "Both APIs preserve a fresh vector, distinguish exact replay and avoid commits.");
        foreach (float[] invalid in (float[][])[[0, 0], [1], [1, 2, 3], [float.NaN, 1], [1, float.PositiveInfinity]])
        {
            bool rejected = false;
            try { catalog.PublishRecognitionPhoto(fresh, [new(freshId, invalid)]); }
            catch (ArgumentException) { rejected = true; }
            assert(rejected && catalog.WriteCount == before + 1, "The persistence boundary rejects invalid vectors.");
        }

        using (var db = Connect(catalog.Path))
            Execute(db, "UPDATE Photograph SET Title='Title',Description='Description',Revision=Revision+1");
        var repeated = await pipeline.RunAsync();
        assert(repeated is { Reused: 3, Calculated: 0, Persisted: 0, UnverifiedFreshPhotos: 1, VerifiedOriginals: 0 } && reads == 1 && provider.Calls == 3 &&
            catalog.WriteCount == before + 1 && catalog.ReadRecognitionPhoto(id, photo).Faces.Select(x => x.Processing)
                .SequenceEqual(fresh.Faces.Select(x => x.Processing)), "Editorial modifications preserve tokens, vectors and timestamps.");
        assert(catalog.PublishRecognitionPhoto(fresh, Results(fresh, 1)).Values.All(x => x == RecognitionWriteResult.Obsolete),
            "The same editorial modification invalidates publication from the old observation.");

        assert(other.InvalidateRecognitionProcessing(id, 1) == 1, "Targeted invalidation deletes one row.");
        var mixed = catalog.ReadRecognitionPhoto(id, photo);
        assert(mixed.Faces.Count(x => x.Processing is { State: RecognitionProcessingState.Completed, HasRepresentation: true }) == 2,
            "Generation is not a freshness dependency for untouched rows.");
        using var cancel = new CancellationTokenSource();
        provider.OnRepresent = () => cancel.Cancel();
        try { await pipeline.RunAsync(cancel.Token); assert(false, "Cancellation must be observed."); }
        catch (OperationCanceledException) { }
        assert(catalog.ReadRecognitionPhoto(id, photo).Faces.Count(x => x.Processing.State == RecognitionProcessingState.Missing) == 1,
            "Cancelled inference does not publish an error or embedding.");
        provider.OnRepresent = () => other.InvalidateRecognitionProcessing(id, 1);
        var purged = await pipeline.RunAsync();
        assert(purged is { Calculated: 1, Persisted: 0, Purged: 1 }, "Purge during inference rejects publication.");
        provider.OnRepresent = null;
        var resumed = await pipeline.RunAsync();
        assert(resumed is { Calculated: 2, Persisted: 2, Reused: 1 }, "Resume computes exactly the absent faces.");

        catalog.PruneRecognitionProcessing(id, 1000);
        var racing = catalog.ReadRecognitionPhoto(id, photo);
        var current = racing.Faces[0];
        assert(other.RecordRecognitionProcessing(id, catalog.ObserveRecognition(current.Observation.FaceOccurrenceId)!, null,
            RecognitionFailure.OperationFailed) == RecognitionWriteResult.Saved, "A concurrent connection changes one token.");
        before = catalog.WriteCount;
        var outcomes = catalog.PublishRecognitionPhoto(racing, Results(racing, 3));
        assert(outcomes[current.Observation.FaceOccurrenceId] == RecognitionWriteResult.Conflict &&
            outcomes.Values.Count(x => x == RecognitionWriteResult.Saved) == 2 && catalog.WriteCount == before + 1 &&
            catalog.ReadRecognitionPhoto(id, photo).Faces.Count(x => x.Processing.HasRepresentation) == 2,
            "An occurrence conflict preserves the other accepted writes in one commit.");

        var collision = catalog.ReadRecognitionPhoto(id, photo);
        var otherSnapshot = other.ReadRecognitionPhoto(id, photo);
        Guid failed = current.Observation.FaceOccurrenceId;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<RecognitionWriteResult>[] competitors =
        [
            CompeteAsync(catalog, collision, failed, gate.Task),
            CompeteAsync(other, otherSnapshot, failed, gate.Task)
        ];
        gate.SetResult();
        var competing = await Task.WhenAll(competitors).WaitAsync(TimeSpan.FromSeconds(10));
        assert(competing.Count(x => x == RecognitionWriteResult.Saved) == 1 &&
            competing.Count(x => x == RecognitionWriteResult.Unchanged) == 1,
            "An exact concurrent replay observes the result without issuing a second write.");

        catalog.PruneRecognitionProcessing(id, 1000);
        var rollback = catalog.ReadRecognitionPhoto(id, photo);
        using (var db = Connect(catalog.Path))
            Execute(db, $"""
                CREATE TRIGGER RejectTestRepresentation BEFORE INSERT ON RecognitionProcessing
                WHEN NEW.FaceOccurrenceId=X'{Convert.ToHexString(rollback.Faces[1].Observation.FaceOccurrenceId.ToByteArray(bigEndian: true))}'
                BEGIN SELECT RAISE(ABORT,'rollback fixture'); END;
                """);
        before = catalog.WriteCount;
        try { catalog.PublishRecognitionPhoto(rollback, Results(rollback, 2)); assert(false, "Rollback fixture must reject."); }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
        assert(catalog.WriteCount == before && catalog.ReadRecognitionPhoto(id, photo).Faces.All(x => x.Processing.State == RecognitionProcessingState.Missing),
            "An error on the second face rolls back the first write.");
        using (var db = Connect(catalog.Path)) Execute(db, "DROP TRIGGER RejectTestRepresentation");

        provider.OnRepresent = () => File.SetLastWriteTimeUtc(original, File.GetLastWriteTimeUtc(original).AddSeconds(10));
        var changed = await pipeline.RunAsync();
        assert(changed is { SourceChanged: 1, Calculated: 3, Persisted: 0 } &&
            catalog.ReadRecognitionPhoto(id, photo).Faces.All(x => x.Processing.State == RecognitionProcessingState.Missing),
            "External modification during inference refuses the entire photo publication.");
        provider.OnRepresent = null;
        File.SetLastWriteTimeUtc(original, new DateTime(rollback.Stamp!.ModifiedTicks, DateTimeKind.Utc));

        var migrationSource = catalog.ReadRecognitionPhoto(id, photo);
        catalog.PublishRecognitionPhoto(migrationSource,
            [new(migrationSource.Faces[0].Observation.FaceOccurrenceId, null, RecognitionFailure.OperationFailed),
             new(migrationSource.Faces[1].Observation.FaceOccurrenceId, [1, 0]),
             new(migrationSource.Faces[2].Observation.FaceOccurrenceId, [1, 0])]);

        using (var db = Connect(catalog.Path))
            Execute(db, "UPDATE Photograph SET ContentVersion=ContentVersion+1,Revision=Revision+1");
        var obsolete = catalog.ReadRecognitionPhoto(id, photo);
        var replacement = obsolete.Faces[1];
        assert(replacement.Processing is { State: RecognitionProcessingState.Obsolete, HasRepresentation: true } &&
            catalog.PublishRecognitionPhoto(obsolete, [new(replacement.Observation.FaceOccurrenceId, [2, 0])])
                [replacement.Observation.FaceOccurrenceId] == RecognitionWriteResult.Saved,
            "An obsolete vector can be replaced under a current observation and matching token.");
        var finalFace = catalog.ReadRecognitionPhoto(id, photo).Faces[2];
        var latestPhoto = catalog.ReadRecognitionPhoto(id, photo);
        catalog.PublishRecognitionPhoto(latestPhoto, [new(finalFace.Observation.FaceOccurrenceId, [3, 0])]);

        await CheckDirectoryScopeAsync(folder, assert);
        await CheckOccurrenceLimitAsync(catalog, photo, pipeline, provider, assert);
        CheckAlignment(assert);
        await CheckExifOrientationAsync(folder, assert);
        await CheckNativeRepresentationAsync(folder, assert);
        CheckV8Migration(catalog, id, photo, assert);
        var migrated = CatalogStore.Open(catalog.Path);
        var snapshot = migrated.ReadRecognitionPhoto(id, photo);
        using (var db = Connect(catalog.Path))
            Execute(db, "UPDATE Photograph SET Orientation=6,Revision=Revision+1");
        assert(migrated.ReadRecognitionPhoto(id, photo).Faces.All(x => x.Processing.State == RecognitionProcessingState.Obsolete) &&
            migrated.PublishRecognitionPhoto(snapshot, snapshot.Faces.Select(face =>
                new RecognitionPrepared(face.Observation.FaceOccurrenceId, null, RecognitionFailure.OperationFailed)).ToArray())
                .Values.All(x => x == RecognitionWriteResult.Obsolete),
            "A different effective orientation invalidates freshness and an outstanding publication.");
    }

    /// <summary>Checks captured folder boundaries and immutable recognition updates across storage roots.</summary>
    private static async Task CheckDirectoryScopeAsync(string folder, Action<bool, string> assert)
    {
        var scope = Path.Combine(folder, "Photos", "2009");
        var nested = Path.Combine(scope, "sub");
        var sibling = Path.Combine(folder, "Photos", "20090");
        var elsewhere = Path.Combine(folder, "other-root");
        var store = CatalogStore.Create(Path.Combine(folder, "scope.imc"));
        var firstRoot = store.GetOrAddRoot(Path.GetDirectoryName(scope)!);
        var secondRoot = store.GetOrAddRoot(elsewhere);
        foreach (var path in new[] { scope, nested, sibling, elsewhere })
        {
            Directory.CreateDirectory(path);
            string imagePath = Path.Combine(path, "a.png");
            using (var picture = new MagickImage(MagickColors.Red, 112, 112)) picture.Write(imagePath);
            await new CatalogIndexer(store, path == elsewhere ? secondRoot : firstRoot).RunAsync([imagePath], default);
        }
        var selection = store.CaptureRecognitionScope(scope);
        var recursive = store.CaptureRecognitionScope(scope, recursive: true);
        assert(selection.Count == 1 && recursive.Count == 2 && store.CaptureRecognitionScope().Count == 4 &&
            store.CaptureRecognitionScope(scope, recursive: true, root: secondRoot).Count == 0,
            "The snapshot respects directory boundaries, recursion and explicit root identity.");
        var updates = new CapturedProgress<RecognitionProgress>();
        await using var provider = new SyntheticProvider();
        var run = await new IncrementalRecognition(store, provider)
            .RunAsync(recursive.Select(photo => photo.PhotographId).ToArray(), updates);
        assert(run is { Examined: 2, NoDetection: 2, Calculated: 0 } &&
            updates.Values.Select(value => value.Examined).SequenceEqual([1, 2]) &&
            updates.Values.All(value => value.Total == 2 && value.Calculated == 0),
            "Only captured photos are examined, with immutable progress and no implicit detection.");
    }

    /// <summary>Checks defensive admission before any inference on an inconsistent imported detection.</summary>
    private static async Task CheckOccurrenceLimitAsync(CatalogStore catalog, Guid photo,
        IncrementalRecognition pipeline, SyntheticProvider provider, Action<bool, string> assert)
    {
        string photoId = Convert.ToHexString(photo.ToByteArray(bigEndian: true));
        using var db = Connect(catalog.Path);
        Execute(db, $"""
            WITH RECURSIVE n(i) AS (SELECT 3 UNION ALL SELECT i+1 FROM n WHERE i<512)
            INSERT INTO FaceOccurrence(FaceOccurrenceId,DetectionId,PhotographId,SortOrder,X,Y,Width,Height,Confidence)
            SELECT randomblob(16),CurrentDetectionId,PhotographId,n.i,0.1,0.1,0.5,0.5,0.8
            FROM Photograph CROSS JOIN n WHERE PhotographId=X'{photoId}'
            """);
        int before = provider.Calls;
        var report = await pipeline.RunAsync();
        assert(report is { TooManyOccurrences: 1, Calculated: 0, Skipped: 1 } && provider.Calls == before,
            "An oversized selection is skipped before decoding or inference.");
        Execute(db, $"DELETE FROM FaceOccurrence WHERE PhotographId=X'{photoId}' AND SortOrder>=3");
    }

    /// <summary>Checks planar channel layout and normalized coordinates on a non-square, multicolor raster.</summary>
    private static void CheckAlignment(Action<bool, string> assert)
    {
        const int width = 168, height = 120, edge = 112;
        byte[] pixels = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int offset = 3 * (y * width + x);
            pixels[offset] = (byte)x;
            pixels[offset + 1] = (byte)y;
            pixels[offset + 2] = 173;
        }
        // The landmark pattern matches the canonical 112px coordinates after separate x/y scaling.
        var landmarks = new FaceLandmarks(new(38.2946f / width, 51.6963f / height),
            new(73.5318f / width, 51.5014f / height), new(56.0252f / width, 71.7366f / height),
            new(41.5493f / width, 92.3655f / height), new(70.7299f / width, 92.2041f / height));
        var tensor = new AlignedFaceImage(pixels, width, height).Prepare(landmarks);
        const int center = 64 * edge + 48;
        assert(tensor[center] == 48 && tensor[center + edge * edge] == 64 && tensor[center + 2 * edge * edge] == 173,
            "Non-square geometry and separate R, G and B channels reach the intended tensor location.");
    }

    /// <summary>Checks that the recognition raster uses the same oriented dimensions as the detection.</summary>
    private static async Task CheckExifOrientationAsync(string folder, Action<bool, string> assert)
    {
        foreach (ushort orientation in (ushort[])[1, 6])
        {
            string path = Path.Combine(folder, $"orientation-{orientation}.jpg");
            using (var image = new MagickImage(MagickColors.Blue, 168, 120))
            {
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Orientation, orientation);
                image.SetProfile(exif);
                image.Orientation = (Orientation)orientation;
                image.Write(path);
            }
            var snapshot = new RecognitionPhoto(RecognitionPhotoStatus.Ready, Guid.NewGuid())
            {
                Path = path,
                Width = orientation == 1 ? 168u : 120u,
                Height = orientation == 1 ? 120u : 168u
            };
            var raster = await AlignedFaceImage.OpenAsync(snapshot, default);
            var tensor = raster.Prepare(Landmarks);
            int sample = 56 * 112 + 56;
            assert(tensor[sample] <= 2 && tensor[2 * 112 * 112 + sample] >= 253,
                "Recognition samples the correctly oriented non-square EXIF raster.");
        }
    }

    /// <summary>Runs the actual CPU provider with a constant non-biometric ONNX fixture.</summary>
    private static async Task CheckNativeRepresentationAsync(string folder, Action<bool, string> assert)
    {
        // A nonzero constant output validates the native path without using biometric data.
        byte[] graph = Convert.FromBase64String("CAg6jAEKNQoFc2hhcGUSA2ZjMSIPQ29uc3RhbnRPZlNoYXBlKhYKBXZhbHVlKgoIARABIgQAAIA/oAEEEglzeW50aGV0aWMqEAgCEAc4ATiAAUIFc2hhcGVaHgoEZGF0YRIWChQIARIQCgIIAQoCCAMKAghwCgIIcGIWCgNmYzESDwoNCAESCQoCCAEKAwiAAUICEA0=");
        string path = Path.Combine(folder, "native-representation.onnx");
        await File.WriteAllBytesAsync(path, graph);
        var descriptor = new ProviderDescriptor("test", "1", "constant", Convert.ToHexString(SHA256.HashData(graph)), graph.Length, 1, 128);
        await using var native = new SFaceProvider(path, null, false, descriptor, null);
        assert(await native.InitializeAsync() == ProviderStatus.Ready &&
            (await native.RepresentAsync([1])).Status == OperationStatus.InvalidInput,
            "The native CPU provider validates its input tensor dimensions.");
        var result = await native.RepresentAsync(new float[3 * 112 * 112]);
        var replay = await native.RepresentAsync(new float[3 * 112 * 112]);
        await native.DisposeAsync();
        assert(result is { Status: OperationStatus.Success, Value.Count: 128 } && result.Value.All(x => x == 1) && replay.Value!.SequenceEqual(result.Value),
            "Native inference returns a finite detached vector that survives provider disposal.");
        foreach (int? dimensions in (int?[])[null, 127, 256])
        {
            var incompatible = new ProviderDescriptor(descriptor.Provider, descriptor.ImplementationVersion, descriptor.Model,
                descriptor.Sha256, descriptor.ModelBytes, descriptor.ContractVersion, dimensions);
            await using var candidate = new SFaceProvider(path, null, false, incompatible, null);
            assert(await candidate.InitializeAsync() == ProviderStatus.Ready &&
                await candidate.RepresentAsync(new float[3 * 112 * 112]) is { Status: OperationStatus.IncompatibleOutput, Value: null },
                "The instance descriptor cannot misrepresent a 128-component native output.");
        }
    }

    /// <summary>Waits for both independent observations before publishing the contested occurrence.</summary>
    private static async Task<RecognitionWriteResult> CompeteAsync(CatalogStore store, RecognitionPhoto snapshot, Guid face, Task start)
    {
        await start;
        return store.PublishRecognitionPhoto(snapshot, [new(face, [1, 0])])[face];
    }

    /// <summary>Emits one finite neutral vector per observed occurrence.</summary>
    private static RecognitionPrepared[] Results(RecognitionPhoto photo, float value) =>
        photo.Faces.Select(face => new RecognitionPrepared(face.Observation.FaceOccurrenceId, [value, 0])).ToArray();

    /// <summary>Recreates exact v8 DDL with a mixture of current and obsolete historical states.</summary>
    private static void CheckV8Migration(CatalogStore catalog, Guid provider, Guid photo, Action<bool, string> assert)
    {
        using (var db = Connect(catalog.Path))
        {
            RestoreV9PersonTables(db);
            Execute(db, """
                CREATE TEMP TABLE oldProvider AS SELECT RecognitionProviderId,Provider,ImplementationVersion,Model,
                    ModelSha256,ModelBytes,ContractVersion,TechnicalIdentity FROM RecognitionProvider;
                CREATE TEMP TABLE oldProcessing AS SELECT RecognitionProviderId,FaceOccurrenceId,RecognitionProcessingVersionId,
                    PhotographRevision,State,Diagnostic,UpdatedUtc FROM RecognitionProcessing;
                UPDATE oldProcessing SET PhotographRevision=0 WHERE Diagnostic IS NOT NULL;
                DROP TABLE RecognitionProcessing;
                DROP TABLE RecognitionProvider;
                """);
            var assembly = typeof(CatalogStore).Assembly;
            using var stream = assembly.GetManifestResourceStream(assembly.GetManifestResourceNames().Single(name => name.EndsWith(".008.sql")))!;
            using var reader = new StreamReader(stream);
            Execute(db, reader.ReadToEnd());
            Execute(db, """
                INSERT INTO RecognitionProvider SELECT * FROM oldProvider;
                INSERT INTO RecognitionProcessing SELECT * FROM oldProcessing;
                PRAGMA user_version=8;
                UPDATE CatalogInfo SET SchemaVersion=8
                """);
        }
        var migrated = CatalogStore.Open(catalog.Path);
        var original = Descriptor;
        var historical = migrated.FindRecognitionProvider(original.Identity);
        assert(historical?.RecognitionProviderId == provider && historical.Descriptor.RepresentationDimensions is null &&
            migrated.RegisterRecognitionProvider(historical.Descriptor) == historical,
            "The historical v8 registration remains readable and idempotent after migration.");
        long before = migrated.WriteCount;
        bool rejected = false;
        try { migrated.RegisterRecognitionProvider(original); }
        catch (InvalidDataException) { rejected = true; }
        assert(rejected && migrated.WriteCount == before,
            "Declaring dimensions under the same historical identity is rejected without a commit.");
        var replacement = new ProviderDescriptor(original.Provider, original.ImplementationVersion, original.Model, original.Sha256,
            original.ModelBytes, original.ContractVersion + 1, original.RepresentationDimensions);
        var registered = migrated.RegisterRecognitionProvider(replacement);
        assert(registered.RecognitionProviderId != provider && registered.Descriptor.RepresentationDimensions == original.RepresentationDimensions &&
            migrated.FindRecognitionProvider(replacement.Identity) == registered &&
            migrated.FindRecognitionProvider(original.Identity) == historical,
            "A new contract registers independently and leaves the historical entry untouched.");
        var differentDimensions = new ProviderDescriptor(replacement.Provider, replacement.ImplementationVersion, replacement.Model,
            replacement.Sha256, replacement.ModelBytes, replacement.ContractVersion, 128);
        rejected = false;
        try { migrated.RegisterRecognitionProvider(differentDimensions); }
        catch (InvalidDataException) { rejected = true; }
        assert(rejected && migrated.FindRecognitionProvider(replacement.Identity) == registered,
            "An incompatible dimension change under the new identity is also rejected.");

        var states = migrated.ReadRecognitionPhoto(provider, photo).Faces.Select(face => face.Processing).ToArray();
        assert(states.Count(state => state.State == RecognitionProcessingState.Completed) == 2 &&
            states.Count(state => state.State == RecognitionProcessingState.Obsolete) == 1 &&
            states.All(state => state.VersionId is not null && !state.HasRepresentation),
            "V8 migration preserves technical tokens and only marks previously current results fresh. V8 had no vectors.");
    }

    /// <summary>Counts representation calls without using any actual biometric model.</summary>
    private sealed class SyntheticProvider : IFaceRepresentationProvider
    {
        public ProviderDescriptor Descriptor => RecognitionCatalogTests.Descriptor;
        public ProviderStatus Status => ProviderStatus.Ready;
        internal Action? OnRepresent { get; set; }
        internal int Calls { get; private set; }

        /// <summary>Reports availability without allocating native resources.</summary>
        public Task<ProviderStatus> InitializeAsync(CancellationToken cancellationToken = default) => Task.FromResult(Status);

        /// <summary>Runs the deterministic test action and returns an independent result.</summary>
        public Task<OperationResult<IReadOnlyList<float>>> RepresentAsync(float[] rgb, CancellationToken token = default)
        {
            Calls++;
            if (rgb[56 * 112 + 56] < 250 || rgb[112 * 112 + 56 * 112 + 56] > 1)
                throw new InvalidDataException("Expected planar RGB raster.");
            OnRepresent?.Invoke();
            return Task.FromResult(OperationResult<IReadOnlyList<float>>.Success(Array.AsReadOnly<float>([1, 2])));
        }

        /// <summary>Completes without native resources.</summary>
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
