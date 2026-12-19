using System.Xml.Linq;
using ImageCatalog.Core;
using ImageCatalog.Faces;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Tests;

/// <summary>Exercises the native catalog, explicit lifecycle, associations and file reconciliation.</summary>
internal static class PhotoCatalogTests
{
    /// <summary>Runs catalog checks independently of Ollama and with a detector that can fail on unintended inference.</summary>
    internal static async Task RunAsync(string temp, Action<bool, string> assert)
    {
        CheckFileExtensions(temp, assert);
        CatalogUuidTests.Run(temp, assert);
        var folder = Directory.CreateDirectory(Path.Combine(temp, "catalog-data")).FullName;
        var path = Path.Combine(temp, "main.sqlite");
        var missing = Path.Combine(temp, "absent.sqlite");
        Reject(() => CatalogStore.Open(missing), "Opening a missing catalog fails", assert);
        assert(!File.Exists(missing), "A failed open does not create a new database");
        var catalog = CatalogStore.Create(path);
        assert(catalog.CatalogId == CatalogStore.Open(path).CatalogId, "A reopened SQLite catalog preserves CatalogId");
        var location = new TestLocation();
        var selector = new CatalogSelection(location);
        assert(selector.GetConfiguredPath() is null && selector.Select(null, create: true) is null && location.Writes == 0,
            "An absent configuration and a cancelled choice do not create or save a catalog");
        assert(selector.Select(path, create: false)?.CatalogId == catalog.CatalogId && location.Writes == 1,
            "A validated catalog choice saves the location");
        Reject(() => selector.Select(missing, create: false), "A missing configured database requires explicit recovery", assert);
        assert(location.Writes == 1 && location.GetPath() == path, "A failed selection leaves the prior path untouched");
        Reject(() => CatalogStore.Create(path), "Explicit creation does not overwrite", assert);
        var foreign = Path.Combine(temp, "foreign.sqlite");
        using (var db = new SqliteConnection("Data Source=" + foreign + ";Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE Alien(x)";
            command.ExecuteNonQuery();
        }
        Reject(() => CatalogStore.Open(foreign), "Foreign databases are rejected", assert);
        var corrupt = Path.Combine(temp, "corrupt.sqlite");
        File.WriteAllText(corrupt, "not a catalog");
        Reject(() => CatalogStore.Open(corrupt), "Corrupt databases are rejected", assert);
        assert(File.ReadAllText(corrupt) == "not a catalog", "A corrupt database is never recreated");
        var future = Path.Combine(temp, "future.sqlite");
        catalog.BackupTo(future);
        using (var db = new SqliteConnection("Data Source=" + future + ";Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA user_version=999";
            command.ExecuteNonQuery();
        }
        Reject(() => CatalogStore.Open(future), "A newer schema is rejected without migration", assert);

        var root = catalog.GetOrAddRoot(folder);
        var fixture = Path.Combine(AppContext.BaseDirectory, "FaceFixtures", "astronaut.jpg");
        string first = Path.Combine(folder, "photo1.jpg"), copy = Path.Combine(folder, "photo2.jpg"), third = Path.Combine(folder, "without.jpg");
        foreach (var file in (string[])[first, copy, third]) File.Copy(fixture, file);
        var writer = new XmpSidecarWriter();
        var title = "Été sur la montagne – " + new string('é', 1024);
        await writer.WriteAsync(first, new(title, "Neige près du refuge", ["ski", "Café", "Jean\nPaul"]), null, default);
        await writer.WriteAsync(copy, new("Forêt", "Un sentier", ["Bois", "Marche", "Hiver"]), null, default);
        string sidecar = writer.GetPath(first);
        var stamp = SourceStamp.Read(first);
        var face = new DetectedFace(new(.2f, .2f, .3f, .3f), .87f, new(new(.3f, .3f), new(.4f, .3f),
            new(.35f, .36f), new(.31f, .43f), new(.39f, .43f)));
        var detection = PhotoFaceDetection.FromInference(first, stamp, 320, 320, "test-model", [face]);
        await new XmpFaceCache().SaveAsync(detection, default);
        var originalXmp = File.ReadAllBytes(sidecar);

        var initial = await new CatalogIndexer(catalog, root).RunAsync([first, copy, third], default);
        assert(initial is { Created: 3, Errors: 0, DirectoryScans: 1, XmpReads: 2 }, "Initial indexing shares a directory scan and accepts an original without XMP");
        var unchanged = await new CatalogIndexer(catalog, root).RunAsync([first, copy, third], default);
        assert(unchanged is { Reused: 3, Updated: 0, XmpReads: 0 }, "Unchanged metadata is not reread or rewritten");
        var result = catalog.Search(new(Text: "ete neige", Keywords: ["café", "Jean\nPaul"])).Single();
        assert(result.Title == title && result.StorageRootId == root.StorageRootId, "FTS folds accents, preserves long Unicode and keeps a multiline keyword intact");
        assert(catalog.Search(new(Limit: 1, AfterRowId: result.PhotographRowId)).Single().RelativePath == "photo2.jpg",
            "Pagination is stable and searches do not duplicate results");
        assert(catalog.Search(new(Text: "\"'()***")).Count == 0, "FTS metacharacters are treated safely");

        var detector = new UnexpectedDetector();
        var extractor = new FacePreviewExtractor();
        List<CatalogPeopleChange> visualChanges = [];
        catalog.PeopleChanged += visualChanges.Add;
        var imported = await new CatalogIndexer(catalog, root, detectorIdentity: "test-model", detector: detector,
            extractor: extractor).RunAsync([first], default);
        assert(imported is { Errors: 0, Inferences: 0, Portraits: 1 } && detector.Count == 0, "XMP import reuses detection and stores one real PNG");
        assert(originalXmp.SequenceEqual(File.ReadAllBytes(sidecar)), "Indexing never writes to the XMP");
        var portraitId = catalog.ListPortraits(result.PhotographId).Single();
        assert(visualChanges.Any(change => change.Kind == CatalogPeopleChangeKind.Portrait &&
            change.FaceOccurrenceIds.SequenceEqual([portraitId])), "A batch portrait publication identifies the exact committed occurrence");
        assert(catalog.GetPortrait(portraitId) is { Width: > 0 and <= 256, Height: > 0 and <= 256 }, "Portrait can be read from SQLite");

        var anna = catalog.CreatePerson();
        var otherAnna = catalog.CreatePerson();
        catalog.AddPersonName(anna, "Anna Rivière", primary: true);
        catalog.AddPersonName(anna, "Anna Martin", primary: true);
        catalog.AddPersonName(otherAnna, "Anna Martin", primary: true);
        assert(catalog.PersonNames(anna).Count(n => n.IsPrimary) == 1 &&
            catalog.PersonNames(anna).Any(n => n.NameType == PersonNameType.Former), "Name changes retain the former name and only one primary");
        assert(catalog.Suggest(new("Anna Martin", "XMP")).Count == 2 &&
            catalog.Suggest(new("Anna Rivière", "XMP")).Single().NameType == PersonNameType.Former,
            "Homonyms remain independent and former names remain discoverable");
        var firstAssociation = Guid.NewGuid();
        await catalog.ConfirmAsync(new(firstAssociation, result.PhotographId, anna, portraitId.ToString("N")), default);
        catalog.SetRepresentative(anna, portraitId);
        Reject(() => catalog.SetRepresentative(otherAnna, portraitId), "A foreign representative is rejected", assert);
        var otherPhoto = catalog.Search(new(Title: "foret")).Single();
        Reject(() => catalog.ConfirmAsync(new(Guid.NewGuid(), otherPhoto.PhotographId, otherAnna, portraitId.ToString("N")), default)
            .GetAwaiter().GetResult(), "An occurrence cannot be assigned across photographs", assert);
        var photoAssociation = Guid.NewGuid();
        await catalog.ConfirmAsync(new(photoAssociation, result.PhotographId, otherAnna, null), default);
        Reject(() => catalog.ConfirmAsync(new(Guid.NewGuid(), result.PhotographId, otherAnna, null), default)
            .GetAwaiter().GetResult(), "Duplicate whole-photo associations are rejected", assert);
        assert(catalog.Search(new(Text: "riviere", PersonIds: [anna, otherAnna])).Single().PhotographId == result.PhotographId,
            "Former names and multiple exact person filters return one photograph");
        Reject(() => catalog.ReassignAsync(otherAnna, anna, [photoAssociation, Guid.NewGuid()], default)
            .GetAwaiter().GetResult(), "A failed reassignment rolls back all earlier changes", assert);
        assert(catalog.Search(new(PersonIds: [otherAnna])).Count == 1, "The original association survives rollback");
        await catalog.ReassignAsync(anna, otherAnna, [firstAssociation], default);
        assert(catalog.Search(new(PersonIds: [anna])).Count == 0, "Explicit reassignment refreshes the affected text index");
        await catalog.ReassignAsync(otherAnna, anna, [firstAssociation], default);

        await writer.WriteAsync(first, new(title, "Nouveau texte sémantique", ["ski", "Café", "Jean\nPaul"]), null, default);
        await new CatalogIndexer(catalog, root).RunAsync([first], default);
        assert(catalog.Search(new(Text: "montagne", HasDetection: true)).Single().CurrentDetectionId is not null,
            "An editorial-only XMP edit does not retire the unchanged imported detection");

        var noPortrait = PhotoFaceDetection.FromInference(copy, SourceStamp.Read(copy), 320, 320, "no-portrait", [face]);
        var pendingId = catalog.ImportDetection(otherPhoto.PhotographId, noPortrait).Single().FaceOccurrenceId;
        assert(catalog.GetPortraitAvailability(pendingId) == PortraitAvailability.Missing,
            "An absent crop can be distinguished from an unavailable original");
        catalog.SetAvailability(otherPhoto.PhotographId, PhotographAvailability.Unavailable);
        assert(catalog.GetPortraitAvailability(pendingId) == PortraitAvailability.Unavailable &&
            catalog.GetPortraitAvailability(portraitId) == PortraitAvailability.Stored,
            "Stored portraits remain available independently of originals");
        catalog.SetAvailability(otherPhoto.PhotographId, PhotographAvailability.Available);

        var local = PhotoFaceDetection.FromInference(first, stamp, 320, 320, "new-model", []);
        catalog.ImportDetection(result.PhotographId, local);
        catalog.ImportDetection(result.PhotographId, local);
        assert(catalog.FindLocalDetection(result, first, stamp, "new-model") is { Occurrences.Count: 0 } &&
            (await catalog.ReadAsync(result.PhotographId, default)).Count == 2, "Empty detection is valid and historical associations survive a new version");
        var firstEmpty = catalog.Search(new(Text: "montagne")).Single().CurrentDetectionId!.Value;
        var secondEmpty = PhotoFaceDetection.FromInference(first, stamp, 320, 320, "new-model", []);
        catalog.ImportDetection(result.PhotographId, secondEmpty);
        var nextId = catalog.Search(new(Text: "montagne")).Single().CurrentDetectionId;
        assert(nextId != firstEmpty && catalog.FindLocalDetection(result, first, stamp, "new-model")?.InferenceVersion ==
            secondEmpty.InferenceVersion, "Two empty inferences are distinct and reuse retains the version identity");
        catalog.ImportDetection(result.PhotographId, secondEmpty);
        assert(catalog.Search(new(Text: "montagne")).Single().CurrentDetectionId == nextId,
            "Importing the same empty detection version is idempotent");
        await new CatalogIndexer(catalog, root, detectorIdentity: "new-model", detector: detector).RunAsync([first], default);
        assert(detector.Count == 0, "An independent local detection can be reused without initializing inference");

        await File.WriteAllTextAsync(sidecar, "<broken");
        var failed = await new CatalogIndexer(catalog, root).RunAsync([first], default);
        assert(failed.Errors == 1 && catalog.Search(new(Text: "montagne")).Single().MetadataState == CatalogMetadataState.Invalid,
            "Unreadable XMP preserves prior searchable values");
        File.Delete(sidecar);
        await new CatalogIndexer(catalog, root).RunAsync([first], default);
        assert(catalog.Search(new(Text: "montagne")).Count == 0, "A confirmed absent sidecar clears stale metadata");
        await File.WriteAllBytesAsync(sidecar, originalXmp);
        using (var cancel = new CancellationTokenSource())
        {
            try { await new CatalogIndexer(catalog, root).RunAsync([first, copy], cancel.Token, progress: (_, _) => cancel.Cancel()); }
            catch (OperationCanceledException) { }
        }
        assert(catalog.Search(new(Text: "montagne")).Single().PhotographId == result.PhotographId,
            "Cancellation leaves completed work committed");
        assert((await new CatalogIndexer(catalog, root).RunAsync([first, copy], default)).Reused == 2,
            "Indexing resumes from committed catalog rows");

        await catalog.HashOriginalAsync(root, first, default);
        var renamed = Path.Combine(folder, "moved.jpg");
        File.Move(first, renamed);
        File.Move(sidecar, writer.GetPath(renamed));
        var indexer = new CatalogIndexer(catalog, root);
        visualChanges.Clear();
        assert(indexer.ProbeAvailability(first) == PhotographAvailability.Missing, "A successful directory listing permits a confirmed absence");
        assert(visualChanges.Single() is { Kind: CatalogPeopleChangeKind.Detection } technical &&
            technical.PhotographPath == first, "A missing original retires only its own visual source");
        catalog.PeopleChanged -= visualChanges.Add;
        catalog.MovePhotograph(result.PhotographId, root, "moved.jpg");
        await new CatalogIndexer(catalog, root).RunAsync([renamed], default);
        assert(catalog.Search(new(Text: "montagne")).Single().PhotographId == result.PhotographId, "An explicit move preserves business identity");
        var copied = Path.Combine(folder, "duplicate.jpg");
        File.Copy(renamed, copied);
        File.SetLastWriteTimeUtc(copied, File.GetLastWriteTimeUtc(renamed));
        File.Copy(writer.GetPath(renamed), writer.GetPath(copied));
        await new CatalogIndexer(catalog, root, detectorIdentity: "test-model", extractor: extractor).RunAsync([renamed, copied], default);
        var duplicate = catalog.Search(new(Text: "duplicate")).Single();
        assert(duplicate.PhotographId != result.PhotographId && catalog.ListPortraits(duplicate.PhotographId).Single() != portraitId,
            "A copy with identical portable IDs gets independent relational identities");
        var offline = Path.Combine(temp, "offline");
        Directory.Move(folder, offline);
        assert(new CatalogIndexer(catalog, root).ProbeAvailability(renamed) == PhotographAvailability.Unavailable,
            "An inaccessible directory is marked unavailable instead of missing");
        assert(catalog.Search(new(Text: "montagne")).Count == 2 && catalog.GetPortrait(portraitId) is not null,
            "Search and portraits remain available offline");
        catalog.RelocateRoot(root.StorageRootId, offline);
        catalog.RebuildSearch();
        assert(catalog.Search(new(Text: "montagne")).Count == 2, "Rebuilding FTS restores results from relational data");

        await CheckPipelineAsync(temp, fixture, assert);

        var saved = Path.Combine(temp, "backup.sqlite");
        var restored = Path.Combine(temp, "restored.sqlite");
        catalog.BackupTo(saved);
        var restoredCatalog = CatalogStore.Restore(saved, restored);
        assert(restoredCatalog.CatalogId == catalog.CatalogId && restoredCatalog.GetPortrait(portraitId) is not null &&
            (await restoredCatalog.ReadAsync(result.PhotographId, default)).Count == 2 &&
            restoredCatalog.Search(new(Text: "montagne")).Count == 2, "Backup and restore preserve identity, links, BLOBs and FTS");
        Reject(() => CatalogStore.Restore(saved, restored), "Restore never overwrites an existing destination", assert);
    }

    /// <summary>Checks name-specific checkpoints and reconciliation after an independent post-publication failure.</summary>
    private static async Task CheckPipelineAsync(string temp, string fixture, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(temp, "catalog-pipeline")).FullName;
        var a = Path.Combine(folder, "alpha.jpg");
        var b = Path.Combine(folder, "beta.jpg");
        File.Copy(fixture, a);
        File.Copy(fixture, b);
        var writer = new XmpSidecarWriter();
        var factory = new ImageFileFactory(writer);
        var catalog = CatalogStore.Create(Path.Combine(temp, "pipeline.sqlite"));
        var root = catalog.GetOrAddRoot(folder);
        var indexer = new CatalogIndexer(catalog, root);
        await indexer.RunAsync([a, b], default);
        Guid first = catalog.Search(new(Text: "alpha")).Single().PhotographId;
        Guid person = catalog.CreatePerson();
        catalog.AddPersonName(person, "Alice", primary: true);
        await catalog.ConfirmAsync(new(Guid.NewGuid(), first, person, null), default);

        var projection = await new XmpFaceCache().CaptureAsync(a, "test", default);
        try
        {
            indexer.CheckSemanticProjection(projection);
            throw new Exception("Missing catalog identity silently ignored");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("synchronisée"))
        {
            assert(!ex.Message.Contains("Alice"), "Diagnose unpublished annotations without leaking the label");
        }
        indexer.CheckSemanticProjection(projection with { People = [new($"urn:uuid:{person:D}", "Alice")] });
        var second = catalog.Search(new(Text: "beta")).Single().PhotographId;
        var association = Guid.NewGuid();
        await catalog.ConfirmAsync(new(association, second, person, null), default);
        var cache = new XmpFaceCache();
        var link = new XmpIdentity("Alice", null, person, association);
        await cache.SyncNamesAsync(catalog.CatalogId, b, SourceStamp.Read(b), 1, null, [link], true, false,
            new(), () => { }, default, publicIds: true);
        var mixed = XDocument.Load(writer.GetPath(b));
        XNamespace iptc = "http://iptc.org/std/Iptc4xmpExt/2008-02-29/", rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        var bag = mixed.Descendants(iptc + "PersonInImageWDetails").Single().Element(rdf + "Bag")!;
        var external = new XElement(bag.Elements().Single());
        external.Descendants(iptc + "PersonName").Descendants(rdf + "li").Single().Value = "Autre";
        external.Descendants(iptc + "PersonId").Descendants(rdf + "li").Single().Value = "urn:example:external";
        bag.Add(external);
        mixed.Save(writer.GetPath(b));
        var exported = await cache.CaptureAsync(b, "test", default);
        assert(exported.People.Length == 2 && exported.Exported.Length == 1, "Preserve external and catalog identities with separate provenance");
        indexer.CheckSemanticProjection(exported);
        catalog.Dissociate(association);
        try { indexer.CheckSemanticProjection(exported); throw new Exception("Stale export accepted"); }
        catch (InvalidDataException ex) { assert(ex.Message.Contains(b) && ex.Message.Contains("Synchroniser"), "Deleted exact association detected"); }
        await cache.SyncNamesAsync(catalog.CatalogId, b, SourceStamp.Read(b), 1, null, [], true, false,
            new(), () => { }, default, publicIds: true);
        indexer.CheckSemanticProjection(await cache.CaptureAsync(b, "test", default));
        File.Delete(writer.GetPath(b));
        var statePath = Path.Combine(temp, "catalog-state.json");
        var checkpoint = new StateStore(statePath);
        var ai = new RecordingIntelligence();
        var settings = new RunSettings(Readers: 1, AiWorkers: 1);
        var pipeline = new CatalogPipeline(factory, ai, confirmedContext: indexer.ConfirmedContext);
        await pipeline.RunAsync([a, b], settings, checkpoint, await checkpoint.LoadAsync("catalog", default), true, default);
        assert(ai.Inputs.Count == 2 && ai.Inputs.Count(text => text.Contains("Alice", StringComparison.Ordinal)) == 1 &&
            ai.Observations.Count(text => text.Contains("confirmed_names", StringComparison.Ordinal)) == 1,
            "Only the explicitly associated photo supplies the confirmed name to its stages");
        var retained = await checkpoint.LoadAsync("catalog", default);
        assert(retained.Photos[a].ConfirmedContextKey is not null && retained.Photos[b].ConfirmedContextKey is null,
            "The semantic checkpoint fingerprints only the affected photo's naming context");
        await pipeline.RunAsync([a, b], settings, checkpoint, retained, true, default);
        assert(ai.Inputs.Count == 2 && !File.Exists(writer.GetPath(a)), "Unchanged naming context resumes read-only simulation");
        catalog.AddPersonName(person, "Alicia", primary: true);
        await pipeline.RunAsync([a, b], settings, checkpoint, await checkpoint.LoadAsync("catalog", default), true, default);
        assert(ai.Inputs.Count == 3 && ai.Inputs.Last().Contains("Alicia", StringComparison.Ordinal),
            "Changing a confirmed name repeats only the dependent initial analysis");

        foreach (bool dissociate in (bool[])[false, true])
        {
            var conflictStore = new StateStore(Path.Combine(temp, $"context-{dissociate}.json"));
            var changing = new RecordingIntelligence(() =>
            {
                if (dissociate)
                    catalog.Dissociate((catalog.ReadAsync(first, default).GetAwaiter().GetResult()).Single().PersonAssociationId);
                else catalog.AddPersonName(person, "Alice 2", primary: true);
            });
            var conflict = new CatalogPipeline(factory, changing, confirmedContext: indexer.ConfirmedContext);
            try
            {
                await conflict.RunAsync([a, b], settings, conflictStore, await conflictStore.LoadAsync("conflict", default),
                    false, default);
                assert(false, "Nominative conflict must fail before XMP publication");
            }
            catch (IOException ex) when (ex.Message.Contains("Contexte nominatif", StringComparison.Ordinal))
            {
                assert(!File.Exists(writer.GetPath(a)) && !File.Exists(writer.GetPath(b)) &&
                    (await conflictStore.LoadAsync("conflict", default)).Photos.Count == 2,
                    "Renaming or dissociating during Ollama preserves checkpoints and blocks obsolete publication");
            }
        }

        var secondPhoto = catalog.Search(new(Text: "beta")).Single().PhotographId;
        await catalog.ConfirmAsync(new(Guid.NewGuid(), secondPhoto, person, null), default);
        var sequential = new StateStore(Path.Combine(temp, "sequential-context.json"));
        var sequentialPipeline = new CatalogPipeline(factory, new RecordingIntelligence(), confirmedContext: indexer.ConfirmedContext,
            sidecarPublished: (path, _) =>
            {
                if (path == a) catalog.AddPersonName(person, "Alice 3", primary: true);
                return Task.CompletedTask;
            });
        try
        {
            await sequentialPipeline.RunAsync([a, b], settings, sequential,
                await sequential.LoadAsync("sequential", default), false, default);
            assert(false, "Sequential publication must check the context of the next photograph");
        }
        catch (IOException ex) when (ex.Message.Contains("Contexte nominatif", StringComparison.Ordinal))
        {
            assert(File.Exists(writer.GetPath(a)) && !File.Exists(writer.GetPath(b)),
                "A later naming change fences the affected unwritten photo and preserves earlier writes");
        }
        File.Delete(writer.GetPath(a));

        await pipeline.RunAsync([a, b], settings, checkpoint, await checkpoint.LoadAsync("catalog", default), true, default);

        bool replaced = false;
        var sourceChange = new RecordingIntelligence();
        var replacedSource = new CatalogPipeline(factory, sourceChange, confirmedContext: path =>
        {
            var context = indexer.ConfirmedContext(path);
            if (path == a && !replaced)
            {
                replaced = true;
                using var output = File.Open(path, FileMode.Append);
                output.WriteByte(0);
            }
            return context;
        });
        var replaceStore = new StateStore(Path.Combine(temp, "replaced-source.json"));
        try
        {
            await replacedSource.RunAsync([a], settings, replaceStore, await replaceStore.LoadAsync("replace", default),
                false, default);
            assert(false, "Original replacement must be detected before preview preparation");
        }
        catch (IOException ex) when (ex.Message.Contains("capture du contexte nominatif", StringComparison.Ordinal))
        {
            assert(sourceChange.Inputs.Count == 0, "A new original cannot receive context captured for its earlier source");
        }
        await indexer.RunAsync([a, b], default);

        var beforeReplacementResume = ai.Inputs.Count;
        await pipeline.RunAsync([a, b], settings, checkpoint, await checkpoint.LoadAsync("catalog", default), true, default);
        assert(ai.Inputs.Count == beforeReplacementResume + 1 &&
            !ai.Inputs.Last().Contains("Alice 3", StringComparison.Ordinal) &&
            (await checkpoint.LoadAsync("catalog", default)).Photos[a].ConfirmedContextKey is null &&
            (await checkpoint.LoadAsync("catalog", default)).Photos[b].ConfirmedContextKey is not null,
            "The replacement reaches Ollama without the suspended name while the other photo retains its own context");
        var beforeUnchangedResume = ai.Inputs.Count;
        await pipeline.RunAsync([a, b], settings, checkpoint, await checkpoint.LoadAsync("catalog", default), true, default);
        assert(ai.Inputs.Count == beforeUnchangedResume, "The new semantic checkpoints resume without analyzing either photo again");

        var interrupted = new CatalogPipeline(factory, ai, confirmedContext: indexer.ConfirmedContext,
            sidecarPublished: (_, _) => throw new IOException("Catalogue indisponible après publication"));
        try
        {
            await interrupted.RunAsync([a, b], settings, checkpoint, await checkpoint.LoadAsync("catalog", default), false, default);
            assert(false, "Post-publication catalog failure is surfaced");
        }
        catch (IOException ex) when (ex.Message == "Catalogue indisponible après publication")
        {
            assert(File.Exists(writer.GetPath(a)), "A successful XMP publication survives a failed catalog write");
        }
        await new CatalogIndexer(catalog, root).RunAsync([a], default);
        assert(catalog.Search(new(Text: "Montagne")).Single().PhotographId == first,
            "An independent index pass reconciles the already published XMP");
    }

    /// <summary>Records scoped Ollama inputs without a network dependency.</summary>
    private sealed class RecordingIntelligence(Action? duringFirstAnalysis = null) : ICheckpointFixture
    {
        public List<string> Inputs { get; } = [];
        public IReadOnlyList<string> Observations { get; private set; } = [];

        /// <inheritdoc />
        public Task<PhotoText> AnalyzeAsync(byte[] preview, string instruction, CancellationToken ct)
        {
            Inputs.Add(instruction);
            if (Inputs.Count == 1) duringFirstAnalysis?.Invoke();
            return Task.FromResult(new PhotoText("Montagne", "Neige près du refuge", ["ski", "neige", "hiver"]));
        }

        /// <inheritdoc />
        public Task<string> SummarizeAsync(IReadOnlyList<string> observations, string instruction, CancellationToken ct)
        {
            Observations = observations;
            return Task.FromResult("Paysages d’hiver.");
        }

        /// <inheritdoc />
        public Task<PhotoText> ReviseAsync(PhotoText original, string context, string instruction, CancellationToken ct) =>
            Task.FromResult(new PhotoText(original.Title, original.Description, original.Keywords));
    }

    /// <summary>Verifies the official filename and legacy table format through the storage entry points.</summary>
    private static void CheckFileExtensions(string temp, Action<bool, string> assert)
    {
        string basePath = Path.Combine(temp, "official");
        var catalog = CatalogStore.Create(basePath);
        assert(catalog.Path == basePath + ".imc" && CatalogStore.Open(catalog.Path).CatalogId == catalog.CatalogId &&
            CatalogStore.SchemaVersion == 11, "A new catalog defaults to .imc and retains its validated v11 identity");
        foreach (string extension in (string[])[".IMC", ".sqlite", ".SQLITE3", ".db"])
        {
            string copy = Path.Combine(temp, "legacy" + extension);
            catalog.BackupTo(copy);
            assert(CatalogStore.Open(copy).CatalogId == catalog.CatalogId && File.Exists(copy),
                $"An explicitly named {extension} catalog opens without renaming");
        }

        string backup = Path.Combine(temp, "catalog-backup");
        catalog.BackupTo(backup);
        var restored = CatalogStore.Restore(backup + ".imc", Path.Combine(temp, "catalog-restore"));
        assert(restored.Path.EndsWith(".imc", StringComparison.Ordinal) && restored.CatalogId == catalog.CatalogId,
            "Backup and restore destinations default to .imc");
        string invalid = Path.Combine(temp, "foreign.imc");
        using (var db = new SqliteConnection("Data Source=" + invalid))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE OtherDatabase(Value TEXT)";
            command.ExecuteNonQuery();
        }
        Reject(() => CatalogStore.Open(invalid), "The .imc extension does not bypass SQLite application validation", assert);
        Reject(() => CatalogStore.Restore(invalid, Path.Combine(temp, "invalid-restore")),
            "Restoring from a foreign .imc is rejected", assert);
        assert(!File.Exists(Path.Combine(temp, "invalid-restore.imc")), "A rejected restore does not leave a new catalog");
    }

    /// <summary>Asserts that invalid filesystem or database operations fail explicitly.</summary>
    private static void Reject(Action action, string message, Action<bool, string> assert)
    {
        try { action(); assert(false, message); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SqliteException or InvalidOperationException)
        { assert(true, message); }
    }

    /// <summary>Tracks catalog selection changes independently of the Windows registry.</summary>
    private sealed class TestLocation : ICatalogLocation
    {
        private string? path;
        public int Writes { get; private set; }

        /// <inheritdoc />
        public string? GetPath() => path;

        /// <inheritdoc />
        public void SetPath(string path)
        {
            this.path = path;
            Writes++;
        }
    }

    /// <summary>Records any inference unexpectedly requested by a compatibility path.</summary>
    private sealed class UnexpectedDetector : IFaceDetector
    {
        public int Count { get; private set; }

        /// <inheritdoc />
        public Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token)
        {
            Count++;
            throw new InvalidDataException("Inference should have been skipped");
        }
    }
}
