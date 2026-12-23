using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Ollama;
using ImageMagick;
using System.Text.Json;
using System.Xml.Linq;

namespace ImageCatalog.Tests;

/// <summary>Exercises the shared editor, recovery and consolidation paths against durable companions.</summary>
internal static class EditorialReviewTests
{
    /// <summary>Observes the actual wire model, reflection type and presence of image data.</summary>
    private sealed class Trace(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public Action<int>? OnRequest { get; set; }
        public List<(string Model, string Think, bool Image)> Requests { get; } = [];

        /// <summary>Reads the buffered JSON request before forwarding it to the Ollama fixture.</summary>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = json.RootElement;
            Requests.Add((body.GetProperty("model").GetString()!, body.GetProperty("think").GetRawText(),
                body.GetProperty("messages")[0].GetProperty("images").ValueKind == JsonValueKind.Array));
            OnRequest?.Invoke(Requests.Count);
            token.ThrowIfCancellationRequested();
            return await base.SendAsync(request, token);
        }
    }

    /// <summary>Creates a companion from embedded metadata and preserves a label lacking an identity.</summary>
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "review")).FullName;
        string path = Path.Combine(folder, "embedded.jpg"), file = Path.ChangeExtension(path, "xmp");
        var store = CatalogStore.Create(Path.Combine(folder, "review.imc"));
        var index = new CatalogIndexer(store, store.GetOrAddRoot(folder));
        using (var frame = new MagickImage(MagickColors.White, 120, 80))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Model, "Camera");
            frame.SetProfile(exif);
            var iptc = new IptcProfile();
            iptc.SetValue(IptcTag.Title, "Titre");
            iptc.SetValue(IptcTag.Caption, "Paysage");
            iptc.SetValue(IptcTag.Keyword, "Montagne");
            iptc.SetValue(IptcTag.City, "Annecy");
            frame.SetProfile(iptc);
            frame.Write(path);
        }
        await index.SynchronizeAsync(path, default);
        var draft = await store.OpenEditorAsync(path);
        await draft.SaveAsync();
        check(!File.Exists(file) && draft.Parts(draft.Title).Single().Text == "Titre" &&
            draft.Parts(draft.Description).Single().Text == "Paysage" && draft.Keywords == "Montagne",
            "R2 previews embedded fields without publishing");
        draft.Title = EditorialText.Template([new("Correction")]);
        await draft.SaveAsync();
        var doc = XDocument.Load(file);
        check(new[] { "Camera", "Annecy", "Correction", "Paysage", "Montagne" }.All(s => doc.Descendants().Any(n => n.Value == s)),
            "R2 restores the original with user edits taking precedence");
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace ip = "http://iptc.org/std/Iptc4xmpExt/2008-02-29/";
        var details = new XElement(ip + "PersonInImageWDetails", new XElement(rdf + "Bag",
            new XElement(rdf + "li", new XAttribute(rdf + "parseType", "Resource"), new XElement(ip + "PersonName", "Tiers"))));
        doc.Descendants(rdf + "Description").First().Add(details);
        doc.Save(file);
        var label = await store.OpenEditorAsync(path);
        label.Keywords = "Lac";
        await label.SaveAsync();
        check(!label.People.Any() && XNode.DeepEquals(details, XDocument.Load(file).Descendants(ip + "PersonInImageWDetails").Single()),
            "R3 keeps names without exposing them as references");
        await Provenance(folder, store, index, check);
        await Consolidation(folder, check);
    }

    /// <summary>Checks elision, occurrence validity and keyword ownership across identity changes.</summary>
    private static async Task Provenance(string folder, CatalogStore store, CatalogIndexer index, Action<bool, string> check)
    {
        string path = Path.Combine(folder, "people.jpg"), file = Path.ChangeExtension(path, "xmp");
        using (var frame = new MagickImage(MagickColors.White, 120, 80)) frame.Write(path);
        var id = await index.SynchronizeAsync(path, default);
        store.ImportDetection(id, PhotoFaceDetection.FromInference(path, SourceStamp.Read(path), 120, 80, "test",
            [new(new(.2f, .2f, .2f, .2f), .95f)]));
        var draft = await store.OpenEditorAsync(path);
        var person = draft.Create("Élise");
        draft.Identify(draft.Zones.Single().Id, person);
        await draft.SaveAsync();
        using var http = new HttpClient(new FakeHandler("Portrait de [IC_F1]", ["vue de [IC_F1]", "Lac", "Rive"]))
            { BaseAddress = new Uri("http://localhost/") };
        var client = new OllamaClient(http, "test");
        await ReferenceRunner.RunAsync(folder, [path], client, "test", http.BaseAddress, 16384, "stem",
            Path.Combine(folder, "people.json"), new(1, 1, 1), false, false, default, consolidation: new(false));
        var edit = await store.OpenEditorAsync(path);
        var face = edit.Parts(edit.Title).Single(part => part.Target != null);
        check(edit.CanReference(face.Target, "face") && !edit.CanReference(face.Target, "person") &&
            !(await store.OpenEditorAsync(Path.Combine(folder, "embedded.jpg"))).CanReference(face.Target, "face"),
            "R5 preserves only valid, correctly typed clipboard pointers");
        edit.Identify(edit.AddZone(new(.5f, .1f, .3f, .7f)), edit.Create("Lou"));
        await edit.SaveAsync();
        var doc = XDocument.Load(file);
        using var edits = JsonDocument.Parse(doc.Descendants().Single(e => e.Name.LocalName == "Edits").Value);
        check(edits.RootElement.GetProperty("Title").ValueKind == JsonValueKind.Null &&
            edits.RootElement.GetProperty("Description").ValueKind == JsonValueKind.Null &&
            doc.Descendants().Single(e => e.Name.LocalName == "title").Value == "Portrait d'Élise" &&
            await new XmpFaceCache().InspectReferencesAsync(path, default) == ReferenceStatus.Stale,
            "R1 retains stale generated text and its elision without manual protection");
        var mixed = await store.OpenEditorAsync(path);
        mixed.Description = EditorialText.Template([face, new(" en promenade")]);
        await mixed.SaveAsync();
        var previous = XDocument.Load(file);
        store.AddPersonName(person.Id!.Value, "Marie", primary: true);
        await store.SyncPeopleAsync(store.CaptureRecognitionScope(), new(PublicIds: true));
        // Combine the current public identity projection with its previous, still signed captions.
        var projection = XDocument.Load(file);
        foreach (string field in new[] { "title", "description", "subject", "Analysis", "Edits" })
            projection.Descendants().Single(e => e.Name.LocalName == field)
                .ReplaceWith(previous.Descendants().Single(e => e.Name.LocalName == field));
        projection.Save(file, SaveOptions.DisableFormatting);
        await new XmpFaceCache().ProcessReferencesAsync(path, null, "", "", default);
        var resolved = XDocument.Load(file);
        check(resolved.Descendants().Single(e => e.Name.LocalName == "title").Value == "Portrait de Marie" &&
            resolved.Descendants().Single(e => e.Name.LocalName == "description").Value == "Marie en promenade" &&
            resolved.Descendants().Single(e => e.Name.LocalName == "subject").Elements().Single().Elements()
                .Select(e => e.Value).ToHashSet().SetEquals(["vue de Marie", "Lac", "Rive"]),
            "C1 offline refresh combines generated, manual and managed fields");
        var renamed = await store.OpenEditorAsync(path);
        check(renamed.Keywords.Contains("vue de Marie") && renamed.Keywords.Contains("Lac") &&
            renamed.Parts(renamed.Title).Any(p => p.Text == "Marie"), "R4 preserves managed terms across new links");
        renamed.Identify(renamed.Zones.Single(z => z.Occurrence != null).Id, null);
        check(!renamed.CanReference(face.Target, face.Type), "R5 rejects an obsolete face");
        using var next = new HttpClient(new FakeHandler("Après ajout")) { BaseAddress = http.BaseAddress };
        await ReferenceRunner.RunAsync(folder, [path], new OllamaClient(next, "test"), "test", next.BaseAddress!,
            16384, "stem", Path.Combine(folder, "people.json"), new(1, 1, 1), false, false, default);
        var refreshed = await store.OpenEditorAsync(path);
        check(refreshed.Parts(refreshed.Title).Single().Text == "Après ajout",
            "R1 ordinary inference can replace a stale generated title");
        refreshed.Description = EditorialText.Template([new("Ma description")]);
        refreshed.Keywords = refreshed.Keywords.Replace("Rive", "") + "\nManuel";
        await refreshed.SaveAsync();
        store.AddPersonName(person.Id.Value, "Olivia", primary: true);
        await store.SyncPeopleAsync(store.CaptureRecognitionScope(), new(PublicIds: true));
        var again = await store.OpenEditorAsync(path);
        check(again.Keywords.Contains("vue d'Olivia") && !again.Keywords.Contains("Rive") &&
            again.Keywords.Contains("Manuel") && again.Parts(again.Description).Single().Text == "Ma description",
            "R4 a merged term still follows renames after reanalysis, additions and deletions");
        again.Identify(again.Zones.Single(z => z.Occurrence != null).Id, null);
        await again.SaveAsync();
        var withdrawn = await store.OpenEditorAsync(path);
        check(!withdrawn.Keywords.Contains("Olivia") && withdrawn.Keywords.Contains("Manuel"),
            "R4 withdrawal retires only the managed keyword");
    }

    /// <summary>Checks deferred reduction, standalone preflight and independent cache invalidation.</summary>
    private static async Task Consolidation(string folder, Action<bool, string> check)
    {
        string path = Path.Combine(folder, "deferred.jpg");
        using (var frame = new MagickImage(MagickColors.White, 120, 80)) frame.Write(path);
        var trace = new Trace(new FakeHandler("Lac"));
        using var http = new HttpClient(trace) { BaseAddress = new Uri("http://localhost/") };
        var client = new OllamaClient(http, "vision");
        /// <summary>Runs a complete production campaign with only the HTTP transport replaced.</summary>
        Task<RunCompletion> Run(ConsolidationOptions mode) => ReferenceRunner.RunAsync(folder, [path], client,
            "vision", http.BaseAddress!, 16384, "stem", Path.Combine(folder, "deferred.json"), new(1, 1, 1),
            false, false, default, consolidation: mode);
        var only = client.Consolidation(true, true, "texte", "high");
        try { await Run(only); throw new Exception("Missing observations accepted"); }
        catch (InvalidDataException) { check(trace.Requests.Count == 0, "Standalone mode refuses missing observations before inference"); }
        await Run(new(false));
        check(trace.Requests.SequenceEqual([("vision", "false", true)]), "Disabled consolidation sends just one image request");
        trace.Requests.Clear();
        await Run(only);
        check(trace.Requests.Count == 2 && trace.Requests.All(r => r == ("texte", "\"high\"", false)),
            "Standalone consolidation runs summary and revision with separate model and level");
        trace.Requests.Clear();
        await Run(only with { Only = false });
        check(trace.Requests.Count == 0, "Identical consolidation is reused automatically");
        await Run(client.Consolidation(true, false, "texte", "low"));
        check(trace.Requests.Count == 2 && trace.Requests.All(r => !r.Image && r.Think == "\"low\""),
            "Changing reflection invalidates both text stages only");

        string second = Path.Combine(folder, "second.jpg");
        File.Copy(path, second);
        var prompts = new OllamaPrompts();
        /// <summary>Exercises the shared checkpoint with two observations and one worker.</summary>
        Task<RunCompletion> Series(ConsolidationOptions mode, bool collective = true, CancellationToken token = default) =>
            ReferenceRunner.RunAsync(folder, [path, second], new OllamaClient(http, "vision", prompts: prompts),
                "vision", http.BaseAddress!, 16384, "stem", Path.Combine(folder, "series.json"), new(1, 1, 1),
                false, false, token, enrichment: new(Collective: collective), consolidation: mode);
        await Series(new(false));
        trace.Requests.Clear();
        using var stop = new CancellationTokenSource();
        trace.OnRequest = n => { if (n == 2) stop.Cancel(); };
        try { await Series(new(Only: true), token: stop.Token); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            check(trace.Requests.All(r => !r.Image), "Standalone series interrupted after summary without images");
        }
        trace.OnRequest = null;
        trace.Requests.Clear();
        await Series(new(Only: true));
        check(trace.Requests.Count == 2 && trace.Requests.All(r => !r.Image), "Resume reuses summary and revises both photos");
        trace.Requests.Clear();
        prompts = prompts with { Revision = "Révision concise" };
        await Series(new());
        check(trace.Requests.Count == 2 && trace.Requests.All(r => !r.Image), "C2 revision edit reuses observations and summary");
        trace.Requests.Clear();
        prompts = prompts with { Synthesis = "Contexte commun" };
        await Series(new());
        check(trace.Requests.Count == 1 && !trace.Requests[0].Image, "C2 summary edit with unchanged output preserves revisions");
        trace.Requests.Clear();
        await Series(new(Only: true), false);
        check(trace.Requests.Count == 2 && trace.Requests.All(r => !r.Image), "Standalone local revisions omit collective synthesis");
        trace.Requests.Clear();
        prompts = prompts with { Analysis = "Décrire la scène" };
        await Series(new(false));
        check(trace.Requests.Count == 2 && trace.Requests.All(r => r.Image), "C2 observation edit invalidates both visual inputs");
        var warnings = new List<string>();
        var inherited = new OllamaClient(http, "vision", think: "high").Consolidation(true, true, "texte", null, warnings.Add);
        check(warnings.Count == 1 && inherited.Model?.Think == "high", "C3 CLI warns without downgrading inherited reflection");
        var levels = new ThinkingCapabilities(["true", "false", "default"], null, true, true);
        check(levels.ReductionWarning("high", "").Contains("hérité") && levels.ReductionWarning("true", "") == "" &&
            levels.ReductionWarning("high", "true") == "" && ThinkingCapabilities.Unknown.ReductionWarning("high", "").Contains("non vérifié"),
            "C3 incompatible and unknown inheritance warnings preserve explicit choices");
    }
}
