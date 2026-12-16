using ImageCatalog.Core;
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
        public int Initial, Summaries, Revisions;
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
            if (prompt.Contains("PrivateName") || prompt.Contains("urn:") || prompt.Contains("example.org"))
                throw new Exception("Leaked identity in request");
            string content;
            if (prompt.Contains("OBSERVATIONS JSON"))
            {
                Summaries++;
                Observations.Add(prompt);
                DuringSummary?.Invoke();
                content = JsonSerializer.Serialize(new { context = BadSummary ? "P999" : "En extérieur." });
            }
            else
            {
                bool revision = message.GetProperty("images").ValueKind != JsonValueKind.Array;
                if (revision) Revisions++; else Initial++;
                string alias = revision && Reject ? "P999" : prompt.Contains("\"id\":\"P1\"") ? "P1" :
                    prompt.Contains("\"id\":\"P2\"") ? "P2" : "";
                string title = alias == "" ? "Paysage" : $"<ptr type=\"person\" target=\"#{alias}\"/> marche";
                content = JsonSerializer.Serialize(new { title, description = "Un parc", keywords = (string[])["parc", "jour", "arbre"] });
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { message = new { content } })) };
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
                    calls = handler.Calls - before, report }, new JsonSerializerOptions { IncludeFields = true }));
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

    /// <summary>Creates synthetic homonyms, an empty projection and a new companion.</summary>
    internal static async Task RunAsync(string root, Action<bool, string> assert)
    {
        string uri = "https://example.org/a";
        var refs = new PersonReferences(512, 256, [new(uri, "D’Angelo « Zoé » & <莉>")],
            [new("urn:example:1", uri, new(0, 0, .001f, .001f)), new("urn:example:2", uri, new(.75f, .75f, .25f, .25f))],
            new Dictionary<string, string> { [uri] = "P2" }, "I3");
        const string ptr = "<ptr type=\"face\" target=\"#I3F1\"/>";
        assert(refs.Resolve(refs.Persist($"  {ptr} et {ptr.Replace("F1", "F2")}  ")) ==
            "  D’Angelo « Zoé » & <莉> et D’Angelo « Zoé » & <莉>  ", "Typed pointers preserve spaces, homonyms and Unicode");
        foreach (var bad in new[] { ptr.Replace("I3", "I2"), ptr.Replace("face", "person"), ptr.Replace("#I3F1", "urn:example:1"),
            "<ptr type=\"person\" target=\"#P1\"/>", "Voir P2", "I3F1", uri, "\u0001", "  ", "<!DOCTYPE a>", "&lt;ptr/&gt;" })
        {
            try { refs.Persist(bad); throw new Exception("Reference escaped scope"); }
            catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException) { assert(true, "Rejected foreign or malformed reference"); }
        }
        var batch = JsonSerializer.Serialize(new { image = "I3", projection = JsonSerializer.Deserialize<JsonElement>(refs.Json) });
        string summary = """{"context":"Parc","facts":[{"image":"I3","person":"P2","face":"I3F1","observation":"Près du lac"}]}""";
        var reduced = ReferenceSummary.Validate(summary, [batch], false);
        assert(!ReferenceSummary.Validate(summary, [reduced], true).Contains("I3F1"), "Scoped facts do not escape into common context");
        foreach (var invalid in new[] { summary.Replace("I3F1", "I3F2"), summary.Replace("P2", "P1"), summary.Replace("I3", "I4") })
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
        var sidecars = files.Select(p => Path.ChangeExtension(p, "xmp")).ToArray();
        for (int i = 0; i < 3; i++) File.WriteAllText(sidecars[i], Detail(i == 2 ? "b" : "a", "PrivateName"));
        string path = Path.Combine(folder, "state.json");
        var handler = new Transport();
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
        assert(handler.Initial == 4 && !File.Exists(sidecars[3]) && !File.ReadAllText(path).Contains("P999"), "Invalid summary not persisted");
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
        assert(handler.Observations.Any(o => o.Contains("P2")), "Distinct homonyms in series");
        var before = File.ReadAllBytes(sidecars[0]);
        await Run(scope: files.Reverse().ToArray());
        assert(handler.Calls == calls && before.SequenceEqual(File.ReadAllBytes(sidecars[0])), "Durable series replay");
        var xml = XDocument.Load(sidecars[0]);
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        xml.Descendants().Single(e => e.Name.LocalName == "PersonName").Descendants().Last().Value = "PrivateName2";
        var bag = xml.Descendants(dc + "subject").Single().Elements().Single();
        bag.Add(new XElement(bag.Name.Namespace + "li", "manuel"));
        xml.Save(sidecars[0]);
        assert(await cache.InspectReferencesAsync(files[0], default) == ReferenceStatus.Rename, "Offline freshness");
        await Run();
        assert(handler.Calls == calls && XDocument.Load(sidecars[0]).Descendants(dc + "title").Single().Value.Contains("PrivateName2"),
            "Name-only update without model");
        int initial = handler.Initial;
        await Run(scope: files[..2]);
        var freshness = await cache.InspectSeriesAsync(files, default);
        assert(freshness.Any(r => r.CollectiveStale && r.RevisionStale), "Offline scope change invalidates revision");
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
    }
}
