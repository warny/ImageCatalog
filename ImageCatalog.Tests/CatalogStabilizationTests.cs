using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageMagick;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Tests;

/// <summary>Exercises stabilization invariants with real SQLite and test-controlled publication ordering.</summary>
internal static class CatalogStabilizationTests
{
    /// <summary>Runs root, concurrency, lifecycle and migration scenarios.</summary>
    internal static async Task RunAsync(string folder, Action<bool, string> assert)
    {
        string work = Directory.CreateDirectory(Path.Combine(folder, "catalog-stabilization")).FullName;
        await CheckRootsAsync(work, assert);
        await CheckConcurrencyAsync(work, assert);
        await CheckLifecycleAsync(work, assert);
        await CheckCompanionSnapshotsAsync(work, assert);
        await CheckRetiredCompanionAsync(work, assert);
        await CheckDeferredIdentityAsync(work, assert);
        await CheckSnapshotRacesAsync(work, assert);
        await CheckVerifiedMoveAsync(work, assert);
        await CheckWholePhotoAssociationsAsync(work, assert);
        CheckMigration(work, assert);
    }

    /// <summary>Creates a small JPEG with optional source EXIF for header-only indexing.</summary>
    private static void MakeJpeg(string path, ushort? orientation = null)
    {
        using var entry = new MagickImage(MagickColors.Gray, 80, 40);
        if (orientation is { } code)
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, code);
            exif.SetValue(ExifTag.DateTimeOriginal, "2024:12:04 12:45:15");
            entry.SetProfile(exif);
            entry.Orientation = (Orientation)code;
        }
        entry.Write(path, MagickFormat.Jpeg);
    }

    /// <summary>Checks nested and neighboring directory scopes and stable rows after relocation.</summary>
    private static async Task CheckRootsAsync(string work, Action<bool, string> assert)
    {
        var parent = Directory.CreateDirectory(Path.Combine(work, "2026")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(parent, "child")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(parent, "sibling")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(work, "20260")).FullName;
        var left = Path.Combine(child, "child.jpg");
        var right = Path.Combine(sibling, "sibling.jpg");
        MakeJpeg(left); MakeJpeg(right);
        foreach (bool parentFirst in (bool[])[true, false])
        {
            var db = CatalogStore.Create(Path.Combine(work, $"nested-{parentFirst}.sqlite"));
            var initialRoot = db.ResolveRoot(parentFirst ? parent : child, create: true)!;
            await new CatalogIndexer(db, initialRoot).RunAsync([left], default);
            var original = db.Search(new()).Single();
            var person = db.CreatePerson();
            await db.ConfirmAsync(new(Guid.NewGuid(), original.PhotographId, person, null), default);
            var outerRoot = db.ResolveRoot(parent, create: true)!;
            var nestedRoot = db.ResolveRoot(child, create: true)!;
            assert(nestedRoot.StorageRootId == initialRoot.StorageRootId &&
                db.ResolveRoot(sibling, create: false)?.StorageRootId == outerRoot.StorageRootId,
                "Nested scopes reuse their registered roots and sibling scopes use their true ancestor");
            await new CatalogIndexer(db, outerRoot).RunAsync([left, right], default);
            assert(db.Search(new()).Count == 2 && db.PersonPhotographs(person).Single().PhotographId == original.PhotographId,
                "Indexing a parent and child in either order preserves identity and associations");
            assert(db.ResolveRoot(other, create: false) is null, "Similar path prefixes are distinct");
            assert(CatalogStore.ContainsPath(parent.ToUpperInvariant(), child) == OperatingSystem.IsWindows(),
                "Containment follows native platform casing rules");
            db.RelocateRoot(outerRoot.StorageRootId, Path.Combine(work, $"moved-{parentFirst}"));
            assert(db.PersonPhotographs(person).Single().PhotographId == original.PhotographId,
                "Relocating a root preserves permanent photo identity and associations");
        }
    }

    /// <summary>Holds an old observation until a second catalog has published a newer version.</summary>
    private static async Task CheckConcurrencyAsync(string work, Action<bool, string> assert)
    {
        var directory = Directory.CreateDirectory(Path.Combine(work, "concurrent")).FullName;
        var path = Path.Combine(directory, "portrait.jpg");
        MakeJpeg(path);
        var first = CatalogStore.Create(Path.Combine(work, "concurrent.sqlite"));
        var second = CatalogStore.Open(first.Path);
        var root = first.ResolveRoot(directory, create: true)!;
        await new CatalogIndexer(first, root).RunAsync([path], default);
        var observed = first.Find(root, "portrait.jpg")!;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = Task.Run(async () =>
        {
            ready.SetResult();
            await published.Task;
            Reject(() => first.SavePhotograph(root, "portrait.jpg", observed,
                new(observed.Stamp, CatalogMetadataState.Valid, null, null, null, "Ancien", "Ancien", null, null, null, null,
                    ["ancien"], null, null, null, null, null, 0)), assert, "Older metadata observation is rejected");
            Reject(() => first.SetAvailability(observed.PhotographId, PhotographAvailability.Missing, observed.Revision),
                assert, "Older availability observation is rejected");
            Reject(() => first.ImportDetection(observed.PhotographId,
                PhotoFaceDetection.FromInference(path, observed.Stamp, 80, 40, "legacy", []), observed.Revision),
                assert, "Older detection cannot replace the current one");
        });
        await ready.Task;
        await new XmpSidecarWriter().WriteAsync(path, new("Récent", "Texte récent", ["un", "deux", "trois"]), null, default);
        await new CatalogIndexer(second, root).RunAsync([path], default);
        second.ImportDetection(observed.PhotographId, PhotoFaceDetection.FromInference(path, observed.Stamp, 80, 40, "current", []));
        published.SetResult();
        await late;
        assert(first.Search(new(Text: "Récent", HasDetection: true)).Single().PhotographId == observed.PhotographId,
            "The newer metadata and detection survive a delayed publication");
    }

    /// <summary>Checks technical replacement, XMP reconciliation, cleanup and paginated historical inspection.</summary>
    private static async Task CheckLifecycleAsync(string work, Action<bool, string> assert)
    {
        var directory = Directory.CreateDirectory(Path.Combine(work, "lifecycle")).FullName;
        var path = Path.Combine(directory, "portrait.jpg");
        MakeJpeg(path, 6);
        var catalog = CatalogStore.Create(Path.Combine(work, "lifecycle.sqlite"));
        var root = catalog.ResolveRoot(directory, create: true)!;
        var indexer = new CatalogIndexer(catalog, root, detectorIdentity: "same");
        await indexer.RunAsync([path], default);
        assert(ReadTechnical(catalog.Path) == (40L, 80L, 6L, "2024-12-04T12:45:15"),
            "Header-only indexing stores oriented dimensions and EXIF before any face detection");
        MakeJpeg(path);
        await indexer.RunAsync([path], default);
        assert(ReadTechnical(catalog.Path) == (80L, 40L, null, null),
            "An original without EXIF replaces the old orientation and capture date with NULL");
        var photo = catalog.Search(new()).Single();
        var stamp = SourceStamp.Read(path);
        var model = new DetectedFace(new(.2f, .2f, .3f, .3f), .8f);
        var a = PhotoFaceDetection.FromInference(path, stamp, 80, 40, "same", [model]);
        var old = catalog.ImportDetection(photo.PhotographId, a).Single();
        var person = catalog.CreatePerson();
        var name = catalog.AddPersonName(person, "Zoé", primary: true);
        catalog.AddPersonName(person, "Zoé Martin", primary: true);
        assert(catalog.AddPersonName(person, "Zoé", primary: true) == name && catalog.PersonNames(person).Count == 2,
            "Reactivating an existing primary name does not create another row");
        await catalog.ConfirmAsync(new(Guid.NewGuid(), photo.PhotographId, person, old.FaceOccurrenceId.ToString("N")), default);
        catalog.SetRepresentative(person, old.FaceOccurrenceId);
        await new XmpFaceCache().SaveAsync(a, default);
        var same = await indexer.RunAsync([path], default);
        assert(same.Errors == 0 && !catalog.Find(root, "portrait.jpg")!.DependsOnXmp,
            "An XMP mirror of the current independent inference preserves independence");
        string companion = Path.ChangeExtension(path, ".xmp");
        File.Delete(companion);
        await indexer.RunAsync([path], default);
        assert(catalog.FindLocalDetection(photo, path, stamp, "same")?.InferenceVersion == a.InferenceVersion,
            "Removing an XMP mirror preserves the independent current inference");

        var swept = PhotoFaceDetection.FromInference(path, stamp, 80, 40, "same", [model]);
        catalog.ImportDetection(photo.PhotographId, swept);
        var b = PhotoFaceDetection.FromInference(path, stamp, 80, 40, "same", []);
        await new XmpFaceCache().SaveAsync(b, default);
        await indexer.RunAsync([path], default);
        assert(catalog.Find(root, "portrait.jpg")!.DependsOnXmp &&
            catalog.FindLocalDetection(photo, path, stamp, "same") is null,
            "A distinct XMP result replaces the current independent inference without historical fallback");
        var reused = await indexer.RunAsync([path], default);
        assert(reused is { DirectoryScans: 1, XmpReads: 0, Reused: 1 }, "Compatible indexed XMP detection is restored without reading the XMP twice");
        File.Delete(companion);
        await indexer.RunAsync([path], default);
        assert(catalog.Search(new()).Single().CurrentDetectionId is null &&
            catalog.FindLocalDetection(photo, path, stamp, "same") is null,
            "Removing an XMP-dependent version does not reactivate an older inference");
        assert(catalog.ListPeople().Single() is { PhotographCount: 0, HistoricalPhotographCount: 1, PrimaryName: "Zoé" } &&
            catalog.ListOccurrences(new(PersonId: person, Current: false)).Single().FaceOccurrenceId == old.FaceOccurrenceId,
            "Consultation retains historical named occurrences and counts distinct photographs");
        var estimate = catalog.EstimateDetectionCleanup();
        assert(estimate.Detections >= 2 && catalog.PruneDetections() == estimate &&
            CatalogStore.Open(catalog.Path).ListOccurrences(new(PersonId: person, Current: false)).Count == 1,
            "Maintenance preserves confirmed history and SQLite integrity");
    }

    /// <summary>Reuses an indexer across changes and verifies that the metadata publication refreshes its snapshot.</summary>
    private static async Task CheckCompanionSnapshotsAsync(string work, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(work, "snapshot")).FullName;
        var path = Path.Combine(folder, "photo.jpg");
        MakeJpeg(path);
        var catalog = CatalogStore.Create(Path.Combine(work, "snapshot.sqlite"));
        var root = catalog.ResolveRoot(folder, create: true)!;
        var indexer = new CatalogIndexer(catalog, root);
        await indexer.RunAsync([path], default);
        long firstAccess = LastRootAccess(catalog.Path);
        var stem = new XmpSidecarWriter();
        var append = new XmpSidecarWriter(true);
        var text = new PhotoText("Valeur stem", "Description", ["un", "deux", "trois"]);
        await stem.WriteAsync(path, text, null, default);
        assert((await indexer.RunAsync([path], default)).DirectoryScans == 1 && catalog.Search(new(Text: "stem")).Count == 1,
            "A companion created between calls on one indexer is seen on the next pass");
        assert(LastRootAccess(catalog.Path) > firstAccess, "Root availability timestamp advances on a successful later run");
        await append.WriteAsync(path, new PhotoText("Valeur append", text.Description, text.Keywords), null, default);
        assert((await indexer.RunAsync([path], default)).Errors == 1 && catalog.Search(new(Text: "stem")).Count == 1,
            "An alternate companion makes that observation ambiguous, preserving valid metadata");
        File.Delete(stem.GetPath(path));
        assert((await indexer.RunAsync([path], default)).Errors == 0 && catalog.Search(new(Text: "append")).Count == 1,
            "Replacing stem with append preserves the photograph and switches companion");
        await append.WriteAsync(path, new PhotoText("Publication", text.Description, text.Keywords), null, default);
        await indexer.SynchronizeAsync(path, default);
        assert(catalog.Search(new(Text: "publication")).Count == 1, "Synchronization rereads the published XMP in the selected convention");
        File.Delete(append.GetPath(path));
        await indexer.RunAsync([path], default);
        assert(catalog.Search(new(Text: "publication")).Count == 0, "A removed companion clears obsolete text on a subsequent pass");
    }

    /// <summary>Reads the recorded root availability for the test catalogue.</summary>
    private static long LastRootAccess(string path)
    {
        using var db = new SqliteConnection("Data Source=" + path + ";Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT LastAvailableUtc FROM StorageRoot";
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>Checks that normal reconciliation cannot unseat a forced inference with a stale companion.</summary>
    private static async Task CheckRetiredCompanionAsync(string work, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(work, "retired-companion")).FullName;
        var path = Path.Combine(folder, "photo.jpg");
        MakeJpeg(path);
        var catalog = CatalogStore.Create(Path.Combine(work, "retired.sqlite"));
        var root = catalog.ResolveRoot(folder, create: true)!;
        var stamp = SourceStamp.Read(path);
        var a = PhotoFaceDetection.FromInference(path, stamp, 80, 40, "model", []);
        await new XmpFaceCache().SaveAsync(a, default);
        await new CatalogIndexer(catalog, root, detectorIdentity: "model").RunAsync([path], default);
        var old = catalog.Search(new()).Single();
        var forced = PhotoFaceDetection.FromInference(path, stamp, 80, 40, "model",
            [new(new(.2f, .2f, .2f, .2f), .8f)]);
        var indexer = new CatalogIndexer(catalog, root, detectorIdentity: "model");
        var b = await indexer.ForAnalysis(force: new FixedDetector(forced)).DetectAsync(path, default);
        await indexer.PersistAnalysisDetectionAsync(b, default);
        var current = catalog.Search(new()).Single().CurrentDetectionId;
        assert(current != old.CurrentDetectionId, "A fresh local inference replaces the previous imported version");
        catalog.PruneDetections();
        var unchanged = await indexer.RunAsync([path], default);
        assert(unchanged is { Errors: 0, XmpReads: 0, Inferences: 0 } && catalog.Search(new()).Single().CurrentDetectionId == current,
            "An unchanged companion cannot reactivate a replaced version even after payload cleanup");

        var external = PhotoFaceDetection.FromInference(path, stamp, 80, 40, "model", []);
        await new XmpFaceCache().SaveAsync(external, default);
        assert((await indexer.RunAsync([path], default)).Errors == 0 &&
            catalog.Search(new()).Single().CurrentDetectionId != current, "A genuinely different compatible XMP version is imported");
        var prior = a with { Origin = FaceDetectionOrigin.Xmp };
        catalog.ImportDetection(old.PhotographId, prior);
        assert(catalog.Find(root, "photo.jpg")?.DependsOnXmp == true, "Explicit import can select an earlier version");
        File.Delete(Path.ChangeExtension(path, ".xmp"));
        await new CatalogIndexer(catalog, root, detectorIdentity: "different-model").RunAsync([path], default);
        assert(catalog.Search(new()).Single().CurrentDetectionId is null, "Removal and model change do not resurrect another version");
    }

    /// <summary>Delays detection A while its path is reassigned to B at the same row revision.</summary>
    private static async Task CheckDeferredIdentityAsync(string work, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(work, "deferred-identity")).FullName;
        var path = Path.Combine(folder, "photo.jpg");
        var moved = Path.Combine(folder, "moved.jpg");
        MakeJpeg(path);
        var catalog = CatalogStore.Create(Path.Combine(work, "deferred.sqlite"));
        var other = CatalogStore.Open(catalog.Path);
        var root = catalog.ResolveRoot(folder, create: true)!;
        await new CatalogIndexer(catalog, root).RunAsync([path], default);
        var a = catalog.Find(root, "photo.jpg")!;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = PhotoFaceDetection.FromInference(path, a.Stamp, 80, 40, "model", []);
        var indexer = new CatalogIndexer(catalog, root, detectorIdentity: "model");
        var retrieving = indexer.ForAnalysis(force: new FixedDetector(result, async () =>
        {
            ready.SetResult();
            await release.Task;
        })).DetectAsync(path, default);
        await ready.Task;
        var captured = catalog.ReadConfirmedContext(path, () =>
        {
            File.Move(path, moved);
            other.MovePhotograph(a.PhotographId, root, "moved.jpg");
        });
        assert(captured?.PhotographId == a.PhotographId && captured.RelativePath == "photo.jpg" &&
            catalog.ReadConfirmedContext(moved)?.PhotographId == a.PhotographId,
            "A move during nominative capture leaves the original routing in that snapshot");
        File.Copy(moved, path);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(moved));
        await new CatalogIndexer(other, root).RunAsync([path], default);
        var b = other.Find(root, "photo.jpg")!;
        assert(a.Revision == b.Revision && a.Stamp == b.Stamp && a.PhotographId != b.PhotographId,
            "The replacement path has the same revision and stamp but a new permanent identity");
        assert(catalog.ReadConfirmedContext(path)?.PhotographId == b.PhotographId,
            "A replacement at the original path is captured with its own nominative identity");
        var resultB = await indexer.ForAnalysis(force: new FixedDetector(result, () => Task.CompletedTask)).DetectAsync(path, default);
        release.SetResult();
        var completed = await retrieving;
        try { await indexer.PersistAnalysisDetectionAsync(completed, default); assert(false, "Reject stale identity"); }
        catch (IOException)
        {
            assert(other.Find(root, "photo.jpg")?.CurrentDetectionId is null &&
                other.Find(root, "moved.jpg")?.CurrentDetectionId is null,
                "A delayed detection cannot be attached to a different photograph at the same path");
        }
        await indexer.PersistAnalysisDetectionAsync(resultB, default);
        assert(other.Find(root, "photo.jpg")?.CurrentDetectionId is not null,
            "Overlapping observations of the same path are published independently");
    }

    /// <summary>Interleaves catalog changes between SQL reads and a companion edit before detection publication.</summary>
    private static async Task CheckSnapshotRacesAsync(string work, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(work, "snapshot-races")).FullName;
        var path = Path.Combine(folder, "photo.jpg");
        MakeJpeg(path);
        var catalog = CatalogStore.Create(Path.Combine(work, "snapshot-race.sqlite"));
        var concurrent = CatalogStore.Open(catalog.Path);
        var root = catalog.ResolveRoot(folder, create: true)!;
        await new CatalogIndexer(catalog, root).RunAsync([path], default);
        Guid photo = catalog.Search(new()).Single().PhotographId;
        var person = catalog.CreatePerson();
        catalog.AddPersonName(person, "Alice", primary: true);
        var association = Guid.NewGuid();
        await catalog.ConfirmAsync(new(association, photo, person, null), default);

        var captured = catalog.ReadConfirmedContext(path, () => concurrent.AddPersonName(person, "Alicia", primary: true));
        assert(captured?.Names.SequenceEqual(["Alice"]) == true &&
            catalog.ReadConfirmedContext(path)?.Names.SequenceEqual(["Alicia"]) == true,
            "A rename between catalog queries cannot produce a mixed nominative snapshot");
        captured = catalog.ReadConfirmedContext(path, () => concurrent.Dissociate(association));
        assert(captured?.Names.SequenceEqual(["Alicia"]) == true && catalog.ReadConfirmedContext(path)?.DependencyKey is null,
            "Dissociation is observed at the next snapshot, not halfway through the old one");

        var face = new DetectedFace(new(.2f, .2f, .2f, .3f), .6f);
        var stamp = SourceStamp.Read(path);
        var detection = PhotoFaceDetection.FromInference(path, stamp, 80, 40, "model", [face]);
        var old = catalog.ImportDetection(photo, detection).Single();
        await catalog.ConfirmAsync(new(Guid.NewGuid(), photo, person, old.FaceOccurrenceId.ToString("N")), default);
        var replacement = PhotoFaceDetection.FromInference(path, stamp, 80, 40, "model", []);
        captured = catalog.ReadConfirmedContext(path, () => concurrent.ImportDetection(photo, replacement));
        assert(captured?.Names.Count == 1 && catalog.ReadConfirmedContext(path)?.Names.Count == 0,
            "A concurrent current-detection change does not mix its identity with old names");

        var sidecar = Path.ChangeExtension(path, ".xmp");
        await new XmpSidecarWriter().WriteAsync(path, new("Premier", "Description", ["un", "deux", "trois"]), null, default);
        var first = PhotoFaceDetection.FromInference(path, stamp, 80, 40, "model", [face]);
        await new XmpFaceCache().SaveAsync(first, default);
        var indexer = new CatalogIndexer(catalog, root, detectorIdentity: "model");
        indexer.BeforeDetectionResolution = () => File.AppendAllText(sidecar, "\n<!-- companion changed -->");
        assert((await indexer.RunAsync([path], default)).Errors == 1 &&
            catalog.FindLocalDetection(catalog.Search(new()).Single(), path, stamp, "model")?.InferenceVersion == replacement.InferenceVersion,
            "An edit after SQL metadata publication cannot attach geometry from a mismatched companion");
        indexer.BeforeDetectionResolution = null;
        assert((await indexer.RunAsync([path], default, refreshMetadata: true)) is { Errors: 0, XmpReads: 1 },
            "A forced pass reads one shared snapshot for the new metadata and face version");
    }

    /// <summary>Checks preserved independent geometry across proven and temporarily unavailable destinations.</summary>
    private static async Task CheckVerifiedMoveAsync(string work, Action<bool, string> assert)
    {
        var origin = Directory.CreateDirectory(Path.Combine(work, "move-original")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(work, "move-target")).FullName;
        string original = Path.Combine(origin, "photo.jpg"), moved = Path.Combine(target, "new.jpg");
        MakeJpeg(original);
        var catalog = CatalogStore.Create(Path.Combine(work, "moves.sqlite"));
        var first = catalog.ResolveRoot(origin, create: true)!;
        var second = catalog.ResolveRoot(target, create: true)!;
        await new CatalogIndexer(catalog, first).RunAsync([original], default);
        var photo = catalog.Search(new()).Single();
        var stamp = SourceStamp.Read(original);
        var geometry = new DetectedFace(new(.2f, .2f, .2f, .3f), .8f);
        var detection = PhotoFaceDetection.FromInference(original, stamp, 80, 40, "model", [geometry]);
        var occurrence = catalog.ImportDetection(photo.PhotographId, detection).Single();
        var person = catalog.CreatePerson();
        await catalog.ConfirmAsync(new(Guid.NewGuid(), photo.PhotographId, person, occurrence.FaceOccurrenceId.ToString("N")), default);
        await catalog.HashOriginalAsync(first, original, default);
        catalog.MovePhotograph(photo.PhotographId, second, "new.jpg");
        assert(catalog.ListOccurrences(new(Current: true)).Single().FaceOccurrenceId == occurrence.FaceOccurrenceId &&
            catalog.PhotographLocation(photo.PhotographId)?.Availability == PhotographAvailability.Unavailable,
            "A move to a temporarily unavailable destination retains the independent geometry pending verification");
        assert(catalog.ListOccurrences(new(Current: true, VerificationPending: true)).Single() is
            { VerificationPending: true, CanAssociate: false } &&
            catalog.ListOccurrences(new(Current: true, VerificationPending: false)).Count == 0 &&
            catalog.PeopleCounts().AnonymousFaces == 0,
            "Pending continuity is reviewable explicitly and excluded from the ordinary association queue.");
        File.Move(original, moved);
        File.SetLastWriteTimeUtc(moved, File.GetLastWriteTimeUtc(moved).AddMinutes(1));
        var indexer = new CatalogIndexer(catalog, second, detectorIdentity: "model");
        assert((await indexer.RunAsync([moved], default)) is { Errors: 0, Inferences: 0 } &&
            catalog.ListOccurrences(new(Current: true)).Single().FaceOccurrenceId == occurrence.FaceOccurrenceId,
            "A strong hash preserves the detection and confirmed association across roots and changed timestamps");
        var located = catalog.PhotographLocation(photo.PhotographId);
        var face = catalog.ListOccurrences(new(PersonId: person)).Single();
        assert(located is { AbsolutePath: var actual, Width: 80, Height: 40 } && actual == moved &&
            face.Rectangle == geometry.Rectangle && face.Confidence == geometry.Confidence &&
            face.PortraitAvailability == PortraitAvailability.Missing && catalog.ListStorageRoots().Count == 2,
            "Consultation returns locations, oriented dimensions and geometry without accessing image BLOBs");

        var different = Path.Combine(origin, "different.jpg");
        MakeJpeg(different, 6);
        catalog.MovePhotograph(photo.PhotographId, first, "different.jpg");
        await new CatalogIndexer(catalog, first, detectorIdentity: "model").RunAsync([different], default);
        assert(catalog.Search(new()).Single().CurrentDetectionId is null &&
            catalog.ListOccurrences(new(Current: false)).Single().FaceOccurrenceId == occurrence.FaceOccurrenceId,
            "Different destination content retires the geometry while keeping historical association");
    }

    /// <summary>Supplies a deterministic inference and optionally holds it before completion.</summary>
    private sealed class FixedDetector(PhotoFaceDetection result, Func<Task>? capture = null) : IFaceDetector
    {
        /// <inheritdoc />
        public async Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token)
        {
            if (capture is not null) await capture();
            token.ThrowIfCancellationRequested();
            return result;
        }
    }

    /// <summary>Reads technical columns without deriving them from face dimensions.</summary>
    private static (long?, long?, long?, string?) ReadTechnical(string path)
    {
        using var db = new SqliteConnection("Data Source=" + path + ";Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Width,Height,Orientation,CaptureDate FROM Photograph";
        using var row = cmd.ExecuteReader();
        row.Read();
        return (row.IsDBNull(0) ? null : row.GetInt64(0), row.IsDBNull(1) ? null : row.GetInt64(1),
            row.IsDBNull(2) ? null : row.GetInt64(2), row.IsDBNull(3) ? null : row.GetString(3));
    }

    /// <summary>Exercises whole-photo applicability independently of XMP, detection, and storage location.</summary>
    private static async Task CheckWholePhotoAssociationsAsync(string work, Action<bool, string> assert)
    {
        string folder = Directory.CreateDirectory(Path.Combine(work, "whole-photo")).FullName;
        string path = Path.Combine(folder, "photo.jpg");
        MakeJpeg(path);
        var catalog = CatalogStore.Create(Path.Combine(work, "whole-photo.sqlite"));
        var root = catalog.GetOrAddRoot(folder);
        var index = new CatalogIndexer(catalog, root);
        await index.RunAsync([path], default);
        Guid photo = catalog.Search(new()).Single().PhotographId;
        Guid person = catalog.CreatePerson();
        catalog.AddPersonName(person, "Pervenche", primary: true);
        var association = new ConfirmedPersonAssociation(Guid.NewGuid(), photo, person, null);
        await catalog.ConfirmAsync(association, default);
        var key = index.ConfirmedContext(path)?.DependencyKey;
        assert(key is not null && await AppliesAsync(), "Explicit confirmation binds a whole-photo annotation to current content");

        catalog.ImportDetection(photo, PhotoFaceDetection.FromInference(path, SourceStamp.Read(path), 80, 40, "model", []));
        assert(index.ConfirmedContext(path)?.DependencyKey == key, "A new detection leaves a whole-photo confirmation and its checkpoint key intact");
        await new XmpSidecarWriter().WriteAsync(path, new("Nouveau titre", "Description", ["un", "deux", "trois"]), null, default);
        await index.RunAsync([path], default);
        assert(index.ConfirmedContext(path)?.DependencyKey == key, "An editorial XMP change preserves the semantic checkpoint key");
        long writes = catalog.WriteCount;
        assert((await index.RunAsync([path], default)) is { Reused: 1, XmpReads: 0, HeaderOpens: 0 } &&
            catalog.WriteCount == writes + 1,
            "An unchanged confirmed photo reads no file contents and only updates root availability");

        string copy = Path.Combine(folder, "copy.jpg");
        File.Copy(path, copy);
        catalog.MovePhotograph(photo, root, "copy.jpg");
        assert(await AppliesAsync(), "A move whose bytes have been verified preserves applicability");
        await index.RunAsync([copy], default);
        assert(index.ConfirmedContext(copy)?.DependencyKey == key, "A verified move keeps the same names");

        string pending = Path.Combine(folder, "pending.jpg");
        catalog.MovePhotograph(photo, root, "pending.jpg");
        assert(!await AppliesAsync(), "A pending destination keeps the annotation historical");
        File.Copy(copy, pending);
        assert(index.ProbeAvailability(pending) == PhotographAvailability.Unavailable && !await AppliesAsync(),
            "Availability probing cannot activate an association before verifying content");
        await index.RunAsync([pending], default);
        assert(await AppliesAsync(), "A pending move reactivates the confirmation after matching content");

        string relocated = Directory.CreateDirectory(Path.Combine(work, "whole-photo-root")).FullName;
        string target = Path.Combine(relocated, "pending.jpg");
        File.Copy(pending, target);
        catalog.RelocateRoot(root.StorageRootId, relocated);
        assert(!await AppliesAsync(), "Relocating a root suspends applicable names until content is verified");
        var newIndex = new CatalogIndexer(catalog, catalog.FindRoot(relocated)!);
        await newIndex.RunAsync([target], default);
        assert(await AppliesAsync() && newIndex.ConfirmedContext(target)?.DependencyKey == key,
            "The same bytes under a relocated root restore the same naming context");

        MakeJpeg(target, 7);
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddSeconds(-10));
        await newIndex.RunAsync([target], default);
        assert(!await AppliesAsync() && newIndex.ConfirmedContext(target)?.Names.Count == 0,
            "Replacing content in place suspends names in all current projections");
        var historical = (await catalog.ReadAsync(photo, default)).Single();
        assert(historical.PersonAssociationId == association.PersonAssociationId && !historical.AppliesToCurrentContent,
            "A suspended association retains its historical identity");
        await catalog.ConfirmAsync(historical, default);
        assert(await AppliesAsync() && newIndex.ConfirmedContext(target)?.DependencyKey is { } reconfirmedKey && reconfirmedKey != key,
            "Explicit reconfirmation preserves association identity and fingerprints the new content version");
        string different = Path.Combine(relocated, "different.jpg");
        MakeJpeg(different, 2);
        catalog.MovePhotograph(photo, catalog.FindRoot(relocated)!, "different.jpg");
        await newIndex.RunAsync([different], default);
        assert(!await AppliesAsync() && newIndex.ConfirmedContext(different)?.Names.Count == 0,
            "A move to different bytes suspends the confirmation");
        catalog.RebuildSearch();
        assert(!await AppliesAsync(), "Rebuilding FTS uses the same applicability rule as incremental updates");
        await catalog.ConfirmAsync(association, default);
        string unprovedRoot = Directory.CreateDirectory(Path.Combine(work, "unproved-root")).FullName;
        string unprovedPath = Path.Combine(unprovedRoot, "different.jpg");
        File.Move(different, unprovedPath);
        catalog.RelocateRoot(catalog.FindRoot(relocated)!.StorageRootId, unprovedRoot);
        await new CatalogIndexer(catalog, catalog.FindRoot(unprovedRoot)!).RunAsync([unprovedPath], default);
        assert(!await AppliesAsync() && catalog.PersonPhotographs(person).Single().PhotographId == photo,
            "A root moved without reference evidence keeps the association only in historical consultation");

        /// <summary>Checks that consultation, exact person filters, and FTS agree on the current association.</summary>
        async Task<bool> AppliesAsync()
        {
            bool applies = (await catalog.ReadAsync(photo, default)).Single().AppliesToCurrentContent;
            if ((catalog.Search(new(Text: "Pervenche")).Count == 1) != applies ||
                (catalog.Search(new(PersonIds: [person])).Count == 1) != applies)
                throw new InvalidOperationException("Association consultation and search disagree");
            return applies;
        }
    }

    /// <summary>Migrates a real version-one draft file without rewriting its permanent data.</summary>
    private static void CheckMigration(string work, Action<bool, string> assert)
    {
        string path = Path.Combine(work, "version-one.sqlite");
        var id = Guid.NewGuid();
        var photo = Guid.NewGuid();
        var face = Guid.NewGuid();
        var primary = Guid.NewGuid();
        var alias = Guid.NewGuid();
        var association = Guid.NewGuid();
        var wholePhoto = Guid.NewGuid();
        var wholePerson = Guid.NewGuid();
        var wholeName = Guid.NewGuid();
        using var portrait = new MagickImage(MagickColors.Red, 8, 8);
        var png = portrait.ToByteArray(MagickFormat.Png);
        using (var db = new SqliteConnection("Data Source=" + path + ";Pooling=False"))
        {
            db.Open();
            using var script = typeof(CatalogStore).Assembly.GetManifestResourceStream("ImageCatalog.Index.Migrations.001.sql")!;
            using var reader = new StreamReader(script);
            using var cmd = db.CreateCommand();
            cmd.CommandText = reader.ReadToEnd() + $"""
                PRAGMA application_id={CatalogStore.ApplicationId};
                PRAGMA user_version=1;
                INSERT INTO CatalogInfo VALUES($id,1,'v1',1,0,0);
                INSERT INTO StorageRoot VALUES(5,'Photos','/photos','/photos',NULL);
                INSERT INTO Photograph(PhotographRowId,PhotographId,StorageRootId,RelativePath,PathKey,
                    FileName,FileLength,LastWriteUtc,Width,Height,Orientation,Title,Description,MetadataState,Availability,IndexedUtc)
                VALUES(17,$photo,5,'été.jpg','été.jpg','été.jpg',100,20,800,600,1,'Été','Au jardin',2,0,30);
                INSERT INTO Detection VALUES(21,$photo,zeroblob(32),$inference,'fixture',100,20,800,600,30,1,1);
                INSERT INTO Detection VALUES(22,$photo,CAST(hex(zeroblob(16)) AS BLOB),NULL,'older',100,20,800,600,29,0,0);
                INSERT INTO FaceOccurrence(FaceOccurrenceId,DetectionId,PhotographId,XmpOccurrenceId,SortOrder,X,Y,Width,Height,Confidence)
                VALUES($face,21,$photo,'portable-xmp-42',0,0.2,0.3,0.4,0.5,0.9);
                UPDATE sqlite_sequence SET seq=77 WHERE name='Photograph';
                INSERT INTO FacePortrait VALUES($face,$png,8,8,'PNG',30,'fixture');
                INSERT INTO Person(PersonId,CreatedUtc,ModifiedUtc) VALUES($id,0,0);
                INSERT INTO PersonName(PersonNameId,PersonId,DisplayName,NormalizedName,IsPrimary,NameType,CreatedUtc)
                VALUES($primary,$id,'Élodie','elodie',1,0,0),($alias,$id,'Lili','lili',0,1,0);
                INSERT INTO Person(PersonId,CreatedUtc,ModifiedUtc) VALUES($wholePerson,0,0);
                INSERT INTO PersonName(PersonNameId,PersonId,DisplayName,NormalizedName,IsPrimary,NameType,CreatedUtc)
                VALUES($wholeName,$wholePerson,'Étranger','etranger',1,0,0);
                INSERT INTO PersonAssociation VALUES($association,$id,$photo,$face,0,30,30,30),
                    ($wholePhoto,$wholePerson,$photo,NULL,0,30,30,30);
                UPDATE Person SET RepresentativeFaceOccurrenceId=$face WHERE PersonId=$id;
                UPDATE Photograph SET CurrentDetectionId=21 WHERE PhotographId=$photo;
                INSERT INTO Keyword VALUES(9,'Jardin','jardin',30);
                INSERT INTO PhotographKeyword VALUES($photo,9,'Jardin',0);
                INSERT INTO PhotographSearch(rowid,FileName,Title,Description,Keywords,Persons)
                VALUES(17,'été.jpg','Été','Au jardin','Jardin','Élodie Lili Étranger');
                """;
            cmd.Parameters.AddWithValue("$id", id.ToByteArray(bigEndian: true));
            cmd.Parameters.AddWithValue("$photo", photo.ToByteArray(bigEndian: true));
            cmd.Parameters.AddWithValue("$face", face.ToByteArray(bigEndian: true));
            cmd.Parameters.AddWithValue("$inference", face.ToByteArray(bigEndian: true));
            cmd.Parameters.AddWithValue("$primary", primary.ToByteArray(bigEndian: true));
            cmd.Parameters.AddWithValue("$alias", alias.ToByteArray(bigEndian: true));
            cmd.Parameters.AddWithValue("$association", association.ToByteArray(bigEndian: true));
            cmd.Parameters.AddWithValue("$wholePhoto", wholePhoto.ToByteArray(bigEndian: true));
            cmd.Parameters.AddWithValue("$wholePerson", wholePerson.ToByteArray(bigEndian: true));
            cmd.Parameters.AddWithValue("$wholeName", wholeName.ToByteArray(bigEndian: true));
            cmd.Parameters.AddWithValue("$png", png);
            cmd.ExecuteNonQuery();
        }
        var interrupted = Path.Combine(work, "inconsistent-v1.sqlite");
        File.Copy(path, interrupted);
        using (var db = new SqliteConnection("Data Source=" + interrupted + ";Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER ForceMigrationRollback BEFORE UPDATE OF SchemaVersion ON CatalogInfo
                BEGIN SELECT RAISE(ABORT,'simulated late migration failure'); END;
                """;
            cmd.ExecuteNonQuery();
            try { CatalogStore.Open(interrupted); assert(false, "A conflicting migration must fail"); }
            catch (SqliteException)
            {
                cmd.CommandText = "SELECT count(*) FROM pragma_table_info('Photograph') WHERE name='Revision'";
                assert((long)cmd.ExecuteScalar()! == 0, "An interrupted migration rolls back the earlier ALTER");
                cmd.CommandText = "PRAGMA user_version";
                assert((long)cmd.ExecuteScalar()! == 1, "An interrupted migration retains the old schema version");
            }
        }
        foreach (int version in (int[])[1, 2, 3, 4])
        {
            string candidate = Path.Combine(work, $"upgrade-v{version}.sqlite");
            CopySchemaVersion(version, candidate);
            if (version == 3)
            {
                RejectInvalid(candidate, "DROP TABLE ReplacedDetection", "A v3 file requires its replacement ledger");
                RejectInvalid(candidate, "ALTER TABLE Photograph DROP COLUMN CurrentDetectionXmpHash", "A v3 file requires its companion binding");
            }
            RejectInvalid(candidate, "ALTER TABLE Photograph DROP COLUMN DescriptionLanguage", "An incomplete prior schema is rejected");
            RejectInvalid(candidate, "UPDATE CatalogInfo SET SchemaVersion=5", "CatalogInfo must agree with user_version");
            var migrated = CatalogStore.Open(candidate);
            assert(migrated.CatalogId == id && migrated.ListPeople().Any(person => person.PersonId == id) && CatalogStore.SchemaVersion == 10,
                "The transactional upgrade preserves existing draft catalog data");
            using var verified = new SqliteConnection("Data Source=" + candidate + ";Pooling=False");
            verified.Open();
            using var check = verified.CreateCommand();
            check.CommandText = """
                SELECT p.PhotographId,r.StorageRootId,d.DetectionId,f.FaceOccurrenceId,
                    a.PersonAssociationId,a.PersonId,n.PersonNameId,alias.PersonNameId,k.KeywordId,
                    portrait.Image,p.Title,p.Description,p.Revision,p.TechnicalState,p.CurrentDetectionDependsOnXmp,
                    p.CurrentDetectionXmpHash,person.RepresentativeFaceOccurrenceId
                FROM Photograph p
                JOIN StorageRoot r USING(StorageRootId)
                JOIN Detection d ON d.DetectionId=p.CurrentDetectionId
                JOIN FaceOccurrence f ON f.DetectionId=d.DetectionId
                JOIN FacePortrait portrait USING(FaceOccurrenceId)
                JOIN PersonAssociation a ON a.FaceOccurrenceId=f.FaceOccurrenceId AND a.PhotographId=p.PhotographId
                JOIN Person person USING(PersonId)
                JOIN PersonName n ON n.PersonId=a.PersonId AND n.IsPrimary=1
                JOIN PersonName alias ON alias.PersonId=a.PersonId AND alias.IsPrimary=0
                JOIN PhotographKeyword pk ON pk.PhotographId=p.PhotographId
                JOIN Keyword k USING(KeywordId)
                WHERE p.PhotographRowId=17
                """;
            using (var row = check.ExecuteReader())
            {
                assert(row.Read(), "Migrated v1 entities are still linked");
                assert(new Guid((byte[])row[0], bigEndian: true) == photo && ((byte[])row[1]).SequenceEqual(CatalogStore.MigratedIdentifier(id, "StorageRoot", 5, 0)) &&
                    ((byte[])row[2]).SequenceEqual(CatalogStore.MigratedIdentifier(id, "Detection", 21, 0))
                    && new Guid((byte[])row[3], bigEndian: true) == face && new Guid((byte[])row[4], bigEndian: true) == association
                    && new Guid((byte[])row[5], bigEndian: true) == id && new Guid((byte[])row[6], bigEndian: true) == primary
                    && new Guid((byte[])row[7], bigEndian: true) == alias && ((byte[])row[8]).SequenceEqual(CatalogStore.MigratedIdentifier(id, "Keyword", 9, 0))
                    && new Guid((byte[])row[16], bigEndian: true) == face, "Migration preserves identities and associations");
                assert(((byte[])row[9]).SequenceEqual(png) && row.GetString(10) == "Été" && row.GetString(11) == "Au jardin",
                    "Migration preserves original PNG bytes and Unicode metadata");
                assert(row.GetInt64(12) == 0 && row.GetInt64(13) == 0 && row.GetInt64(14) == 1 && row.IsDBNull(15),
                    "A legacy XMP detection is dependent with no unverified companion binding");
            }
            check.CommandText = "SELECT rowid FROM PhotographSearch WHERE PhotographSearch MATCH 'elodie jardin'";
            assert((long?)check.ExecuteScalar() == 17, "The original FTS5 index remains searchable");
            check.CommandText = "PRAGMA integrity_check";
            assert((string?)check.ExecuteScalar() == "ok", "The migrated SQLite database passes integrity checking");
            check.CommandText = "PRAGMA foreign_key_check";
            assert(check.ExecuteScalar() is null, "The migrated database keeps referential integrity");
            check.CommandText = """
                SELECT p.PhotographRowId,s.seq,d.InferenceVersion,f.XmpOccurrenceId,
                    (SELECT count(*) FROM ReplacedDetection), (SELECT count(*) FROM Detection)
                FROM Photograph p JOIN Detection d ON d.DetectionId=p.CurrentDetectionId
                JOIN FaceOccurrence f ON f.DetectionId=d.DetectionId
                JOIN sqlite_sequence s ON s.name='Photograph'
                """;
            using (var state = check.ExecuteReader())
                assert(state.Read() && state.GetInt64(0) == 17 && state.GetInt64(1) == 77 &&
                    ((byte[])state[2]).SequenceEqual(face.ToByteArray(bigEndian: true)) && state.GetString(3) == "portable-xmp-42" &&
                    state.GetInt64(4) == 1 && state.GetInt64(5) == 2,
                    "Migration preserves the FTS rowid, sequence watermark, portable IDs and detection history");
            var legacy = migrated.ReadAsync(photo, default).GetAwaiter().GetResult().Single(item => item.PersonAssociationId == wholePhoto);
            assert(!legacy.AppliesToCurrentContent && legacy.PersonId == wholePerson &&
                migrated.Search(new(Text: "étranger")).Count == 0 && migrated.Search(new(PersonIds: [wholePerson])).Count == 0,
                "Migration preserves a legacy whole-photo association without treating it as proof of current presence");
        }

        string pendingV3 = Path.Combine(work, "pending-v3.sqlite");
        CopySchemaVersion(3, pendingV3);
        using (var pendingDb = new SqliteConnection("Data Source=" + pendingV3 + ";Pooling=False"))
        {
            pendingDb.Open();
            using var cmd = pendingDb.CreateCommand();
            cmd.CommandText = "UPDATE Photograph SET Availability=2,MetadataState=5,ContentHash=zeroblob(32)";
            cmd.ExecuteNonQuery();
            CatalogStore.Open(pendingV3);
            cmd.CommandText = "SELECT ContentVerificationPending FROM Photograph";
            assert((long?)cmd.ExecuteScalar() == 1, "An indexed v3 move with a reference hash remains pending after migration");
        }
        string current = Path.Combine(work, "unmigrated-v4.sqlite");
        CopySchemaVersion(4, current);
        string confirmedV4 = Path.Combine(work, "confirmed-v4.sqlite");
        File.Copy(current, confirmedV4);
        using (var confirmedDb = new SqliteConnection("Data Source=" + confirmedV4 + ";Pooling=False"))
        {
            confirmedDb.Open();
            using var cmd = confirmedDb.CreateCommand();
            cmd.CommandText = """
                UPDATE Photograph SET ContentVersion=7,Revision=8,TechnicalState=1;
                UPDATE PersonAssociation SET ConfirmedContentVersion=7 WHERE FaceOccurrenceId IS NULL
                """;
            cmd.ExecuteNonQuery();
            var migrated = CatalogStore.Open(confirmedV4);
            var active = migrated.ReadAsync(photo, default).GetAwaiter().GetResult().Single(item => item.PersonAssociationId == wholePhoto);
            cmd.CommandText = "SELECT Revision FROM Photograph WHERE ContentVersion=7 AND TechnicalState=1";
            assert(active.AppliesToCurrentContent && (long?)cmd.ExecuteScalar() == 8,
                "The v5 migration preserves an applicable v4 confirmation and all content counters");
        }

        string failedV5 = Path.Combine(work, "blocked-v5.sqlite");
        File.Copy(current, failedV5);
        using (var failureDb = new SqliteConnection("Data Source=" + failedV5 + ";Pooling=False"))
        {
            failureDb.Open();
            using var cmd = failureDb.CreateCommand();
            cmd.CommandText = "CREATE TABLE LegacyPerson(InjectedFailure INTEGER)";
            cmd.ExecuteNonQuery();
            try { CatalogStore.Open(failedV5); assert(false, "A collision in the v5 rebuild must fail"); }
            catch (SqliteException)
            {
                cmd.CommandText = """
                    SELECT p.PhotographRowId FROM Photograph p, CatalogInfo
                    WHERE SchemaVersion=4 AND typeof(p.StorageRootId)='integer'
                      AND EXISTS(SELECT 1 FROM sqlite_schema WHERE name='ApplicablePersonAssociation')
                    """;
                assert((long?)cmd.ExecuteScalar() == 17, "The v5 rebuild rolls back renames, schema version and view deletion");
            }
        }
        RejectInvalid(current, "DROP VIEW ApplicablePersonAssociation", "A v4 file requires its applicability projection");
        RejectInvalid(current, "DROP VIEW ApplicablePersonAssociation; ALTER TABLE PersonAssociation DROP COLUMN ConfirmedContentVersion",
            "A v4 file requires its confirmation version");

        /// <summary>Builds a prior schema using the checked-in migrations without current application code.</summary>
        void CopySchemaVersion(int version, string destination)
        {
            File.Copy(path, destination);
            using var db = new SqliteConnection("Data Source=" + destination + ";Pooling=False");
            db.Open();
            using var cmd = db.CreateCommand();
            for (int step = 2; step <= version; step++)
            {
                using var script = typeof(CatalogStore).Assembly.GetManifestResourceStream($"ImageCatalog.Index.Migrations.{step:D3}.sql")!;
                using var reader = new StreamReader(script);
                cmd.CommandText = reader.ReadToEnd();
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = $"PRAGMA user_version={version}; UPDATE CatalogInfo SET SchemaVersion={version}";
            cmd.ExecuteNonQuery();
        }

        /// <summary>Verifies that invalid files are refused before changing their version or structures.</summary>
        void RejectInvalid(string source, string alteration, string message)
        {
            var invalid = Path.Combine(work, Guid.NewGuid().ToString("N") + ".sqlite");
            File.Copy(source, invalid);
            using var db = new SqliteConnection("Data Source=" + invalid + ";Pooling=False");
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = alteration;
            cmd.ExecuteNonQuery();
            cmd.CommandText = "PRAGMA user_version";
            var originalVersion = cmd.ExecuteScalar();
            try { CatalogStore.Open(invalid); assert(false, message); }
            catch (InvalidDataException) { assert(Equals(originalVersion, cmd.ExecuteScalar()), message); }
        }

    }

    /// <summary>Asserts an optimistic conflict without relying on exception message text.</summary>
    private static void Reject(Action action, Action<bool, string> assert, string message)
    {
        try { action(); assert(false, message); }
        catch (IOException) { assert(true, message); }
    }
}
