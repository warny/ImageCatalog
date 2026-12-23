using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageMagick;
using System.Diagnostics;
using System.Xml.Linq;

namespace ImageCatalog.Tests;

/// <summary>Exercises the shared exporter against real SQLite stores and synthetic JPEG files.</summary>
internal static class PeopleXmpTests
{
    /// <summary>Executes a competing catalog edit immediately after the atomic replacement.</summary>
    private sealed class AfterPublication(Action<string> edit) : IProgress<string>
    {
        /// <inheritdoc />
        public void Report(string value) => edit(value);
    }

    /// <summary>Tests the opt-in policy on one real publication graph with no model.</summary>
    private static async Task CheckAutomaticAsync(string folder, MagickImage jpeg, Action<bool, string> assert)
    {
        var store = CatalogStore.Create(Path.Combine(folder, "automatic.imc"));
        var index = new CatalogIndexer(store, store.GetOrAddRoot(folder));
        var provider = store.RegisterRecognitionProvider(PersonGroupingTests.Contract).RecognitionProviderId;
        foreach (var name in (string[])["one", "two"])
        {
            string path = Path.Combine(folder, name + ".jpg");
            jpeg.Write(path, MagickFormat.Jpeg);
            var id = await index.SynchronizeAsync(path, default);
            var occurrence = store.ImportDetection(id, PhotoFaceDetection.FromInference(path, SourceStamp.Read(path), 80, 40,
                "fixture", [new(new(.1f, .1f, .2f, .2f), .9f)])).Single();
            var vector = new float[16];
            vector[0] = 1;
            store.PublishRecognitionPhoto(store.ReadRecognitionPhoto(provider, id), [new(occurrence.FaceOccurrenceId, vector)]);
        }
        store.GroupPeople(PersonGroupingTests.Policy);
        var scope = store.CaptureRecognitionScope();
        var owner = store.ListOccurrences(new()).First().PersonId!.Value;
        store.AddPersonName(owner, "Auto", primary: true);
        assert((await store.SyncPeopleAsync(scope, new())) is { Created: 0, Excluded: 2, ExitCode: 0 },
            "Automatic names are withheld by default");
        var export = await store.SyncPeopleAsync(scope, new(Solid: PersonGroupingTests.Policy, Identifiers: true, PublicIds: true));
        assert(export is { Created: 1, Excluded: 1, ExitCode: 0 }, "Only the validated solid match qualifies, not its founder");
        string published = new[] { "one", "two" }.Select(name => Path.Combine(folder, name + ".jpg"))
            .Single(path => File.Exists(Path.ChangeExtension(path, "xmp")));
        var observation = await new XmpFaceCache().CaptureAsync(published, "semantic", default);
        index.CheckSemanticProjection(observation);
        assert(observation.Exported.Length == 1, "Validate a published solid decision using its recorded recognition policy");
        var editor = await store.OpenEditorAsync(published);
        assert(editor.People.Single().Id == owner && editor.Zones.Single().Person == editor.People.Single().Uri,
            "The offline editor reuses the previously published, validated solid match");
        store.InvalidateRecognitionProcessing(provider, 100);
        try { index.CheckSemanticProjection(observation); throw new Exception("Obsolete automatic evidence accepted"); }
        catch (InvalidDataException ex) { assert(ex.Message.Contains("Synchroniser"), "Provider invalidation retires exported automatic identity"); }
        assert((await store.SyncPeopleAsync(scope, new())).Removed == 2, "Turning off automatic export clears the previous name");
    }

    /// <summary>Injects edits precisely at the publication fence and tests unowned values.</summary>
    private static async Task CheckGuardsAsync(string folder, MagickImage jpeg, Action<bool, string> assert)
    {
        string image = Path.Combine(folder, "guards.jpg");
        jpeg.Write(image, MagickFormat.Jpeg);
        var cache = new XmpFaceCache();
        var stamp = SourceStamp.Read(image);
        var detection = PhotoFaceDetection.FromInference(image, stamp, 80, 40, "fixture", [new(new(.2f, .2f, .3f, .3f), .8f)]);
        await cache.SaveAsync(detection, default);
        var original = File.ReadAllBytes(image);
        string file = Path.ChangeExtension(image, "xmp");
        var anonymous = File.ReadAllBytes(file);
        var catalog = Guid.NewGuid();
        var link = new XmpIdentity("Ada", detection.Occurrences.Single().Id, Guid.NewGuid(), Guid.NewGuid());
        /// <summary>Uses the shared writer and injects a deterministic last-minute observation.</summary>
        Task<SidecarWriteResult> Publish(XmpIdentity[] links, Action verify) =>
            cache.SyncNamesAsync(catalog, image, stamp, 1, detection, links, false, false, new(), verify, default);
        /// <summary>Requires a refusal with no backup or leaked temporary file.</summary>
        async Task Refuse(Action verify)
        {
            try { await Publish([link], verify); throw new InvalidOperationException("Unsafe publication"); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Xml.XmlException or OperationCanceledException)
            {
                assert(!Directory.EnumerateFiles(folder).Any(p => p.StartsWith(file + ".", StringComparison.Ordinal)), "Rejected projection does not leave a temporary or backup file");
            }
        }
        await Refuse(() => throw new OperationCanceledException());
        await Refuse(() => throw new IOException("Observation changed"));
        await Refuse(() => File.AppendAllText(file, " "));
        assert(File.ReadAllBytes(file).Length == anonymous.Length + 1, "The concurrent edit survived");
        File.WriteAllBytes(file, anonymous);
        File.WriteAllText(image + ".xmp", "collision");
        await Refuse(() => { });
        File.Delete(image + ".xmp");
        File.WriteAllText(file, "<!DOCTYPE x><x/>");
        await Refuse(() => { });
        File.WriteAllBytes(file, anonymous);
        var xml = XDocument.Load(file);
        XNamespace mwg = "http://www.metadataworkinggroup.com/schemas/regions/";
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace iptc = "http://iptc.org/std/Iptc4xmpExt/2008-02-29/";
        xml.Descendants(mwg + "Area").Single().Parent!.Add(new XElement(mwg + "Name", link.Name));
        xml.Descendants(rdf + "Description").First().Add(new XElement(iptc + "PersonInImage",
            new XElement(rdf + "Bag", new XElement(rdf + "li", link.Name))));
        xml.Save(file);
        assert(!(await Publish([link], () => { })).Changed && !(await Publish([], () => { })).Changed,
            "The same external name is neither adopted nor removed");
        File.WriteAllBytes(file, anonymous);
        var writer = new XmpSidecarWriter();
        await Task.WhenAll(Publish([link], () => { }), writer.WriteAsync(image, new("Test", "Description", ["one", "two", "three"]), null, default));
        var result = XDocument.Load(file);
        assert(result.Descendants(mwg + "Name").Single().Value == link.Name &&
            result.Descendants().Any(n => n.Name.LocalName == "title" && n.Value.Trim() == "Test") &&
            File.ReadAllBytes(image).SequenceEqual(original), "Semantic and identity writes commute without modifying the source");
        File.AppendAllText(image, "x");
        try { await Publish([], () => { }); throw new InvalidOperationException("Changed source accepted"); }
        catch (IOException) { assert(XDocument.Load(file).Descendants(mwg + "Name").Any(), "Changed source defers removal"); }
    }

    /// <summary>Measures isolated publication and replay with a known digest and padded JPEG sources.</summary>
    internal static async Task MeasureContentAsync(string root)
    {
        foreach (int size in (int[])[5, 15, 40])
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, size.ToString())).FullName;
            string image = Path.Combine(folder, "content.jpg");
            using (var jpeg = new MagickImage(MagickColors.White, 4000, 3000)) jpeg.Write(image, MagickFormat.Jpeg);
            using (var output = File.OpenWrite(image)) output.SetLength(size * 1048576L);
            var store = CatalogStore.Create(Path.Combine(folder, "hash.imc"));
            var index = new CatalogIndexer(store, store.GetOrAddRoot(folder));
            var id = await index.SynchronizeAsync(image, default);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(image)));
            using (var db = RecognitionCatalogTests.Connect(store.Path))
                RecognitionCatalogTests.Execute(db, $"UPDATE Photograph SET ContentHash=X'{hash}'");
            var face = store.ImportDetection(id, PhotoFaceDetection.FromInference(image, SourceStamp.Read(image), 4000, 3000,
                "fixture", [new(new(.1f, .1f, .2f, .2f), .9f)])).Single();
            var person = store.CreatePersonWithFaces("Test", [face.FaceOccurrenceId]);
            var scope = store.CaptureRecognitionScope();
            foreach (var stage in (string[])["publish", "replay", "rename"])
            {
                if (stage == "rename") store.AddPersonName(person, "Modified", primary: true);
                var timer = Stopwatch.StartNew();
                var result = await store.SyncPeopleAsync(scope, new());
                if (result.ExitCode != 0) throw new InvalidDataException(string.Join(", ", result.Diagnostics));
                Console.WriteLine($"{size} {stage} {timer.Elapsed.TotalMilliseconds:F2} {result.ProjectionMs:F2} {result.Originals} {result.HashBytes} {result.HashMilliseconds:F2} {result.Reads} {result.Published}");
            }
            File.Delete(image);
        }
    }

    /// <summary>Creates synthetic observations without calling a detector or an embedding provider.</summary>
    internal static async Task RunAsync(string root, Action<bool, string> assert, int count = 1)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "export-" + count)).FullName;
        var store = CatalogStore.Create(Path.Combine(folder, "test.imc"));
        var index = new CatalogIndexer(store, store.GetOrAddRoot(folder));
        var person = store.CreatePerson("1980-01-02", "secret");
        store.AddPersonName(person, "Éva", primary: true);
        using var jpeg = new MagickImage(MagickColors.White, 80, 40);
        var paths = Enumerable.Range(0, count).Select(i => Path.Combine(folder, $"image{i}.jpg")).ToArray();
        foreach (var path in paths) jpeg.Write(path, MagickFormat.Jpeg);
        await index.RunAsync(paths, default);
        var selection = store.CaptureRecognitionScope();
        foreach (var photo in selection)
        {
            var detection = PhotoFaceDetection.FromInference(photo.Path, SourceStamp.Read(photo.Path), 80, 40,
                "fixture", [new(new(.1f, .1f, .2f, .2f), .9f), new(new(.4f, .1f, .2f, .2f), .9f)]);
            var faces = store.ImportDetection(photo.PhotographId, detection);
            foreach (var face in faces)
                await store.ConfirmAsync(new(Guid.NewGuid(), photo.PhotographId, person, face.FaceOccurrenceId.ToString("N")), default);
        }
        var extra = store.CreatePerson();
        store.AddPersonName(extra, "Lou", primary: true);
        var first = selection.First();
        await store.ConfirmWholePhotographAsync(first.PhotographId, extra, default);
        string file = Path.ChangeExtension(first.Path, "xmp");
        if (count == 1)
            assert((await store.SyncPeopleAsync(selection, new(Simulate: true))).Created == 1 && !File.Exists(file), "Preview creates no file");
        /// <summary>Measures the end-to-end pass without including fixture setup.</summary>
        async Task<PeopleSyncReport> Measure(string stage, bool interrupt = false)
        {
            using var stop = new CancellationTokenSource();
            var clock = Stopwatch.StartNew();
            long memory = GC.GetTotalAllocatedBytes(true);
            var report = await store.SyncPeopleAsync(selection, new(Identifiers: true),
                p => { if (interrupt && p.Done == count / 2) stop.Cancel(); }, token: stop.Token);
            if (count > 1) Console.WriteLine($"{count} {stage} {clock.ElapsedMilliseconds} {report.ProjectionMs:F0} {report.Transactions} {report.Scans} {report.Reads} {report.Originals} {report.Created} {report.Modified} {report.Bytes} {(GC.GetTotalAllocatedBytes(true)-memory)/1048576.0:F1} {report.ExitCode}");
            assert(report.ExitCode == (interrupt ? 130 : 0), string.Join(";", report.Diagnostics.Take(2)));
            return report;
        }
        assert((await Measure("initial")).Created == count, "First projection");
        var before = File.ReadAllText(file);
        XNamespace mwg = "http://www.metadataworkinggroup.com/schemas/regions/";
        var xml = XDocument.Parse(before);
        assert(xml.Descendants(mwg + "Name").Count(n => n.Value == "Éva") == 2 &&
            xml.Descendants().Single(n => n.Name.LocalName == "PersonInImage").Descendants().Count(n => n.Value == "Lou") == 1 &&
            !before.Contains("secret") && !before.Contains("1980-01-02"), "Face and whole-photo names without private notes");
        assert((await Measure("replay")).Unchanged == count && !Directory.EnumerateFiles(folder, "*.bak").Any(), "Replay produces no backups");
        store.AddPersonName(person, "Alex", primary: true);
        if (count > 1)
        {
            File.Copy(file, Path.Combine(root, $"interop-{count}.xmp"));
            await Measure("rename");
            store.DeletePerson(store.ReviewPersonState(extra));
            await Measure("single");
            store.AddPersonName(person, "Kim", primary: true);
            await Measure("stop", true);
            await Measure("resume");
            var fresh = PhotoFaceDetection.FromInference(first.Path, SourceStamp.Read(first.Path), 80, 40, "fixture", []);
            await new XmpFaceCache().SaveAsync(fresh, default);
            store.ImportDetection(first.PhotographId, fresh);
            assert((await Measure("redetect")).Modified == 1, "Only the refreshed photograph needs reconciliation");
            store.DeletePerson(store.ReviewPersonState(person));
            await Measure("delete");
            return;
        }
        await CheckAutomaticAsync(folder, jpeg, assert);
        await CheckGuardsAsync(folder, jpeg, assert);
        await PublicationTests.RunAsync(folder, first.Path, assert);
        var cache = new XmpFaceCache();
        var stamp = SourceStamp.Read(first.Path);
        var restored = await cache.ReadAsync(first.Path, "fixture", default);
        var metadata = await new ImageCatalog.Formats.Metadata.XmpSidecarReader().ReadAsync(file, null, default);
        assert(metadata.Fields["People"].Contains("Lou") && metadata.Fields["NamedRegions"].Contains("ImageCatalog"),
            "Read-only metadata exposes people and attributed regions");
        try
        {
            await cache.SyncNamesAsync(Guid.NewGuid(), first.Path, stamp, 1, restored, [], false, false, new(), () => { }, default);
            throw new InvalidOperationException("Foreign publication was accepted");
        }
        catch (InvalidDataException) { assert(File.ReadAllText(file) == before, "Other catalogs cannot remove names"); }
        xml.Descendants(mwg + "Name").First().Value = "External";
        xml.Save(file);
        var external = File.ReadAllBytes(file);
        var conflict = await store.SyncPeopleAsync(selection, new());
        assert(conflict.Details.Single() is { Actual: "External", Previous: "Éva", Requested: "Alex" } &&
            external.SequenceEqual(File.ReadAllBytes(file)), "External edit survives and reports the three values");
        File.WriteAllText(file, before);
        assert((await Measure("rename")).Replaced == 2, "Rename applies to both occurrences");
        assert(await new XmpFaceCache().ReadAsync(first.Path, "fixture", default) != null, "Named regions preserve detection");
        /// <summary>Checks an obsolete private association before the explicit export repairs it.</summary>
        async Task RejectStale(string operation)
        {
            var bytes = File.ReadAllBytes(file);
            var prior = await cache.CaptureAsync(first.Path, "test", default);
            try { index.CheckSemanticProjection(prior); throw new Exception("Stale export accepted after " + operation); }
            catch (InvalidDataException ex)
            {
                assert(ex.Message.Contains("Synchroniser") && bytes.SequenceEqual(File.ReadAllBytes(file)),
                    "Reject obsolete publication without writing after " + operation);
            }
        }
        var merge = store.MergePeople(store.PreviewPersonMerge(person, extra), new(), default);
        await RejectStale("merge");
        assert((await Measure("merge")).Replaced == 2, "Merge follows the destination");
        store.UndoPersonMerge(merge);
        assert((await Measure("undo")).Replaced == 2, "Undo restores the source");
        store.ChangePersonState(store.ReviewPersonState(person), PersonState.Unknown);
        assert((await Measure("hide")).Removed == 3, "Unknown removes both names and the single IPTC value");
        store.ChangePersonState(store.ReviewPersonState(person), PersonState.Active);
        assert((await Measure("show")).Added == 3, "Reactivation restores names");
        var second = CatalogStore.Open(store.Path);
        var alias = second.CreatePerson();
        second.AddPersonName(alias, "Alex", primary: true);
        var association = (await store.ReadAsync(first.PhotographId, default)).First(a => a.PersonId == person);
        await store.ReassignAsync(person, alias, [association.PersonAssociationId], default);
        await RejectStale("homonym reassignment");
        assert((await Measure("homonym")).Modified == 1 && File.ReadAllText(file).Contains(alias.ToString()),
            "Homonym reassignment changes private ownership while retaining one public name");
        store.Dissociate(association.PersonAssociationId);
        await RejectStale("detach one occurrence");
        store.SetFacesIgnored([Guid.Parse(association.FaceOccurrenceId!)], true);
        await RejectStale("ignored occurrence");
        assert((await Measure("detach")).Removed == 1, "The remaining occurrence still justifies the IPTC name");
        store.DeletePerson(store.ReviewPersonState(person));
        assert((await Measure("delete")).Removed == 2 && !File.ReadAllText(file).Contains("Alex"), "Physical deletion needs no tombstone");
        second.AddPersonName(extra, "Simone", primary: true);
        var raced = await store.SyncPeopleAsync(selection, new(), written: new AfterPublication(path =>
            second.AddPersonName(extra, "Marie", primary: true)));
        assert(raced is { Published: 1, Deferred: 1, ExitCode: 2 } && File.ReadAllText(file).Contains("Simone"),
            "A second instance changing the name after replacement leaves an explicit deferred result");
        var notifications = new CapturedProgress<string>();
        var caughtUp = await store.SyncPeopleAsync(selection, new(), written: notifications);
        var replay = await store.SyncPeopleAsync(selection, new(), written: notifications);
        assert(caughtUp.Published == 1 && replay.Unchanged == 1 && notifications.Values.SequenceEqual([first.Path]) &&
            File.ReadAllText(file).Contains("Marie"), "Only the corrective publication notifies the gallery");
        File.Move(first.Path, first.Path + ".offline");
        second.DeletePerson(second.ReviewPersonState(extra));
        var delayed = await store.SyncPeopleAsync(selection, new());
        assert(delayed.Unavailable == 1 && File.ReadAllText(file).Contains("Marie"), "Missing source preserves the sidecar after deletion");
        File.Move(first.Path + ".offline", first.Path);
        assert((await Measure("online")).Removed == 1 && !File.ReadAllText(file).Contains("Marie") &&
            !XDocument.Load(file).Descendants().Any(n => n.Name.LocalName == "PersonInImage"),
            "The remaining global name is removed when the source returns");
    }
}
