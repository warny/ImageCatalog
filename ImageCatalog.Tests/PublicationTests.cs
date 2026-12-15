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
