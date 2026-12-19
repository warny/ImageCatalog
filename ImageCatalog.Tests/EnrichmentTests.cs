using ImageCatalog.Index;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Ollama;
using ImageMagick;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;

namespace ImageCatalog.Tests;

/// <summary>Exercises the documentary pipeline using synthetic originals and a model-free transport.</summary>
internal static class EnrichmentTests
{
    /// <summary>Rejects missing evidence and leaked identifiers before producing a local pointer.</summary>
    private sealed class HikingModel : HttpMessageHandler
    {
        internal int Calls;
        internal int Extra;
        internal bool Split, Named;

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var message = body.RootElement.GetProperty("messages")[0];
            string prompt = message.GetProperty("content").GetString()!;
            if (prompt.Contains("Marty") != (Named && !prompt.Contains("OBSERVATIONS JSON")) || prompt.Contains("urn:") || prompt.Contains("person.example") || prompt.Contains("PrivateRoot"))
                throw new Exception("Leaked human metadata");
            Calls++;
            string content;
            if (prompt.Contains("OBSERVATIONS JSON"))
            {
                if (!prompt.Contains("Tournette")) throw new Exception("Lost context");
                content = """{"context":"Randonnée sur la Tournette"}""";
            }
            else
            {
                if (!prompt.Contains("20090719") || !prompt.Contains("Tournette") || !prompt.Contains("montagnes") ||
                    !prompt.Contains("lac") || !prompt.Contains("2009-07-19")) throw new Exception("Missing context " + prompt);
                string id = message.GetProperty("images").ValueKind == JsonValueKind.Array ? "IC_F1" : "IC_I1IC_F1";
                if (!prompt.Contains(id)) throw new Exception("Missing occurrence");
                content = JsonSerializer.Serialize(new
                {
                    title = Named ? "Élise Marty marche sur la Tournette" : "Randonnée sur la Tournette",
                    description = $"Portrait de [{id}] pendant une randonnée sur la Tournette.",
                    keywords = new[] { "LAC", "randonnée", "montagnes" }.Concat(Enumerable.Range(1, Extra).Select(i => $"sentier{i:D3}"))
                });
            }
            string prefix = Split ? JsonSerializer.Serialize(new { done = false, message = new { content = content[..8] } }) + "\n" : "";
            if (Split) content = content[8..];
            return new(HttpStatusCode.OK) { Content = new StringContent(prefix + JsonSerializer.Serialize(new { done = true, message = new { content } })) };
        }
    }

    /// <summary>Tests recovery, conservative merging, simulation, enrichment, local rename and policy replay.</summary>
    internal static async Task RunAsync(string root, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "PrivateRoot")).FullName;
        var file = Path.Combine(folder, "20090719 - rando tournette - 001.jpg");
        var path = Path.ChangeExtension(file, "xmp");
        XNamespace dc = "http://purl.org/dc/elements/1.1/", rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#",
            tiff = "http://ns.adobe.com/tiff/1.0/", unknown = "https://example.net/private/";
        using (var frame = new MagickImage(MagickColors.White, 800, 400))
        {
            var profile = new ExifProfile();
            profile.SetValue(ExifTag.Model, "Camera");
            profile.SetValue(ExifTag.DateTimeOriginal, "2009:07:19 12:34:56");
            profile.SetValue(ExifTag.ExposureTime, new Rational(1, 200));
            frame.SetProfile(profile);
            var iptc = new IptcProfile();
            iptc.SetValue(IptcTag.City, "Annecy");
            frame.SetProfile(iptc);
            frame.SetProfile(new XmpProfile(XDocument.Parse("""
                <r:RDF xmlns:r="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:f="https://example.net/private/">
                  <r:Description r:about="" f:Custom="intact"/>
                </r:RDF>
                """)));
            frame.Write(file);
        }
        var original = File.ReadAllBytes(file);
        var cache = new XmpFaceCache();
        foreach (var (w, h, orientation) in new[] { (800, 400, 1), (400, 800, 3), (900, 600, 6), (600, 900, 8) })
        {
            string photo = Path.Combine(root, $"orientation-{orientation}.jpg");
            using var frame = new MagickImage(MagickColors.White, (uint)w, (uint)h);
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)orientation);
            frame.SetProfile(exif);
            frame.Orientation = (Orientation)orientation;
            frame.Write(photo);
            var captured = await cache.CaptureAsync(photo, "geometry", default);
            var png = await cache.PreviewAsync(captured, default);
            var actual = new MagickImageInfo(png.Bytes);
            double ratio = orientation >= 6 ? (double)h / w : (double)w / h;
            assert(actual.Width == png.Width && actual.Height == png.Height &&
                Math.Abs(png.Width - ratio * png.Height) <= 1 && Math.Max(png.Width, png.Height) == 512,
                $"Full oriented field for EXIF {orientation}");
        }
        var preview = await cache.RestoreAsync(file, RestoreMode.Complete, true, default);
        assert(preview.Result.Changed && !File.Exists(path), "Restore preview without creation");
        await cache.RestoreAsync(file, RestoreMode.Complete, false, default);
        var doc = XDocument.Load(path);
        assert(doc.Descendants(unknown + "Custom").Single().Value == "intact", "Embedded unknown property");
        assert(doc.Descendants().Any(n => n.Name.LocalName == "City" && n.Value == "Annecy"), "Embedded IPTC");
        assert(!(await cache.RestoreAsync(file, RestoreMode.Complete, false, default)).Result.Changed, "Recovery is idempotent");
        doc.Descendants(tiff + "Model").Single().Value = "Manual";
        var description = doc.Descendants(rdf + "Description").First();
        description.Add(XElement.Parse("""
            <custom:Record xmlns:custom="urn:custom" xmlns:r="http://www.w3.org/1999/02/22-rdf-syntax-ns#" r:parseType="Resource">
              <custom:Steps><r:Seq><r:li>second</r:li><r:li>first</r:li></r:Seq></custom:Steps>
            </custom:Record>
            """), new XAttribute(XName.Get("Rating", "http://ns.adobe.com/xap/1.0/"), "4"),
            new XAttribute(XName.Get("Exposure2012", "http://ns.adobe.com/camera-raw-settings/1.0/"), "+0.35"));
        description.Add(new XElement(dc + "title", new XElement(rdf + "Alt",
            new XElement(rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), "Tournette avec Élise Marty"),
            new XElement(rdf + "li", new XAttribute(XNamespace.Xml + "lang", "en-US"), "Hike"))),
            new XElement(dc + "description", new XElement(rdf + "Alt",
                new XElement(rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), "lac et montagnes"))),
            new XElement(dc + "subject", new XElement(rdf + "Bag", new XElement(rdf + "li", "lac"))));
        doc.Save(path);
        assert(!(await cache.RestoreAsync(file, RestoreMode.Complete, false, default)).Result.Changed, "Keep manual correction");
        await cache.RestoreAsync(file, RestoreMode.RepairTechnical, false, default, new HashSet<string> { (tiff + "Model").ToString() });
        assert(XDocument.Load(path).Descendants(tiff + "Model").Single().Value == "Camera", "Repair selected camera");
        Guid owner = Guid.NewGuid(), person = Guid.NewGuid(), link = Guid.NewGuid();
        var stamp = SourceStamp.Read(file);
        var detection = PhotoFaceDetection.FromInference(file, stamp, 800, 400, "synthetic",
            [new(new(.1f, .1f, .3f, .4f), .95f)]);
        /// <summary>Uses the shared R6a identity publisher with stable bindings.</summary>
        Task<SidecarWriteResult> Sync(string name) => cache.SyncNamesAsync(owner, file, stamp, 1, detection,
            [new(name, detection.Occurrences.Single().Id, person, link)], false, false, new(), () => { }, default, publicIds: true);
        await Sync("Élise Marty");
        var handler = new HikingModel();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new OllamaClient(http, "test");
        /// <summary>Runs a complete one-photo campaign with the given publication policy.</summary>
        Task<RunCompletion> Run(EnrichmentOptions? policy = null) => ReferenceRunner.RunAsync(folder, [file], client,
            "test", http.BaseAddress, 16384, "stem", Path.Combine(folder, "state.json"), new(1, 1, 1), false, false, default, enrichment: policy);
        var input = File.ReadAllBytes(path);
        await Run();
        string legacyPath = Path.Combine(folder, "classic.json");
        using (var legacy = new StateStore(legacyPath))
        {
            var state = await legacy.LoadAsync("classic", default);
            state.Photos[file] = new(SourceStamp.Read(file), new PhotoText("Ancien texte libre", "Sans référence", ["un", "deux", "trois"], new()));
            await legacy.SaveAsync(state, default);
        }
        var legacyBytes = File.ReadAllBytes(legacyPath);
        var originalPublication = File.ReadAllBytes(path);
        var catalog = CatalogStore.Create(Path.Combine(folder, "keywords.imc"));
        var indexer = new CatalogIndexer(catalog, catalog.GetOrAddRoot(folder));
        foreach (int count in new[] { 8, 9, 15, 30, 50 })
        {
            File.WriteAllBytes(path, input);
            handler.Extra = count - 3;
            var checkpoint = Path.Combine(folder, $"terms{count}.json");
            string last = $"sentier{handler.Extra:D3}";
            bool observed = false, saved = false;
            var report = new ReferenceReport { OnResult = (_, _, _) => { observed = true; throw new IOException("observer"); } };
            await ReferenceRunner.RunAsync(folder, [file], client, "test", http.BaseAddress, 16384, "stem",
                checkpoint, new(1, 1, 1), false, false, default, report: report,
                reconcile: async (_, _, ct) =>
                {
                    saved = File.ReadAllText(checkpoint).Contains(last);
                    await indexer.RunAsync([file], ct);
                });
            assert(saved && observed && report.Modified == 1 && report.Revised == 1 && !File.Exists(checkpoint) &&
                catalog.Search(new(Text: last)).Count == 1 &&
                XDocument.Load(path).Descendants(dc + "subject").Single().Descendants(rdf + "li").Count() == count,
                $"Preserve {count} keywords across checkpoint, revision, publication and indexing despite observer failure");
            int calls = handler.Calls;
            var bytes = File.ReadAllBytes(path);
            var offline = await cache.ProcessReferencesAsync(file, null, "test", "", default);
            assert(!offline.Changed && bytes.SequenceEqual(File.ReadAllBytes(path)), $"Offline read with {count} keywords");
            await ReferenceRunner.RunAsync(folder, [file], client, "test", http.BaseAddress, 16384, "stem",
                checkpoint, new(1, 1, 1), false, false, default);
            assert(handler.Calls == calls && File.ReadAllBytes(path).SequenceEqual(bytes), $"Reuse {count} keywords");
        }
        File.WriteAllBytes(path, input);
        string? active = null;
        int previous = handler.Calls;
        await ReferenceRunner.RunAsync(folder, [file], client, "test", http.BaseAddress, 16384, "stem",
            legacyPath, new(1, 1, 1), false, false, default, opened: value => active = value);
        assert(active != null && active != legacyPath && handler.Calls == previous + 3 &&
            File.ReadAllBytes(legacyPath).SequenceEqual(legacyBytes), "Isolate legacy free text and keep its checkpoint intact");
        handler.Extra = 0;
        File.WriteAllBytes(path, originalPublication);
        var single = XDocument.Load(path);
        var diagnostics = new Conversation();
        File.WriteAllBytes(path, input);
        handler.Split = true;
        handler.Calls = 0;
        await ReferenceRunner.RunAsync(folder, [file], client, "test", http.BaseAddress, 16384, "stem",
            Path.Combine(folder, "split.json"), new(1, 1, 1), false, false, default,
            report: new ReferenceReport { OnResult = diagnostics.RecordResult });
        var publication = diagnostics.Results().Single();
        assert(publication.Path == file && publication.Text.Contains("Élise Marty") && publication.Text.Contains("fusionnés") &&
            publication.Text.Contains("montagnes"), "Diagnostic from final merged XMP after successful guarded publication");
        assert(handler.Calls == 3 && XNode.DeepEquals(single, XDocument.Load(path)), "Split and single responses publish identical XMP");
        doc = XDocument.Load(path);
        assert(doc.Descendants(dc + "description").Single().Value.Trim() == "Portrait d'Élise Marty pendant une randonnée sur la Tournette.", "Resolved elision");
        assert(doc.Descendants(dc + "title").Single().Value.Contains("Hike") && doc.Descendants(unknown + "Custom").Any(),
            "Alternate language and unknown namespace preserved");
        assert(doc.Descendants(XName.Get("Steps", "urn:custom")).Single().Descendants(rdf + "li").Select(i => i.Value)
            .SequenceEqual(["second", "first"]) && doc.Descendants().Attributes().Any(a => a.Value == "+0.35"),
            "Qualified nested sequence and development settings retained");
        assert(doc.Descendants(dc + "subject").Single().Descendants(rdf + "li").Count() == 3, "Case-insensitive union");
        var before = File.ReadAllBytes(path);
        File.WriteAllBytes(path, input);
        var named = new HikingModel { Named = true };
        using var local = new HttpClient(named) { BaseAddress = http.BaseAddress };
        var simulated = new Conversation();
        await ReferenceRunner.RunAsync(folder, [file], new OllamaClient(local, "test", history: simulated, sendNames: true),
            "test", local.BaseAddress!, 16384, "stem", Path.Combine(folder, "named.json"), new(1, 1, 1), false, true, default,
            report: new ReferenceReport { OnResult = simulated.RecordResult },
            enrichment: new(Title: EditorialMode.Preserve, Description: EditorialMode.Preserve));
        var retained = simulated.Results().Single().Text;
        assert(named.Calls == 3 && retained.Contains("Simulation") && retained.Contains("Tournette avec Élise Marty") &&
            retained.Contains("lac et montagnes") && input.SequenceEqual(File.ReadAllBytes(path)),
            "Simulation preserves external title and description while summarizing with aliases only");
        File.WriteAllBytes(path, before);
        await Run();
        assert(handler.Calls == 3 && before.SequenceEqual(File.ReadAllBytes(path)), "No generated context feedback");
        await Run(new(Technical: RestoreMode.Preserve));
        assert(handler.Calls == 3, "Policy-only replay");
        await Run(new(Title: EditorialMode.Preserve));
        assert(handler.Calls == 3 && await cache.InspectReferencesAsync(file, default) == ReferenceStatus.Current,
            "Frozen public title remains valid after a policy transition");
        await Sync("Paul");
        assert(XDocument.Load(path).Descendants(dc + "description").Single().Value.Contains("Portrait de Paul"), "Rename adjusts elision offline");
        await Run(new(Technical: RestoreMode.Preserve));
        assert(handler.Calls == 3, "Compatible rename retains redacted baseline");
        assert(original.SequenceEqual(File.ReadAllBytes(file)), "Original preserved");
        File.WriteAllText(path, "<broken>");
        try { await cache.RestoreAsync(file, RestoreMode.Reconstruct, false, default); throw new Exception("Malformed sidecar overwritten"); }
        catch (System.Xml.XmlException) { assert(File.ReadAllText(path) == "<broken>", "Malformed companion retained"); }
    }
}
