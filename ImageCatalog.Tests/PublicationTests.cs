using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Index;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace ImageCatalog.Tests;

/// <summary>Exercises destructive changes using deliberately altered copies of a genuine publication.</summary>
internal static class PublicationTests
{
    /// <summary>Injects a competing action at digest completion, before validating the observations again.</summary>
    private static async Task CheckFencesAsync(string folder, string source, Action<bool, string> assert)
    {
        var store = CatalogStore.Create(Path.Combine(folder, "fences.imc"));
        var index = new CatalogIndexer(store, store.GetOrAddRoot(folder));
        foreach (bool preview in (bool[])[true, false])
        foreach (string change in (string[])["rename", "transfer", "hide", "delete", "stamp", "create", "collision", "remove", "cancel"])
        {
            string photo = Path.Combine(folder, $"fence-{change}-{preview}.jpg");
            File.Copy(source, photo);
            string file = Path.ChangeExtension(photo, "xmp");
            var stamp = SourceStamp.Read(photo);
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(photo)));
            var photograph = await index.SynchronizeAsync(photo, default);
            var person = store.CreatePerson();
            store.AddPersonName(person, "Ada", primary: true);
            var link = Guid.NewGuid();
            await store.ConfirmAsync(new(link, photograph, person, null), default);
            var observed = store.ReviewPersonState(person);
            const string empty = """<rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"><rdf:Description rdf:about=""/></rdf:RDF>""";
            if (change != "create") File.WriteAllText(file, empty);
            var changes = new XmpNameChanges();
            using var cancel = new CancellationTokenSource();
            bool injected = false;
            /// <summary>Changes catalog or file state only after the single source digest has completed.</summary>
            void Verify()
            {
                if (changes.HashBytes == 0) return;
                if (!injected)
                {
                    injected = true;
                    switch (change)
                    {
                        case "rename": store.AddPersonName(person, "Marie", primary: true); break;
                        case "transfer": store.ReassignMany(store.CreatePerson(), [link]); break;
                        case "hide": store.ChangePersonState(observed, PersonState.Unknown); break;
                        case "delete": store.DeletePerson(observed); break;
                        case "stamp": File.SetLastWriteTimeUtc(photo, DateTime.UtcNow.AddDays(-1)); break;
                        case "create": File.WriteAllText(file, "other"); break;
                        case "collision": File.WriteAllText(photo + ".xmp", "other"); break;
                        case "remove": File.Delete(file); break;
                        case "cancel": cancel.Cancel(); break;
                    }
                }
                if (!(store.ReadAsync(photograph, default).GetAwaiter().GetResult().Any(a => a.PersonId == person)) ||
                    store.ReviewPersonState(person) != observed) throw new IOException("Stale projection");
            }
            var cache = new XmpFaceCache();
            try
            {
                await cache.SyncNamesAsync(store.CatalogId, photo, stamp, 1, null, [new("Ada", null, person, link)],
                    false, preview, changes, Verify, cancel.Token, hash);
                throw new InvalidOperationException("Stale document accepted");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
            {
                assert(injected && changes.HashBytes == stamp.Length && cache.OriginalOpensForSave == (change == "create" ? 2 : 1) &&
                    (change == "remove" ? !File.Exists(file) : File.ReadAllText(file) == (change == "create" ? "other" : empty)) &&
                    !Directory.GetFiles(folder).Any(p => p.StartsWith(file + ".", StringComparison.Ordinal)) &&
                    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(photo))) == hash &&
                    (ex is OperationCanceledException) == (change == "cancel"), $"Post-hash fence {change}, simulation={preview}");
            }
        }
    }

    /// <summary>Checks compact and expanded claims on independent subjects and read-only geometry labels.</summary>
    private static async Task CheckSubjectsAsync(string photo, Guid owner, PhotoFaceDetection detection, XmpIdentity face, XmpIdentity global,
        string baseline, Action<bool, string> assert)
    {
        string file = Path.ChangeExtension(photo, "xmp");
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        var cache = new XmpFaceCache();
        var reader = new XmpSidecarReader();
        var doc = XDocument.Parse(baseline);
        var other = new XElement(rdf + "Description", new XAttribute(rdf + "about", "other"),
            new XAttribute(XNamespace.Get("urn:other") + "note", "keep"));
        doc.Descendants(rdf + "RDF").Single().Add(other);
        var publication = doc.Descendants().Single(e => e.Name.LocalName == "Publication").Name;
        XName[] properties = [publication, XNamespace.Get("https://warny.github.io/ImageCatalog/ns/people/2.0/") + "Publication",
            .. doc.Descendants().Where(e => e.Name.LocalName is "Detection" or "Regions" or "PersonInImage").Select(e => e.Name)];
        int backups = Directory.GetFiles(Path.GetDirectoryName(file)!, "publication.xmp.*.bak").Length;
        foreach (var key in properties)
        foreach (int form in (int[])[1, 2, 3])
        {
            if ((form & 1) != 0) other.SetAttributeValue(key, "foreign");
            if ((form & 2) != 0) other.SetElementValue(key, "foreign");
            doc.Save(file);
            var bytes = File.ReadAllBytes(file);
            foreach (bool preview in (bool[])[true, false])
            {
                try
                {
                    await cache.SyncNamesAsync(owner, photo, detection.Stamp, 1, null, [], false, preview, new(), () => { }, default);
                    throw new InvalidOperationException("Foreign claim accepted");
                }
                catch (InvalidDataException ex)
                {
                    assert(ex.Message.Contains("sujets RDF") && File.ReadAllBytes(file).SequenceEqual(bytes),
                        $"Independent {key} protected, form={form}, preview={preview}");
                }
            }
            other.SetAttributeValue(key, null);
            other.SetElementValue(key, null);
        }
        doc.Save(file);
        var before = File.ReadAllBytes(file);
        foreach (bool preview in (bool[])[true, false])
        {
            var changes = new XmpNameChanges();
            var result = await cache.SyncNamesAsync(owner, photo, detection.Stamp, 1, detection,
                [face, global], true, preview, changes, () => { }, default, "unused");
            assert(!result.Changed && changes.HashBytes == 0 && cache.OriginalOpensForSave == 0 &&
                File.ReadAllBytes(file).SequenceEqual(before) && backups == Directory.GetFiles(Path.GetDirectoryName(file)!, "publication.xmp.*.bak").Length,
                "Unrelated subject and matching labels require no write or source read");
        }
        var x = doc.Descendants().Single(e => e.Name.LocalName == "x");
        x.Value = "0.91";
        doc.Save(file);
        var read = await reader.ReadAsync(file, null, default);
        assert(read.Fields["NamedRegions"].Contains("géométrie modifiée"), "Moved face is not displayed as verified");
        File.WriteAllText(file, baseline);
    }

    /// <summary>Verifies authority, deferred reconciliation, and file fences independently of model inference.</summary>
    internal static async Task RunAsync(string folder, string source, Action<bool, string> assert)
    {
        string photo = Path.Combine(folder, "publication.jpg");
        File.Copy(source, photo);
        var stamp = SourceStamp.Read(photo);
        string file = Path.ChangeExtension(photo, "xmp");
        var cache = new XmpFaceCache();
        var owner = Guid.NewGuid();
        var detection = PhotoFaceDetection.FromInference(photo, stamp, 80, 40, "fixture",
            [new(new(.1f, .2f, .3f, .3f), .8f)]);
        string id = detection.Occurrences.Single().Id;
        XmpIdentity face = new("A", id, Guid.NewGuid(), Guid.NewGuid());
        XmpIdentity global = new("A", null, Guid.NewGuid(), Guid.NewGuid());
        /// <summary>Executes one reconciliation with an explicit caller.</summary>
        Task<SidecarWriteResult> Sync(Guid caller, XmpIdentity[] links, bool preview = false) =>
            cache.SyncNamesAsync(caller, photo, stamp, 1, detection, links, true, preview, new(), () => { }, default);
        await Sync(owner, [face, global]);
        var baseline = File.ReadAllText(file);
        await ReferenceTests.RunAsync(photo, owner, detection, face, global, assert);
        File.WriteAllText(file, baseline);
        await CheckFencesAsync(folder, source, assert);
        await CheckSubjectsAsync(photo, owner, detection, face, global, baseline, assert);
        XNamespace mwg = "http://www.metadataworkinggroup.com/schemas/regions/";
        /// <summary>Locates one scalar by its local name in the synthetic resource.</summary>
        static XElement Field(XDocument doc, string key) => doc.Descendants().Single(n => n.Name.LocalName == key);
        /// <summary>Requires byte preservation and no backup on invalid input.</summary>
        async Task Reject(XDocument xml, Guid caller)
        {
            xml.Save(file);
            var original = File.ReadAllBytes(file);
            int backups = Directory.GetFiles(folder, "publication.xmp.*.bak").Length;
            try { await Sync(caller, []); throw new InvalidOperationException("Conflict accepted"); }
            catch (InvalidDataException)
            {
                assert(File.ReadAllBytes(file).SequenceEqual(original) && Directory.GetFiles(folder, "publication.xmp.*.bak").Length == backups,
                    "Rejected publication preserves all bytes and creates no backup");
            }
        }
        await Reject(XDocument.Parse(baseline), Guid.NewGuid());
        await Reject(XDocument.Parse(baseline.Replace("/ns/people/1.0/", "/ns/people/2.0/")), owner);
        Action<JsonObject>[] corrupt =
        [
            j => j["Owner"] = new string('G', 64), j => j.Remove("Names"), j => j["Regions"] = null,
            j => j["Names"]![0] = "", j => j["Regions"]!["bad key"] = "A",
            j => j["Links"]![0]!["Person"] = Guid.Empty, j => j["Links"]![0]!["Name"] = "Other",
            j => j["Extra"] = true, j => j["Owner"] = 42, j => j["Links"] = new JsonArray(),
            j => j["Geometry"] = null
        ];
        foreach (var change in corrupt)
        {
            var xml = XDocument.Parse(baseline);
            var publication = Field(xml, "Publication");
            var data = JsonNode.Parse(publication.Value)!.AsObject();
            change(data);
            publication.Value = data.ToJsonString();
            await Reject(xml, owner);
        }
        foreach (var key in (string[])["Owner", id])
        {
            var xml = XDocument.Parse(baseline);
            var publication = Field(xml, "Publication");
            publication.Value = publication.Value.Replace($"\"{key}\":", $"\"{key}\":\"A\",\"{key}\":");
            await Reject(xml, owner);
        }
        await new XmpSidecarWriter().WriteAsync(photo, new("Titre", "Description", ["a", "b", "c"]), null, default);
        var read = await new XmpSidecarReader().ReadAsync(file, null, default);
        assert(read.Fields["Title"] == "Titre" && read.Warnings.Count > 0, "Invalid ownership is isolated from editorial metadata");
        var empty = PhotoFaceDetection.FromInference(photo, stamp, 80, 40, "fixture", []);
        await cache.SaveAsync(empty, default);
        assert(Field(XDocument.Load(file), "Name").Value == "A" && (await cache.ReadAsync(photo, "fixture", default))?.Faces.Count == 0,
            "An invalid publication cannot grant detection permission to delete names");

        Action<XDocument>[] edits =
        [
            x => Field(x, "Area").Elements().First().Value = "0.91",
            x => Field(x, "Type").Value = "Pet",
            x => Field(x, "Name").Parent!.AddAfterSelf(new XElement(Field(x, "Name").Parent!)),
            x => Field(x, "Detection").Remove(), x => Field(x, "Detection").Value = "<detection/>",
            x => Field(x, "Name").Value = "External"
        ];
        foreach (var change in edits)
        {
            var xml = XDocument.Parse(baseline);
            change(xml);
            await Reject(xml, owner);
        }
        var absent = XDocument.Parse(baseline);
        Field(absent, "Name").Parent!.Remove();
        absent.Save(file);
        assert((await Sync(owner, [])).Changed && !File.ReadAllText(file).Contains("Publication"), "Missing region releases its ledger entry");
        var legacy = XDocument.Parse(baseline);
        var entry = Field(legacy, "Publication");
        var json = JsonNode.Parse(entry.Value)!.AsObject();
        json.Remove("Geometry");
        entry.Value = json.ToJsonString();
        legacy.Save(file);
        assert((await new XmpSidecarReader().ReadAsync(file, null, default)).Fields["NamedRegions"].Contains("sans empreinte"),
            "Legacy declared provenance is distinct from a geometry match");
        assert((await Sync(owner, [])).Changed && !XDocument.Load(file).Descendants(mwg + "Name").Any(),
            "Legacy records use the original detection for geometric verification");
        var extended = XDocument.Parse(baseline);
        Field(extended, "Name").Parent!.Add(new XElement(XNamespace.Get("urn:third") + "Note", "Keep"));
        extended.Save(file);
        await cache.SaveAsync(empty, default);
        await Reject(XDocument.Load(file), Guid.NewGuid());
        assert((await Sync(owner, [global])).Changed && Field(XDocument.Load(file), "Note").Value == "Keep" &&
            Field(XDocument.Load(file), "PersonInImage").Value == "A" && !(await Sync(owner, [global])).Changed,
            "Owner retires only its old label, preserves extensions and a whole-photo homonym, then replays");
        File.WriteAllText(file, baseline);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(photo)));
        bool injected = false;
        try
        {
            await cache.SyncNamesAsync(owner, photo, stamp, 1, detection, [], true, false, new(), () =>
            {
                if (injected) return;
                injected = true;
                var bytes = File.ReadAllBytes(photo);
                bytes[^1] ^= 1;
                File.WriteAllBytes(photo, bytes);
                File.SetLastWriteTimeUtc(photo, new DateTime(stamp.ModifiedTicks, DateTimeKind.Utc));
            }, default, hash);
            throw new InvalidOperationException("Changed digest accepted");
        }
        catch (IOException)
        {
            assert(injected && SourceStamp.Read(photo) == stamp && File.ReadAllText(file) == baseline,
                "Same-stamp replacement during preparation fails the delayed digest check");
        }
        const string external = """<rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"><rdf:Description rdf:about="other" xmlns:t="urn:t" t:note="ok"/></rdf:RDF>""";
        File.WriteAllText(file, external);
        var catalog = CatalogStore.Create(Path.Combine(folder, "unavailable.imc"));
        var indexer = new CatalogIndexer(catalog, catalog.GetOrAddRoot(folder));
        await indexer.RunAsync([photo], default);
        var selection = catalog.CaptureRecognitionScope();
        var notifications = new CapturedProgress<string>();
        int before = Directory.GetFiles(folder, "publication.xmp.*.bak").Length;
        foreach (bool simulate in (bool[])[true, false])
            assert((await catalog.SyncPeopleAsync(selection, new(Simulate: simulate), written: notifications)).Unchanged == 1 &&
                File.ReadAllText(file) == external && notifications.Values.Count == 0 &&
                Directory.GetFiles(folder, "publication.xmp.*.bak").Length == before, "Named-only RDF is a true no-op");
        using var db = RecognitionCatalogTests.Connect(catalog.Path);
        RecognitionCatalogTests.Execute(db, "UPDATE Photograph SET Availability=1");
        var missing = await catalog.SyncPeopleAsync(selection, new());
        assert(missing.Unavailable == 1 && missing.Diagnostics.Single().Contains("Absence déjà indexée"), "Known missing original is reported as unavailable");
        RecognitionCatalogTests.Execute(db, "UPDATE Photograph SET Availability=0,ContentVerificationPending=1");
        var pending = await catalog.SyncPeopleAsync(selection, new());
        assert(pending.Deferred == 1 && pending.Diagnostics.Single().Contains("attente de vérification"), "Unverified content is deferred");
    }
}
