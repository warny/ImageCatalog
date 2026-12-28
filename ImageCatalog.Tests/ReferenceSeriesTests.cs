using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Formats;
using ImageCatalog.Ollama;
using ImageMagick;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;

namespace ImageCatalog.Tests;

/// <summary>Exercises the actual pipeline and Ollama JSON protocol with an isolated HTTP transport.</summary>
internal static class ReferenceSeriesTests
{
    /// <summary>Responds according to phase and rejects disclosure in every request.</summary>
    private sealed class Transport : HttpMessageHandler
    {
        public bool CapturePrompts { get; init; }
        public bool ReturnLiteralName { get; set; }
        public List<string> Prompts { get; } = [];
        public int Initial, Summaries, Revisions, Intermediate, Localized;
        public HashSet<string> RepeatedPeople { get; } = [];
        public Action? DuringInitial, DuringRevision;
        public bool Reject, BadSummary;
        public Action? DuringSummary;
        public int Calls => Initial + Summaries + Revisions;
        public List<string> Observations { get; } = [];

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var message = doc.RootElement.GetProperty("messages")[0];
            string prompt = message.GetProperty("content").GetString()!;
            if (CapturePrompts) Prompts.Add(prompt);
            if (prompt.Contains("PrivateName") || prompt.Contains("urn:") || prompt.Contains("example.org"))
                throw new Exception("Leaked identity in request");
            string content;
            if (prompt.Contains("OBSERVATIONS JSON"))
            {
                Summaries++;
                Observations.Add(prompt);
                DuringSummary?.Invoke();
                using var batch = JsonDocument.Parse(prompt.Split("OBSERVATIONS JSON :")[1].Trim());
                var facts = new List<object>();
                foreach (var item in batch.RootElement.EnumerateArray())
                {
                    if (!item.TryGetProperty("image", out var image))
                    {
                        Intermediate++;
                        if (item.TryGetProperty("facts", out var prior) && prior.GetArrayLength() > 0 && facts.Count == 0)
                            facts.Add(prior[0]);
                        continue;
                    }
                    var people = item.GetProperty("projection").GetProperty("persons");
                    if (people.GetArrayLength() == 0) continue;
                    var person = people.EnumerateArray().OrderByDescending(p => p.GetProperty("faces").GetArrayLength()).First();
                    var faces = person.GetProperty("faces");
                    if (faces.GetArrayLength() > 0) RepeatedPeople.Add(person.GetProperty("id").GetString()!);
                    facts.Add(new { image, person = person.GetProperty("id"),
                        face = faces.GetArrayLength() == 0 ? null : faces[0].GetString(),
                        observation = "indice-" + image.GetString()![4..] + " incertain" });
                }
                content = JsonSerializer.Serialize(new { context = BadSummary ? "IC_P999" : "En extérieur.", facts });
            }
            else
            {
                bool revision = message.GetProperty("images").ValueKind != JsonValueKind.Array;
                string description = "Un parc";
                string? previousTitle = null;
                if (revision)
                {
                    Revisions++;
                    DuringRevision?.Invoke();
                    using var data = JsonDocument.Parse(prompt.Split("Données : ")[1]);
                    previousTitle = data.RootElement.GetProperty("local").GetProperty("Title").GetString();
                    using var context = JsonDocument.Parse(data.RootElement.GetProperty("context").GetString()!);
                    if (context.RootElement.TryGetProperty("facts", out var facts))
                    {
                        if (facts.GetArrayLength() != 1) throw new Exception("Foreign fact");
                        var fact = facts[0];
                        var projection = prompt.Split("Projection autorisée : ")[1].Split("Données : ")[0];
                        if (!projection.Contains(fact.GetProperty("person").GetString()!)) throw new Exception("Foreign person");
                        if (fact.GetProperty("face").GetString() is string face)
                        {
                            if (!projection.Contains(face) || !face.StartsWith(fact.GetProperty("image").GetString()!))
                                throw new Exception("Foreign occurrence");
                            Localized++;
                        }
                        description = fact.GetProperty("observation").GetString()!;
                    }
                }
                else { Initial++; DuringInitial?.Invoke(); }
                string alias = revision && Reject ? "IC_P999" : prompt.Contains("\"id\":\"IC_P1\"") ? "IC_P1" :
                    prompt.Contains("\"id\":\"IC_P2\"") ? "IC_P2" : "";
                string title = alias == "" ? "Paysage" : $"[{alias}] marche";
                if (!Reject && previousTitle != null) title = previousTitle;
                if (ReturnLiteralName && alias != "" && !Reject) title = "[PrivateName] marche";
                content = JsonSerializer.Serialize(new { title, description, keywords = (string[])["parc", "jour", "arbre"] });
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { done = true, message = new { content } })) };
        }
    }

    /// <summary>Edits SQLite synchronously at each inference boundary and at the final write notification.</summary>
    private sealed class WriteBoundary(Action edit) : IProgress<AnalysisProgress>
    {
        public void Report(AnalysisProgress update)
        {
            if (update.Phase == AnalysisPhase.Write && update.Completed == 0) edit();
        }
    }

    /// <summary>Exercises the production campaign against real catalog changes and a deterministic HTTP transport.</summary>
    private static async Task CheckRevocationAsync(string root, Action<bool, string> assert)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "revocation")).FullName;
        string image = Path.Combine(folder, "photo.jpg");
        using (var frame = new MagickImage(MagickColors.White, 80, 40)) frame.Write(image);
        var store = CatalogStore.Create(Path.Combine(folder, "people.imc"));
        var index = new CatalogIndexer(store, store.GetOrAddRoot(folder));
        var photo = await index.SynchronizeAsync(image, default);
        var person = store.CreatePerson();
        store.AddPersonName(person, "Sujet", primary: true);
        foreach (var phase in new[] { "prepare", "initial", "summary", "revision", "write" })
        {
            var id = Guid.NewGuid();
            await store.ConfirmAsync(new(id, photo, person, null), default);
            var export = await store.SyncPeopleAsync(store.CaptureRecognitionScope(), new(Identifiers: true, PublicIds: true));
            if (export.ExitCode != 0) throw new Exception("Test export failed");
            var before = File.ReadAllBytes(Path.ChangeExtension(image, "xmp"));
            void Revoke() => store.Dissociate(id);
            if (phase == "prepare") Revoke();
            var handler = new Transport
            {
                DuringInitial = phase == "initial" ? Revoke : null,
                DuringSummary = phase == "summary" ? Revoke : null,
                DuringRevision = phase == "revision" ? Revoke : null
            };
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            try
            {
                await ReferenceRunner.RunAsync(folder, [image], new OllamaClient(http, "test"), "test", http.BaseAddress,
                    16384, "stem", Path.Combine(folder, phase + ".json"), new(1, 1, 1), false, phase == "prepare",
                    default, checkProjection: index.CheckSemanticProjection, progress: phase == "write" ? new WriteBoundary(Revoke) : null);
                throw new Exception("Obsolete campaign accepted");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("Synchroniser"))
            {
                assert(before.SequenceEqual(File.ReadAllBytes(Path.ChangeExtension(image, "xmp"))) &&
                    handler.Calls == (phase switch { "prepare" => 0, "initial" => 1, "summary" => 2, _ => 3 }),
                    "Catalog revocation stops publication at " + phase);
            }
        }
    }

    /// <summary>Upgrades a legacy named MWG region before the first request and leaves a conforming replay unchanged.</summary>
    private static async Task CheckAutomaticPreparationAsync(string root, Action<bool, string> assert)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "legacy-people")).FullName;
        string image = Path.Combine(folder, "photo.jpg");
        using (var frame = new MagickImage(MagickColors.White, 80, 40)) frame.Write(image);
        var store = CatalogStore.Create(Path.Combine(folder, "people.imc"));
        var index = new CatalogIndexer(store, store.GetOrAddRoot(folder));
        var photo = await index.SynchronizeAsync(image, default);
        var face = store.ImportDetection(photo, PhotoFaceDetection.FromInference(image, SourceStamp.Read(image),
            80, 40, "fixture", [new(new(.1f, .1f, .2f, .2f), .9f)])).Single();
        var person = store.CreatePerson();
        store.AddPersonName(person, "PrivateName", primary: true);
        await store.ConfirmAsync(new(Guid.NewGuid(), photo, person, face.FaceOccurrenceId.ToString("N")), default);
        var report = await store.SyncPeopleAsync(store.CaptureRecognitionScope(), new());
        string sidecar = Path.ChangeExtension(image, "xmp");
        assert(report.Created == 1 && !File.ReadAllText(sidecar).Contains("PublicV2"), "Fixture contains only the historical named region");
        var handler = new Transport();
        handler.DuringInitial = () => assert(File.ReadAllText(sidecar).Contains("PublicV2"), "Publish persistent identity before HTTP");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new OllamaClient(http, "test");
        async Task Run(bool simulate) => await ReferenceRunner.RunAsync(folder, [image], client, "test", http.BaseAddress,
            16384, "stem", Path.Combine(folder, "state.json"), new(1, 1, 1), false, simulate, default,
            checkProjection: index.CheckSemanticProjection, prepareProjection: index.PrepareSemanticProjectionAsync);
        var original = File.ReadAllBytes(sidecar);
        try { await Run(true); throw new Exception("Unexpected simulated publication"); }
        catch (InvalidDataException) { assert(handler.Calls == 0 && original.SequenceEqual(File.ReadAllBytes(sidecar)), "Simulation leaves the original companion intact"); }
        await Run(false);
        var published = File.ReadAllBytes(sidecar);
        assert(handler.Calls == 3 && handler.Localized == 1, "Use repaired occurrence through revision");
        await Run(false);
        assert(handler.Calls == 3 && published.SequenceEqual(File.ReadAllBytes(sidecar)), "Conforming replay requires no publication or inference");
    }

    /// <summary>Builds repeated localized identities and homonyms without personal photos.</summary>
    private static async Task PopulateAsync(string[] files)
    {
        Guid shared = Guid.NewGuid(), owner = Guid.NewGuid();
        foreach (var image in files.Take(3))
        {
            var stamp = SourceStamp.Read(image);
            var detection = PhotoFaceDetection.FromInference(image, stamp, 800, 400, "synthetic",
                [new(new(0, 0, .1f, .2f), .9f), new(new(.75f, .75f, .25f, .25f), .95f)]);
            var identities = detection.Occurrences.Select(o => new XmpIdentity("PrivateName", o.Id, shared, Guid.NewGuid())).ToList();
            identities.Add(new("PrivateName", null, Guid.NewGuid(), Guid.NewGuid()));
            await new XmpFaceCache().SyncNamesAsync(owner, image, stamp, 1, detection, identities.ToArray(),
                false, false, new(), () => { }, default, publicIds: true);
        }
    }

    /// <summary>Measures local phases with synthetic JPEGs, real files and simulated HTTP responses.</summary>
    internal static async Task MeasureAsync(int count)
    {
        if (count is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(count));
        string root = Directory.CreateTempSubdirectory("reference-benchmark-").FullName;
        try
        {
            using var frame = new MagickImage(MagickColors.White, 800, 400);
            var files = Enumerable.Range(1, count).Select(i => Path.Combine(root, $"{i:D4}.jpg")).ToArray();
            foreach (var file in files) frame.Write(file);
            if (count == 10) await PopulateAsync(files);
            var handler = new Transport();
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var model = new OllamaClient(http, "synthetic");
            foreach (var phase in new[] { "initial", "replay" })
            {
                var report = new ReferenceReport();
                int before = handler.Calls;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                await ReferenceRunner.RunAsync(root, files, model, "synthetic", http.BaseAddress, 16384, "stem",
                    "state.json", new(1, 1, 2), false, false, default, report: report);
                Console.WriteLine(JsonSerializer.Serialize(new { count, phase, ms = clock.ElapsedMilliseconds,
                    calls = handler.Calls - before, xmpBytes = files.Sum(f => new FileInfo(Path.ChangeExtension(f, "xmp")).Length), report }, new JsonSerializerOptions { IncludeFields = true }));
            }
            var cache = new XmpFaceCache();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            foreach (var file in files)
                if ((await cache.ProcessReferencesAsync(file, null, "", "", default)).Changed)
                    throw new Exception("Offline replay unexpectedly rewrote a companion.");
            Console.WriteLine(JsonSerializer.Serialize(new { count, phase = "resolve", ms = timer.ElapsedMilliseconds }));
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>Proves single-flight extraction, stamp invalidation and refusal of a torn header read.</summary>
    private static async Task CheckStampedHeadersAsync(string root, Action<bool, string> assert)
    {
        var file = Path.Combine(root, "stamp.jpg");
        using var frame = new MagickImage(MagickColors.White, 220, 110);
        frame.Write(file);
        int reads = 0;
        bool disrupt = false;
        /// <summary>Changes the observable stamp after extraction and before publication when requested.</summary>
        ImageCatalog.Formats.Metadata.OriginalMetadata Read(string path)
        {
            Interlocked.Increment(ref reads);
            var result = ImageCatalog.Formats.Metadata.OriginalMetadata.Read(path);
            if (disrupt) File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
            return result;
        }
        var reader = new XmpFaceCache { Options = new(), ReadHeader = Read };
        var first = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => reader.CaptureAsync(file, "test", default))));
        assert(reads == 1 && first.All(i => i.Stamp == first[0].Stamp), "Shared stamped header across concurrent observations");
        File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddMinutes(1));
        disrupt = true;
        try { await reader.CaptureAsync(file, "test", default); throw new Exception("Torn observation accepted"); }
        catch (IOException) { assert(reads == 2, "Changed header refused"); }
        disrupt = false;
        var last = await reader.CaptureAsync(file, "test", default);
        assert(reads == 3 && last.Stamp != first[0].Stamp, "New stamp gets a new header");
        var disabled = new XmpFaceCache { Options = new(Technical: ImageCatalog.Formats.Metadata.RestoreMode.Preserve,
            Exif: false, Iptc: false, Embedded: false), ReadHeader = Read };
        await disabled.CaptureAsync(file, "test", default);
        assert(reads == 3, "All original documentary sources disabled");
        assert(ImageCatalog.Formats.Metadata.XmpMerge.TermKey(" ÉTÉ ") == ImageCatalog.Formats.Metadata.XmpMerge.TermKey("e\u0301te\u0301") &&
            ImageCatalog.Formats.Metadata.XmpMerge.TermKey("Été") != ImageCatalog.Formats.Metadata.XmpMerge.TermKey("Ete"),
            "NFC case and whitespace normalization preserves accents");
    }

    /// <summary>Exercises delayed recovery, origin isolation and overlapping contributions through actual HTTP bodies.</summary>
    private static async Task CheckRecoveryPoliciesAsync(string root, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "origin-policy")).FullName;
        var image = Path.Combine(folder, "test.jpg");
        var path = Path.ChangeExtension(image, "xmp");
        XNamespace dc = "http://purl.org/dc/elements/1.1/", rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        using var frame = new MagickImage(MagickColors.White, 400, 200);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Model, "EXIF_ONLY_SENTINEL");
        frame.SetProfile(exif);
        var iptc = new IptcProfile();
        iptc.SetValue(IptcTag.City, "IPTC_ONLY_SENTINEL");
        iptc.SetValue(IptcTag.Keyword, "parc");
        frame.SetProfile(iptc);
        frame.SetProfile(new XmpProfile(XDocument.Parse("""
            <r:RDF xmlns:r="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:d="http://purl.org/dc/elements/1.1/">
              <r:Description r:about="">
                <d:title><r:Alt><r:li xml:lang="x-default">EMBEDDED_XMP_ONLY_SENTINEL</r:li></r:Alt></d:title>
                <d:description><r:Alt><r:li xml:lang="x-default">Lac</r:li></r:Alt></d:description>
                <d:subject><r:Bag><r:li>parc</r:li></r:Bag></d:subject>
              </r:Description>
            </r:RDF>
            """)));
        frame.Write(image);
        var transport = new Transport { CapturePrompts = true };
        using var connection = new HttpClient(transport) { BaseAddress = new Uri("http://localhost/") };
        var client = new OllamaClient(connection, "test");
        var keep = new EnrichmentOptions(EditorialMode.Preserve, EditorialMode.Preserve, EditorialMode.Preserve,
            ImageCatalog.Formats.Metadata.RestoreMode.Preserve, Exif: false, Iptc: false, Embedded: false);
        var headers = ImageCatalog.Formats.Metadata.OriginalMetadata.Read(image);
        assert(headers.Allowed(dc + "subject", "parc", [], keep with { Embedded = true }, true) &&
            headers.Allowed(dc + "subject", "parc", [], keep with { Iptc = true }, true) &&
            !headers.Allowed(dc + "subject", "parc", [], keep, true), "Shared keyword accepts either actual provider");
        /// <summary>Executes a reference campaign with a frozen configuration.</summary>
        Task<RunCompletion> Run(EnrichmentOptions options) => ReferenceRunner.RunAsync(folder, [image], client,
            "test", connection.BaseAddress, 16384, "stem", Path.Combine(folder, "state.json"), new(1, 1, 1),
            false, false, default, enrichment: options);
        await Run(keep);
        assert(transport.Prompts.Count == 3 && transport.Prompts.All(p =>
            p.Contains("Décris la scène visible") && p.Contains("Ne le récite pas") &&
            p.Contains("la date et l’heure de prise de vue") && p.Contains("modèle de l’appareil") && p.Contains("réglages EXIF")),
            "Analysis, summary and revision use documentary clues without reciting capture metadata");
        var cache = new XmpFaceCache();
        assert(!XDocument.Load(path).Descendants(dc + "title").Any(), "Preserve without recovery leaves title absent");
        int calls = transport.Calls;
        await cache.RestoreAsync(image, ImageCatalog.Formats.Metadata.RestoreMode.Complete, false, default);
        var doc = XDocument.Load(path);
        assert(doc.Descendants(dc + "title").Single().Value == "EMBEDDED_XMP_ONLY_SENTINEL" &&
            doc.Descendants(dc + "description").Single().Value == "Lac" &&
            doc.Descendants(dc + "subject").Single().Value == "parc" &&
            await cache.InspectReferencesAsync(image, default) == ReferenceStatus.Current, "Late recovery reseals unmanaged fields");
        var restored = File.ReadAllBytes(path);
        await Run(keep);
        assert(calls == transport.Calls && restored.SequenceEqual(File.ReadAllBytes(path)), "Recovery remains reusable with undisclosed sources");
        doc.Descendants(dc + "subject").Single().Element(rdf + "Bag")!.Add(new XElement(rdf + "li", "EXTERNAL_SIDECAR_SENTINEL"));
        doc.Save(path);
        await Run(keep with { Technical = ImageCatalog.Formats.Metadata.RestoreMode.Complete });
        assert(transport.Prompts.All(s => !s.Contains("_ONLY_SENTINEL")) &&
            transport.Prompts.TakeLast(3).All(s => s.Contains("EXTERNAL_SIDECAR_SENTINEL")), "Recovered values never bypass disabled origins");
        foreach (var (policy, sentinel) in new[]
        {
            (keep with { Exif = true }, "EXIF_ONLY_SENTINEL"),
            (keep with { Iptc = true }, "IPTC_ONLY_SENTINEL"),
            (keep with { Embedded = true }, "EMBEDDED_XMP_ONLY_SENTINEL")
        })
        {
            transport.Prompts.Clear();
            await Run(policy);
            assert(transport.Prompts.Count == 3 && transport.Prompts.All(s => s.Contains(sentinel) &&
                !s.Replace(sentinel, "").Contains("_ONLY_SENTINEL")), "Independent source gate " + sentinel);
        }
        var merge = keep with { Keywords = EditorialMode.Merge, Iptc = true, Location = false };
        transport.Prompts.Clear();
        await Run(merge);
        assert(transport.Prompts.All(s => !s.Contains("IPTC_ONLY_SENTINEL")), "Location overrides IPTC");
        doc = XDocument.Load(path);
        var registry = JsonDocument.Parse(doc.Descendants().Single(n => n.Name.LocalName == "Analysis").Value);
        var source = registry.RootElement.GetProperty("Source");
        assert(source.GetProperty("Generated").ToString().Contains("parc") &&
            !source.GetProperty("Introduced").ToString().Contains("parc"), "Original and AI contribution do not imply ownership");
        doc.Descendants(dc + "subject").Single().Descendants(rdf + "li").Single(n => n.Value == "jour").Remove();
        doc.Save(path);
        await Run(merge);
        assert(!XDocument.Load(path).Descendants(dc + "subject").Single().Value.Contains("jour"), "Removed AI-only contribution remains absent");
    }

    /// <summary>Creates synthetic homonyms, an empty projection and a new companion.</summary>
    internal static async Task RunAsync(string root, Action<bool, string> assert)
    {
        await CheckAutomaticPreparationAsync(root, assert);
        await CheckRevocationAsync(root, assert);
        await CheckStampedHeadersAsync(root, assert);
        await CheckRecoveryPoliciesAsync(root, assert);
        string uri = "https://example.org/a";
        var refs = new PersonReferences(512, 256, [new(uri, "D’Angelo « Zoé » & <莉>")],
            [new("urn:example:1", uri, new(0, 0, .001f, .001f)), new("urn:example:2", uri, new(.75f, .75f, .25f, .25f))],
            new Dictionary<string, string> { [uri] = "IC_P2" }, "IC_I3");
        const string ptr = "<ptr type=\"face\" target=\"#IC_I3IC_F1\"/>";
        assert(refs.Resolve(refs.Persist($"  {ptr} et {ptr.Replace("IC_F1", "IC_F2")}  ")) ==
            "  D’Angelo « Zoé » & <莉> et D’Angelo « Zoé » & <莉>  ", "Typed pointers preserve spaces, homonyms and Unicode");
        foreach (var bad in new[] { ptr.Replace("IC_I3", "IC_I2"), ptr.Replace("face", "person"), ptr.Replace("#IC_I3IC_F1", "urn:example:1"),
            "<ptr type=\"person\" target=\"#IC_P1\"/>", "Voir IC_P2", "IC_I3IC_F1", uri, "\u0001", "  ", "<!DOCTYPE a>", "&lt;ptr/&gt;" })
        {
            try { refs.Persist(bad); throw new Exception("Reference escaped scope"); }
            catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException) { assert(true, "Rejected foreign or malformed reference"); }
        }
        foreach (var ordinary in new[] { "Nikon F3", "Formule F1", "Appartement F4", "Parking P2", "Intel i7", "https://example.net/site" })
            assert(refs.Resolve(refs.Persist(ordinary)) == ordinary, "Ordinary text " + ordinary);
        foreach (var bad in new[] { "Été ic_p42", "名IC_I7IC_F1", "IC_f3!" })
        {
            try { refs.Persist(bad); throw new Exception("Bare reserved alias"); }
            catch (InvalidDataException) { assert(true, "Reserved alias rejected"); }
        }
        foreach (float invalid in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity, -.01f, 0, .251f })
        {
            try { _ = new FaceRectangle(.75f, 0, invalid, 1); throw new Exception("Invalid region"); }
            catch (ArgumentOutOfRangeException) { assert(true, "Rectangle invariant"); }
        }
        var full = new FaceRectangle(0, 0, 1, 1);
        assert(JsonSerializer.Deserialize<FaceRectangle>(JsonSerializer.Serialize(full)) == full, "Full-frame rectangle roundtrip");
        foreach (var rect in new (float X, float Y, float H)[] { (-1, 0, 1), (0, -1, 1), (0, 0, 0),
            (0, 0, -1), (0, .5f, MathF.BitIncrement(.5f)), (float.NaN, 0, 1), (0, float.PositiveInfinity, 1) })
        {
            try { _ = new FaceRectangle(rect.X, rect.Y, .1f, rect.H); throw new Exception("Invalid border"); }
            catch (ArgumentOutOfRangeException) { assert(true, "Invalid coordinates or height rejected"); }
        }
        var batch = JsonSerializer.Serialize(new { image = "IC_I3", projection = JsonSerializer.Deserialize<JsonElement>(refs.Json) });
        string summary = """{"context":"Parc","facts":[{"image":"IC_I3","person":"IC_P2","face":"IC_I3IC_F1","observation":"Près du lac"}]}""";
        var reduced = ReferenceSummary.Validate(summary, [batch], false);
        const string mixedSummary = """{"context":"Parc","uncertain":"Autres que [IC_P2]","facts":[{"image":"IC_I3","person":"[IC_P2]","face":"[IC_I3IC_F1]","observation":"[IC_P2] marche."},{"image":"IC_I3","observation":"Un sentier."}]}""";
        var localFacts = ReferenceSummary.Validate(mixedSummary, [batch], false);
        assert(!localFacts.Contains("uncertain") && localFacts.Contains("[IC_P2] marche.") && localFacts.Contains("Un sentier.") &&
            ReferenceSummary.Validate(localFacts, [localFacts], false) == localFacts, "Mixed anonymous and identified facts survive scoped reduction");
        foreach (var invalid in new[] { mixedSummary.Replace("[IC_P2] marche", "[IC_P9] marche"),
            mixedSummary.Replace("Un sentier.", "[IC_P2] marche."), mixedSummary.Replace("Autres que [IC_P2]", "[IC_P9]") })
        {
            try { ReferenceSummary.Validate(invalid, [batch], false); throw new Exception("Foreign reference accepted"); }
            catch (InvalidDataException) { assert(true, "References remain scoped to the fact or batch"); }
        }
        var listed = ReferenceSummary.Validate("""{"context":"Randonnée","places":["lac","sommet"],"objects":[]}""", [], true);
        assert(listed == ReferenceSummary.Validate("""{"context":"Randonnée","places":"lac, sommet"}""", [], true),
            "List-valued summary descriptors preserve order and use the canonical checkpoint form");
        foreach (var invalidTerms in new[] { "[42]", "[[\"lac\"]]", "[\"IC_P1\"]" })
        {
            try { ReferenceSummary.Validate($$"""{"context":"Parc","places":{{invalidTerms}}}""", [], true); throw new Exception("Invalid descriptor accepted"); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { assert(true, "Malformed or identifying descriptor rejected"); }
        }
        var bracketed = summary.Replace("\"IC_P2\"", "\"[IC_P2]\"").Replace("\"IC_I3IC_F1\"", "\"[IC_I3IC_F1]\"");
        assert(ReferenceSummary.Validate(bracketed, [batch], false) == reduced, "Bracketed structured references retain the exact batch scope");
        assert(!ReferenceSummary.Validate(summary, [reduced], true).Contains("IC_I3IC_F1"), "Scoped facts do not escape into common context");
        foreach (var invalid in new[] { summary.Replace("IC_I3IC_F1", "IC_I3IC_F2"), summary.Replace("IC_P2", "IC_P1"), summary.Replace("IC_I3", "IC_I4") })
        {
            try { ReferenceSummary.Validate(invalid, [reduced], false); throw new Exception("Invalid fact accepted"); }
            catch (InvalidDataException) { assert(true, "Hierarchy cannot expand the previous batch's authority"); }
        }
        string folder = Directory.CreateDirectory(Path.Combine(root, "reference-series")).FullName;
        string[] files = Enumerable.Range(1, 4).Select(i => Path.Combine(folder, $"{i}.jpg")).ToArray();
        using var frame = new MagickImage(MagickColors.White, 240, 120);
        foreach (var file in files) frame.Write(file);
        /// <summary>Creates an unlocalized external identity with a stable opaque URI.</summary>
        static string Detail(string id, string name) => $$"""
            <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:p="http://iptc.org/std/Iptc4xmpExt/2008-02-29/">
              <rdf:Description rdf:about=""><p:PersonInImageWDetails><rdf:Bag><rdf:li rdf:parseType="Resource">
                <p:PersonName><rdf:Alt><rdf:li xml:lang="x-default">{{name}}</rdf:li></rdf:Alt></p:PersonName>
                <p:PersonId><rdf:Bag><rdf:li>https://example.org/{{id}}</rdf:li></rdf:Bag></p:PersonId>
              </rdf:li></rdf:Bag></p:PersonInImageWDetails></rdf:Description>
            </rdf:RDF>
            """;
        // Exercise embedded-only evidence before any companion exists.
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, "embedded-only")).FullName;
            string image = Path.Combine(directory, "lac.jpg"), companion = Path.ChangeExtension(image, "xmp");
            var embedded = XDocument.Parse(Detail("lake", "PrivateName"));
            XNamespace d = "http://purl.org/dc/elements/1.1/", r = "http://www.w3.org/1999/02/22-rdf-syntax-ns#",
                e = "http://ns.adobe.com/exif/1.0/", q = "urn:fixture";
            var subject = embedded.Descendants(r + "Description").Single();
            subject.Add(new XElement(d + "title", new XElement(r + "Alt",
                new XElement(r + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), "Tournette"))),
                new XElement(d + "subject", new XElement(r + "Bag",
                    new XElement(r + "li", new XAttribute(q + "tag", "keep"), "parc"))),
                new XElement(e + "GPSLatitude", "45,30N"), new XElement(e + "GPSLongitude", "6,15E"));
            using var source = new MagickImage(MagickColors.White, 240, 120);
            source.SetProfile(new XmpProfile(embedded));
            var iptc = new IptcProfile();
            iptc.SetValue(IptcTag.Keyword, "Annecy");
            source.SetProfile(iptc);
            source.Write(image);
            var transport = new Transport();
            using var connection = new HttpClient(transport) { BaseAddress = new Uri("http://localhost/") };
            var model = new OllamaClient(connection, "test");
            var keep = new EnrichmentOptions(Title: EditorialMode.Preserve, Keywords: EditorialMode.Preserve);
            /// <summary>Exercises the shared production publisher without a preliminary restoration.</summary>
            Task<RunCompletion> Analyze(EnrichmentOptions policy) => ReferenceRunner.RunAsync(directory, [image], model,
                "test", connection.BaseAddress, 16384, "stem", Path.Combine(directory, "state.json"), new(1, 1, 1),
                false, false, default, enrichment: policy);
            await Analyze(keep);
            var published = XDocument.Load(companion);
            assert(published.Descendants(d + "title").Single().Value == "Tournette" &&
                published.Descendants(d + "subject").Single().Descendants(r + "li").Any(i => i.Value == "Annecy") &&
                published.Descendants().Attributes(q + "tag").Single().Value == "keep", "Recover qualified XMP and IPTC under Preserve");
            assert(transport.Observations.Any(o => o.Contains("Tournette") && o.Contains("IC_P1")), "Documentary leaf and embedded identity");
            var first = File.ReadAllBytes(companion);
            int beforeReplay = transport.Calls;
            await Analyze(keep);
            assert(transport.Calls == beforeReplay && first.SequenceEqual(File.ReadAllBytes(companion)), "Embedded-only stable replay");
            var reader = new XmpFaceCache();
            published.Descendants(e + "GPSLongitude").Single().Remove();
            published.Descendants(e + "GPSLatitude").Single().Value = "45.5";
            published.Save(companion);
            await reader.RestoreAsync(image, ImageCatalog.Formats.Metadata.RestoreMode.Complete, false, default);
            assert(XDocument.Load(companion).Descendants(e + "GPSLongitude").Any(), "Equivalent GPS axis fills missing longitude");
            published.Descendants(e + "GPSLatitude").Single().Value = "46";
            published.Save(companion);
            var result = await reader.RestoreAsync(image, ImageCatalog.Formats.Metadata.RestoreMode.Complete, false, default);
            assert(!XDocument.Load(companion).Descendants(e + "GPSLongitude").Any() &&
                result.Details.Any(line => line.Contains("Conflit GPS")), "GPS conflict preserves manual position");
            published.Descendants(d + "subject").Single().Element(r + "Bag")!.Add(new XElement(r + "li", "manuel"));
            published.Save(companion);
            assert((await reader.InspectSeriesAsync([image], default)).Single().Documentary == "Unchecked" &&
                (await reader.InspectSeriesAsync([image], default, true)).Single().Documentary == "Stale", "Documentary freshness is explicit");
            published.Descendants(d + "title").Single().Descendants(r + "li").Single().Value = "Tournette corrigée";
            published.Save(companion);
            assert(await reader.InspectReferencesAsync(image, default) == ReferenceStatus.Conflict, "Manual correction protected offline");
            await Analyze(keep with { AdoptEdits = true });
            assert(XDocument.Load(companion).Descendants(d + "title").Single().Value == "Tournette corrigée" &&
                await reader.InspectReferencesAsync(image, default) == ReferenceStatus.Current, "Explicit adoption retains corrected title");
        }
        var sidecars = files.Select(p => Path.ChangeExtension(p, "xmp")).ToArray();
        for (int i = 0; i < 3; i++) File.WriteAllText(sidecars[i], Detail(i == 2 ? "b" : "a", "PrivateName"));
        string path = Path.Combine(folder, "state.json");
        var handler = new Transport { ReturnLiteralName = true };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new OllamaClient(http, "test");
        /// <summary>Invokes both client entry points' shared implementation.</summary>
        Task<RunCompletion> Run(bool force = false, bool dry = false, string[]? scope = null, string instruction = "",
            Func<string, CancellationToken, Task>? published = null) =>
            ReferenceRunner.RunAsync(folder, scope ?? files, client, "test", http.BaseAddress, 16384, "stem", path,
                new(1, 1, 1, 2000, instruction), force, dry, default, published: published);
        var cache = new XmpFaceCache();
        assert(await cache.InspectReferencesAsync(files[3], default) == ReferenceStatus.Missing, "Absent companion");
        handler.BadSummary = true;
        try { await Run(); throw new Exception("Bad summary accepted"); }
        catch (InvalidDataException) { }
        assert(handler.Initial == 4 && !File.Exists(sidecars[3]) && !File.ReadAllText(path).Contains("IC_P999"), "Invalid summary not persisted");
        handler.BadSummary = false;
        handler.Reject = true;
        try { await Run(); throw new Exception("Invalid revision accepted"); }
        catch (InvalidDataException) { }
        assert(handler.Initial == 4 && handler.Revisions == 3 && !File.Exists(sidecars[3]), "Resume initial observations without replay");
        handler.Reject = false;
        await Run(dry: true);
        int calls = handler.Calls;
        assert(File.Exists(path) && !File.Exists(sidecars[3]), "Simulation retains only checkpoint");
        await Run();
        assert(handler.Calls == calls && File.Exists(sidecars[3]) && !File.Exists(path), "Resume simulation and finalize");
        assert(handler.Observations.Any(o => o.Contains("IC_P2")), "Distinct homonyms in series");
        /// <summary>Compares real persisted evidence using the production configuration key.</summary>
        async Task<bool> Matches(string model, string instruction, ConfigurationCheck expected)
        {
            var key = ReferenceRunner.ObservationConfiguration(client, model, http.BaseAddress, 16384, new(1, 1, 1, 2000, instruction));
            return (await cache.InspectSeriesAsync(files, default, configuration: key)).All(r => r.Configuration == expected);
        }
        assert(await Matches("test", "", ConfigurationCheck.Compatible) &&
            await Matches("other", "", ConfigurationCheck.Changed) && await Matches("test", "new", ConfigurationCheck.Changed)
            && handler.Calls == calls, "Configuration checks never infer or invalidate the published campaign");
        var before = File.ReadAllBytes(sidecars[0]);
        await Run(scope: files.Reverse().ToArray());
        assert(handler.Calls == calls && before.SequenceEqual(File.ReadAllBytes(sidecars[0])), "Durable series replay");
        var xml = XDocument.Load(sidecars[0]);
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        xml.Descendants().Single(e => e.Name.LocalName == "PersonName").Descendants().Last().Value = "PrivateName2";
        xml.Save(sidecars[0]);
        assert(await cache.InspectReferencesAsync(files[0], default) == ReferenceStatus.Rename, "Offline freshness");
        await Run();
        assert(handler.Calls == calls && XDocument.Load(sidecars[0]).Descendants(dc + "title").Single().Value.Contains("PrivateName2"),
            "Name-only update without model");
        handler.ReturnLiteralName = false;
        xml = XDocument.Load(sidecars[0]);
        var bag = xml.Descendants(dc + "subject").Single().Elements().Single();
        bag.Add(new XElement(bag.Name.Namespace + "li", "manuel"));
        xml.Save(sidecars[0]);
        int previousAnalyses = handler.Initial;
        await Run();
        assert(handler.Initial == previousAnalyses + 1, "Manual keyword invalidates only its source observation");
        calls = handler.Calls;
        int initial = handler.Initial;
        await Run(scope: files[..2]);
        var freshness = await cache.InspectSeriesAsync(files, default);
        assert(freshness.Any(r => r.SelectionChanged && !r.CollectiveStale && !r.RevisionStale), "New scope does not invalidate historical revisions");
        assert(handler.Initial == initial && handler.Calls > calls, "Scope changes only collective work");
        await Run(force: true);
        assert(handler.Initial == initial + 4 && File.ReadAllText(sidecars[0]).Contains("manuel"), "Forced inference preserves external keywords");
        try { await new XmpSidecarWriter().WriteAsync(files[0], new("A", "B", ["1","2","3"]), null, default); throw new Exception("Mode collision"); }
        catch (InvalidDataException) { assert(true, "Classic write blocked"); }
        var original = File.ReadAllBytes(sidecars[1]);
        handler.DuringSummary = () => File.WriteAllText(sidecars[1], Detail("c", "PrivateName"));
        var untouched = File.ReadAllBytes(sidecars[0]);
        try { await Run(instruction: "change"); throw new Exception("Stale scope published"); }
        catch (IOException) { assert(untouched.SequenceEqual(File.ReadAllBytes(sidecars[0])), "Collective barrier"); }
        File.WriteAllBytes(sidecars[1], original);
        handler.DuringSummary = null;
        try { await Run(instruction: "change", published: (_, _) => throw new IOException("interrupted")); throw new Exception("Expected interruption"); }
        catch (IOException) { }
        calls = handler.Calls;
        await Run(instruction: "change");
        assert(handler.Calls == calls, "Resume partial publication");
        var mixed = Enumerable.Range(1, 8).Select(i => Path.Combine(folder, $"mixed{i}.jpg")).ToArray();
        using var large = new MagickImage(MagickColors.White, 800, 400);
        foreach (var file in mixed) large.Write(file);
        await PopulateAsync(mixed);
        int reductions = handler.Intermediate;
        await Run(scope: mixed);
        assert(handler.Intermediate > reductions && handler.Localized == 3 && handler.RepeatedPeople.Count == 1, "Hierarchical localized facts survive reduction");
        assert(XDocument.Load(Path.ChangeExtension(mixed[1], "xmp")).Descendants(dc + "description").Single().Value == "indice-2 incertain",
            "Local fact used by revision");
        calls = handler.Calls;
        await Run(scope: mixed);
        assert(handler.Calls == calls, "Local evidence replay from XMP");
        var incomplete = Path.ChangeExtension(mixed[^1], "xmp");
        var oldBytes = File.ReadAllBytes(incomplete);
        File.Delete(incomplete);
        var partial = await cache.InspectSeriesAsync(mixed, default);
        assert(partial[0].History == "Incomplete" && partial[^1].Status == ReferenceStatus.Missing, "Missing historical result");
        File.WriteAllBytes(incomplete, oldBytes);
        foreach (var stage in new[] { "initial", "revision", "publication", "last" })
        {
            int target = stage == "publication" ? 0 : 1;
            int writes = 0;
            /// <summary>Replaces a projection at a controlled boundary.</summary>
            void Mutate() => File.WriteAllText(sidecars[target], Detail("different", "PrivateName"));
            var saved = File.ReadAllBytes(sidecars[target]);
            handler.DuringInitial = stage == "initial" ? Mutate : null;
            handler.DuringRevision = stage == "revision" ? Mutate : null;
            try
            {
                await Run(instruction: stage, published: (_, _) =>
                {
                    writes++;
                    if (stage == "publication" && writes == 1 || stage == "last" && writes == 4) Mutate();
                    return Task.CompletedTask;
                });
                throw new Exception("Concurrent modification missed");
            }
            catch (IOException)
            {
                assert(File.Exists(path) && writes == (stage == "publication" ? 1 : stage == "last" ? 4 : 0), "Stopped at " + stage);
            }
            handler.DuringInitial = handler.DuringRevision = null;
            File.WriteAllBytes(sidecars[target], saved);
            await Run(instruction: stage);
        }
        try
        {
            await Run(instruction: "first campaign", published: async (image, ct) =>
            {
                if (image == files[0])
                    await ReferenceRunner.RunAsync(folder, [image], client, "test", http.BaseAddress, 16384, "stem",
                        Path.Combine(folder, "competitor.json"), new(1, 1, 1, 2000, "different campaign"), false, false, ct);
            });
            throw new Exception("Competing publication accepted");
        }
        catch (IOException ex)
        {
            assert(ex.Message.Contains("partielle") && File.Exists(path), "Competing valid provenance detected");
        }
        await Run(instruction: "first campaign");
        var interrupted = new ReferenceReport();
        var previous = File.ReadAllBytes(sidecars[0]);
        try
        {
            await ReferenceRunner.RunAsync(folder, files, client, "test", http.BaseAddress, 16384, "stem", path,
                new(1, 1, 1, 2000, "reconcile"), false, false, default, report: interrupted,
                reconcile: (file, _, _) =>
                {
                    if (file == files[0]) File.WriteAllText(sidecars[0], Detail("different", "PrivateName"));
                    return Task.CompletedTask;
                });
            throw new Exception("Stale reconciliation went unnoticed");
        }
        catch (IOException)
        {
            assert(interrupted.Partial && interrupted.Obsolete && interrupted.Modified == 1, "Reconciliation race stops publication");
        }
        File.WriteAllBytes(sidecars[0], previous);
        await Run(instruction: "reconcile");
    }
}
