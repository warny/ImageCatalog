using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageMagick;
using ImageCatalog.Ollama;
using ImageCatalog.Formats.Metadata;
using System.Xml.Linq;

namespace ImageCatalog.Tests;

/// <summary>Exercises the photo editor against SQLite, real originals and guarded companions.</summary>
internal static class ManualEditorTests
{
    /// <summary>Runs a complete offline session, conflict and explicit later detection.</summary>
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "manual")).FullName;
        string image = Path.Combine(folder, "lac.jpg"), xmp = Path.ChangeExtension(image, "xmp");
        using (var frame = new MagickImage(MagickColors.Blue, 100, 60)) frame.Write(image);
        var original = File.ReadAllBytes(image);
        var store = CatalogStore.Create(Path.Combine(folder, "local.imc"));
        var index = new CatalogIndexer(store, store.GetOrAddRoot(folder));
        var photo = await index.SynchronizeAsync(image, default);
        var cancelled = await store.OpenEditorAsync(image);
        cancelled.Associate(cancelled.Create("Abandon"));
        check(!store.ListPeople().Any() && !File.Exists(xmp), "Abandoned session performs no writes");
        var person = store.CreatePerson();
        store.AddPersonName(person, "Élise Marty", primary: true);
        store.AddPersonName(person, "Lili");
        var other = store.CreatePerson();
        store.AddPersonName(other, "Élise Marty", primary: true);
        var session = await store.OpenEditorAsync(image);
        check((await session.SearchAsync("elise mar", true, default)).Length == 2, "Accent folding retains homonyms");
        var match = (await session.SearchAsync("lili", true, default)).Single();
        check(match.Id == person && !session.Associated(match.Uri), "Alias search returns exact identity");
        var mention = session.Mention(match);
        check(session.Mention(match) == mention && (await session.SearchAsync("elise", false, default)).Length == 1, "Local staged link is unique");
        var box = session.AddZone(new(0, 0, .8f, .8f));
        check(session.Zones.Single().Person == null, "Manual box starts anonymous");
        var pending = session.Create("Lou");
        session.Identify(box, pending);
        session.Move(box, new(.1f, 0, .8f, 1));
        var second = session.AddZone(new(0, .1f, .5f, .5f));
        session.Identify(second, pending);
        session.AddZone(new(.5f, .5f, .5f, .5f));
        session.Title = EditorialText.Template([new("Été <&> "), session.Mention(pending), new(" et "), mention]);
        session.Description = EditorialText.Template([mention, new("\n\n山 @mail.fr "), session.Mention(pending)]);
        session.Keywords = "  Lac  \nLAC\n\nÉté\ne\u0301té\n" + string.Join("\n", Enumerable.Range(1, 60));
        await session.SaveAsync();
        check(session.Completed && store.ListPeople().Count == 3 && (await store.ReadAsync(photo, default)).Count == 2,
            "Repeated boxes reuse a single whole-photo association");
        check(store.Search(new(Text: "ete", Keywords: ["Lac"], PersonIds: [pending.Id!.Value])).Single().PhotographId == photo,
            "The same photo is immediately searchable by text, keyword and person");
        check(store.FindPhotos(new(People: new([pending.Id.Value, person], [], [other]), AnonymousRegions: true,
            Edited: true, Confirmed: true)).Photos.Single().Id == photo,
            "R8 combines two manual boxes, an anonymous region and a confirmed whole-photo link exactly once");
        var first = File.ReadAllBytes(xmp);
        var reopened = await store.OpenEditorAsync(image);
        check(!reopened.Dirty && reopened.Snapshot.Keywords.Length == 62 && reopened.Snapshot.Keywords.Take(2).SequenceEqual(["Lac", "Été"]),
            "Stable normalized keyword order");
        check(reopened.Parts(reopened.Description).Any(p => p.Text.Contains("\n\n山")) && reopened.Zones.SequenceEqual(session.Zones),
            "Multiline Unicode and overlapping geometry round trip");
        await reopened.SaveAsync();
        check(first.SequenceEqual(File.ReadAllBytes(xmp)), "No-op preserves companion bytes");
        var input = await new XmpFaceCache().CaptureAsync(image, "test", default);
        index.CheckSemanticProjection(input);
        check(XmpFaceCache.ReadManualRegions(xmp, SourceStamp.Read(image), first).Length == 3,
            "Gallery reads verified regions without a detection");
        var refs = new PersonReferences(100, 60, input.People, input.Faces);
        check(input.Faces.Length == 0 && refs.Json.Contains("manualRegions") && !refs.Json.Contains("Lou") &&
            refs.Projection(true).Contains("Lou"), "Manual regions use name disclosure without fake faces");
        store.AddPersonName(person, "Élise Martin", primary: true);
        await store.SyncPeopleAsync(store.CaptureRecognitionScope(), new(PublicIds: true));
        await new XmpFaceCache().ProcessReferencesAsync(image, null, "", "", default);
        var document = XDocument.Load(xmp);
        check(document.Descendants().Single(e => e.Name.LocalName == "title").Value.Contains("Lou et Élise Martin") &&
            document.Descendants().Single(e => e.Name.LocalName == "description").Value.StartsWith("Élise Martin"), "Offline rename");
        var afterRename = File.ReadAllBytes(xmp);
        document.Descendants().Single(e => e.Name.LocalName == "title").Descendants().Single(e => e.Name.LocalName == "li").Value = "Autre";
        document.Save(xmp);
        try { await store.OpenEditorAsync(image); throw new Exception("Stale public value accepted"); }
        catch (InvalidDataException) { check(true, "External manual changes are detected before offline overwrite"); }
        File.WriteAllBytes(xmp, afterRename);
        var stale = await store.OpenEditorAsync(image);
        stale.Associate(stale.Create("Conflit"));
        File.AppendAllText(xmp, "\n");
        try { await stale.SaveAsync(); throw new Exception("Stale write accepted"); }
        catch (IOException) { check(store.ListPeople().Count == 3, "Concurrent edit rolls back staged people"); }
        var clear = await store.OpenEditorAsync(image);
        clear.Title = clear.Description = EditorialText.Template([]);
        clear.Keywords = "";
        clear.Identify(second, null);
        clear.Move(second, null);
        await clear.SaveAsync();
        var cleared = await store.OpenEditorAsync(image);
        check(cleared.Keywords.Length == 0 && cleared.Parts(cleared.Title).Length == 0 && cleared.Zones.Count == 2,
            "Manual deletion keeps other boxes and allows empty fields");
        var provider = store.RegisterRecognitionProvider(PersonGroupingTests.Contract).RecognitionProviderId;
        check(store.ReadRecognitionPhoto(provider, photo).Faces.Count == 0 && store.ListOccurrences(new()).Count == 0,
            "Manual regions are absent from recognition inputs");
        var handler = new FakeHandler("Lac");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await ReferenceRunner.RunAsync(folder, [image], new OllamaClient(http, "test"), "test", http.BaseAddress,
            16384, "stem", Path.Combine(folder, "state.json"), new(1, 1, 1), false, false, default,
            enrichment: new EnrichmentOptions());
        check(handler.ManualProjection is { } prompt && prompt.Contains("manual-person") && prompt.Contains("IC_P") &&
            !prompt.Contains("Lou") && !prompt.Contains(pending.Uri), "Simulated Ollama receives manual geometry and aliases only");
        var analyzed = await store.OpenEditorAsync(image);
        check(handler.Calls > 0 && analyzed.Keywords.Length == 0 && analyzed.Parts(analyzed.Title).Length == 0 &&
            analyzed.Parts(analyzed.Description).Length == 0 && analyzed.Zones.SequenceEqual(cleared.Zones) &&
            XDocument.Load(xmp).Descendants().Any(n => n.Name.LocalName == "Analysis"), "Reanalysis respects explicit deletions");
        var unstaged = await store.OpenEditorAsync(image);
        unstaged.Identify(box, null);
        unstaged.Title = EditorialText.Template([new("Ancienne mention", pending.Uri)]);
        try { await unstaged.SaveAsync(); throw new Exception("Dangling pointer accepted"); }
        catch (InvalidDataException) { check(!unstaged.Published, "A removed region cannot leave a dangling pointer"); }
        var detection = PhotoFaceDetection.FromInference(image, SourceStamp.Read(image), 100, 60, "explicit",
            [new(new(.2f, .2f, .1f, .1f), .95f)]);
        await new XmpFaceCache().SaveAsync(detection, default);
        store.ImportDetection(photo, detection);
        var detected = await store.OpenEditorAsync(image);
        check(detected.Zones.Count == 3 && detected.Zones.Single(z => z.Id == box).Person == pending.Uri,
            "Explicit detection preserves manual geometry");
        var automatic = detected.Zones.Single(z => z.Occurrence != null);
        detected.Identify(automatic.Id, match with { Name = "Élise Martin" });
        await detected.SaveAsync();
        var mixed = await store.OpenEditorAsync(image);
        check(mixed.Zones.Single(z => z.Id == automatic.Id).Person == match.Uri, "Assigning a real occurrence preserves its identifier");
        index.CheckSemanticProjection(await new XmpFaceCache().CaptureAsync(image, "test", default));
        mixed.Identify(automatic.Id, pending with { Pending = false });
        await mixed.SaveAsync();
        var reassigned = await store.OpenEditorAsync(image);
        check(reassigned.Zones.Single(z => z.Id == automatic.Id).Person == pending.Uri, "Explicit face reassignment");
        reassigned.Identify(automatic.Id, null);
        await reassigned.SaveAsync();
        check((await store.OpenEditorAsync(image)).Zones.Single(z => z.Id == automatic.Id).Person == null,
            "Clearing the face keeps the occurrence");
        check(File.ReadAllBytes(image).SequenceEqual(original), "Original unchanged");
        var recognition = store.ReadRecognitionPhoto(provider, photo);
        var vector = new float[16];
        vector[0] = 1;
        store.PublishRecognitionPhoto(recognition, [new(automatic.Id, vector)]);
        store.GroupPeople(PersonGroupingTests.Policy);
        check(recognition.Faces.Count == 1 && store.ListOccurrences(new()).Single().FaceOccurrenceId == automatic.Id &&
            (await store.OpenEditorAsync(image)).Zones.Single(z => z.Id == box).Person == pending.Uri,
            "Only the real occurrence receives an embedding and participates in later grouping");
        await Recovery(folder, store, index, check);
        var replaced = await store.OpenEditorAsync(image);
        replaced.Keywords = "test";
        var before = File.ReadAllBytes(xmp);
        var time = File.GetLastWriteTimeUtc(image);
        original[^2] ^= 1;
        File.WriteAllBytes(image, original);
        File.SetLastWriteTimeUtc(image, time);
        try { await replaced.SaveAsync(); throw new Exception("Replaced source accepted"); }
        catch (IOException) { check(before.SequenceEqual(File.ReadAllBytes(xmp)), "Same-size source replacement is rejected"); }
        await Orientations(folder, store, index, check);
        check(EditorialText.Query("a@b") == null && EditorialText.Query("de @@Oli Mar") == (3, true, "Oli Mar") &&
            EditorialText.Query("de @") == (3, false, ""), "Two scopes and email addresses");
    }

    /// <summary>Simulates a companion going offline between the SQL commit and targeted indexing.</summary>
    private static async Task Recovery(string folder, CatalogStore store, CatalogIndexer index, Action<bool, string> check)
    {
        string path = Path.Combine(folder, "recovery.jpg"), xmp = Path.ChangeExtension(path, "xmp");
        using (var frame = new MagickImage(MagickColors.White, 80, 60)) frame.Write(path);
        await index.SynchronizeAsync(path, default);
        var draft = await store.OpenEditorAsync(path);
        draft.Associate(draft.Create("Réconciliation"));
        int count = store.ListPeople().Count;
        /// <summary>Moves the test sidecar only after the identity transaction commits.</summary>
        void Disconnect(CatalogPeopleChange _) => File.Move(xmp, xmp + ".offline");
        store.PeopleChanged += Disconnect;
        try { await draft.SaveAsync(); throw new Exception("Incomplete indexing was accepted"); }
        catch (IOException) { check(draft.Published && !draft.Completed, "Incomplete indexing is explicitly signaled"); }
        finally { store.PeopleChanged -= Disconnect; }
        File.Move(xmp + ".offline", xmp);
        var bytes = File.ReadAllBytes(xmp);
        await draft.SaveAsync();
        check(draft.Completed && bytes.SequenceEqual(File.ReadAllBytes(xmp)) && store.ListPeople().Count == count + 1,
            "Retry after publication only reindexes the photo");
        var doc = XDocument.Load(xmp);
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace extra = "urn:fixture:custom";
        var description = doc.Descendants(rdf + "Description").First();
        description.Add(new XElement(extra + "Note", "à conserver"), new XElement(dc + "title", new XElement(rdf + "Alt",
            new XElement(rdf + "li", new XAttribute(XNamespace.Xml + "lang", "fr-FR"), "Variante"))));
        doc.Save(xmp);
        var changes = await store.OpenEditorAsync(path);
        changes.Title = EditorialText.Template([new("Nouvelle valeur")]);
        var zone = changes.AddZone(new(.1f, 0, .3f, .4f));
        await changes.SaveAsync();
        var result = XDocument.Load(xmp);
        check(result.Descendants(extra + "Note").Single().Value == "à conserver" &&
            result.Descendants(dc + "title").Descendants(rdf + "li").Any(li => li.Value == "Variante"),
            "A manual edit retains foreign properties and translations");
        XNamespace mwg = "http://www.metadataworkinggroup.com/schemas/regions/";
        var regions = result.Descendants(mwg + "RegionList").Single().Element(rdf + "Bag")!;
        regions.Descendants(mwg + "Extensions").Single().Add(new XElement(extra + "Comment", "annotation"));
        regions.Add(new XElement(rdf + "li", new XAttribute(rdf + "parseType", "Resource"),
            new XElement(mwg + "Name", "Tiers")));
        result.Save(xmp);
        var move = await store.OpenEditorAsync(path);
        move.Move(zone, new(.2f, .2f, .6f, .6f));
        await move.SaveAsync();
        var moved = XDocument.Load(xmp);
        check(moved.Descendants(extra + "Comment").Single().Value == "annotation" &&
            moved.Descendants(mwg + "Name").Single().Value == "Tiers", "Movement preserves third-party regions and extensions");
        var concurrent = await store.OpenEditorAsync(path);
        concurrent.Keywords = "test";
        store.AddPersonName(concurrent.People.Single().Id!.Value, "Renommée", primary: true);
        try { await concurrent.SaveAsync(); throw new Exception("Concurrent rename accepted"); }
        catch (IOException) { check(!concurrent.Published, "A concurrent rename prevents publication"); }
    }

    /// <summary>Verifies independent stored centers and editor round-trips across every EXIF transform.</summary>
    private static async Task Orientations(string folder, CatalogStore store, CatalogIndexer index, Action<bool, string> check)
    {
        (double X, double Y)[] centers =
            [(.25, .375), (.75, .375), (.75, .625), (.25, .625), (.375, .25), (.375, .75), (.625, .75), (.625, .25)];
        for (ushort code = 1; code <= 8; code++)
        {
            string path = Path.Combine(folder, $"manual-{code}.jpg");
            using (var frame = new MagickImage(MagickColors.White, 80, 40))
            {
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Orientation, code);
                frame.SetProfile(exif);
                frame.Orientation = (Orientation)code;
                frame.Write(path);
            }
            await index.SynchronizeAsync(path, default);
            var session = await store.OpenEditorAsync(path);
            session.AddZone(new(.125f, .25f, .25f, .25f));
            await session.SaveAsync();
            var center = XDocument.Load(Path.ChangeExtension(path, "xmp")).Descendants().Single(e => e.Name.LocalName == "Area");
            XNamespace a = "http://ns.adobe.com/xmp/sType/Area#";
            check(((double)center.Element(a + "x")!, (double)center.Element(a + "y")!) == centers[code - 1] &&
                (await store.OpenEditorAsync(path)).Zones.SequenceEqual(session.Zones), $"Manual EXIF {code}");
        }
    }
}
