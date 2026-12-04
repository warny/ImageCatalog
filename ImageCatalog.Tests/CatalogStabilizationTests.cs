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
        assert(catalog.ListPeople().Single() is { PhotographCount: 1, PrimaryName: "Zoé" } &&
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

    /// <summary>Migrates a real version-one draft file without rewriting its permanent data.</summary>
    private static void CheckMigration(string work, Action<bool, string> assert)
    {
        string path = Path.Combine(work, "version-one.sqlite");
        var id = Guid.NewGuid();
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
                INSERT INTO Person(PersonId,CreatedUtc,ModifiedUtc) VALUES($id,0,0);
                """;
            cmd.Parameters.AddWithValue("$id", id.ToByteArray(bigEndian: true));
            cmd.ExecuteNonQuery();
        }
        var interrupted = Path.Combine(work, "inconsistent-v1.sqlite");
        File.Copy(path, interrupted);
        using (var db = new SqliteConnection("Data Source=" + interrupted + ";Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "ALTER TABLE Photograph ADD TechnicalState INTEGER NOT NULL DEFAULT 0";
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
        var migrated = CatalogStore.Open(path);
        assert(migrated.CatalogId == id && migrated.ListPeople().Single().PersonId == id && CatalogStore.SchemaVersion == 2,
            "The transactional upgrade preserves existing draft catalog data");
    }

    /// <summary>Asserts an optimistic conflict without relying on exception message text.</summary>
    private static void Reject(Action action, Action<bool, string> assert, string message)
    {
        try { action(); assert(false, message); }
        catch (IOException) { assert(true, message); }
    }
}
