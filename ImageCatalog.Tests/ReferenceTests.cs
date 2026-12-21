using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Ollama;
using System.Xml.Linq;

namespace ImageCatalog.Tests;

/// <summary>Exercises opt-in references on a real JPEG with a synthetic HTTP transport.</summary>
internal static class ReferenceTests
{
    /// <summary>Checks strict parsing, publication, replay, rename and external edits.</summary>
    internal static async Task RunAsync(string photo, Guid owner, PhotoFaceDetection detection, XmpIdentity face,
        XmpIdentity other, Action<bool, string> assert)
    {
        var context = new PersonReferences(512, 256, [new("urn:example:a", "Alice & <Bob>")], []);
        assert(!context.Json.Contains("Alice") && !context.Json.Contains("urn:"), "Private names and URIs excluded");
        const string ptr = "<ptr type=\"person\" target=\"#IC_P1\"/>";
        var direct = new PersonReferences(100, 100, [new("urn:example:a", "Pierre"), new("urn:example:b", "Mamie")], []);
        var portrait = direct.PersistResponse("Portrait de [Pierre] devant un mur de pierre & [IC_P2].");
        var renamed = new PersonReferences(100, 100, [new("urn:example:a", "Paul"), new("urn:example:b", "Marie")], []);
        assert(renamed.Resolve(portrait) == "Portrait de Paul devant un mur de pierre & Marie.", "Only bracketed mentions follow renames");
        assert(renamed.Resolve(direct.PersistResponse("Pierre et pierre")) == "Pierre et pierre" &&
            renamed.Resolve(direct.Persist("Pierre et [Pierre]")) == "Pierre et [Pierre]", "No implicit attribution in plain text or legacy templates");
        assert(context.Resolve(context.PersistResponse("[Alice & <Bob>]")) == "Alice & <Bob>", "Exact name with XML characters");
        var olivier = new PersonReferences(100, 100, [new("urn:example:a", "Olivier Marty")], []);
        var imperfect = olivier.PersistResponse("[Olivier Marty] à [Annecy], [Olivier] et [Marty]");
        assert(renamed.Resolve(imperfect) == "Paul à Annecy, Olivier et Marty", "Partial designations stay literal through rename");
        var ambiguous = new PersonReferences(100, 100, [new("urn:example:a", "Jean"), new("urn:example:b", "Jean")], []);
        assert(renamed.Resolve(ambiguous.PersistResponse("[IC_P2]")) == "Marie", "Explicit alias resolves a homonym");
        assert(renamed.Resolve(direct.PersistResponse("[Pierre] sur [la Tournette]")) == "Paul sur la Tournette", "Only the known subject of the title follows a rename");
        foreach (var invalid in new[] { "[Jean]", "[jean]", "[ Jean]", "[IC_P3]", "[IC_F1]", "[]", "[[Jean]]", "[Jean", "Jean]", ptr })
        {
            try { ambiguous.PersistResponse(invalid); throw new Exception("Invalid designation accepted"); }
            catch (InvalidDataException) { assert(true, "Rejected designation " + invalid); }
        }
        var terms = direct.PersistKeywords(["[Pierre]", "avec [IC_P2]", "[Annecy]", "pierre"]);
        assert(renamed.ResolveKeywords(terms).SequenceEqual(["Paul", "avec Marie", "Annecy", "pierre"]),
            "Keyword references follow renames and unlisted proper names stay literal");
        var redacted = direct.Aliased(new PhotoText(portrait, portrait, terms));
        assert(redacted.Keywords.SequenceEqual(["[IC_P1]", "avec [IC_P2]", "Annecy", "pierre"]),
            "Collective keywords contain scoped aliases and ordinary words");
        try { direct.PersistKeywords(["[IC_F99]"]); throw new Exception("Foreign keyword alias accepted"); }
        catch (InvalidDataException) { assert(true, "Foreign keyword alias rejected"); }
        assert(context.Resolve(context.Persist(ptr)) == "Alice & <Bob>", "Name remains plain text");
        foreach (var bad in new[] { ptr.Replace("IC_P1", "IC_P2"), ptr.Replace("person", "face"), "<script/>",
            "<?bad instruction?>", "<!--x-->", "<!DOCTYPE a>", ptr.Replace("/>", " other='x'/>"), "<a><b/></a>" })
        {
            try { context.Persist(bad); throw new Exception("Invalid fragment accepted"); }
            catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException) { assert(true, "Rejected unsupported markup"); }
        }
        var cache = new XmpFaceCache();
        string file = Path.ChangeExtension(photo, "xmp");
        /// <summary>Upgrades a legacy ledger without exporting internal associations.</summary>
        Task<SidecarWriteResult> Sync(string name) => cache.SyncNamesAsync(owner, photo, detection.Stamp, 1, detection,
            [face with { Name = name }, other], false, false, new(), () => { }, default, publicIds: true);
        await Sync(face.Name);
        var xml = XDocument.Load(file);
        assert(xml.Descendants().Count(e => e.Name.LocalName == "PersonId") == 2 &&
            !File.ReadAllText(file).Contains(face.Association.ToString()), "Two homonyms without internal IDs");
        assert(!(await Sync(face.Name)).Changed, "Details replay");
        var handler = new FakeHandler("[IC_F1] joue", ["portrait de [IC_F1]", "[Annecy]"]);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new OllamaClient(http, "test");
        await cache.ProcessReferencesAsync(photo, client, "test", "", default);
        await Sync("Élodie & Co");
        assert(!(await cache.ProcessReferencesAsync(photo, null, "", "", default)).Changed, "Resolved offline");
        assert(!(await cache.ProcessReferencesAsync(photo, client, "test", "", default)).Changed && handler.Calls == 1, "No repeat inference");
        xml = XDocument.Load(file);
        var title = xml.Descendants(XName.Get("title", "http://purl.org/dc/elements/1.1/")).Single();
        assert(title.Value.Trim() == "Élodie & Co joue", "Plain Dublin Core rename");
        var subjects = xml.Descendants(title.Name.Namespace + "subject").Elements().Elements().Select(e => e.Value).ToArray();
        assert(subjects.Contains("portrait d'Élodie & Co") && subjects.Contains("Annecy") &&
            !subjects.Contains("portrait de " + face.Name), "Offline rename updates only the managed RDF keyword");
        var saved = File.ReadAllBytes(file);
        title.Descendants().Last().Value = "Externe";
        xml.Save(file);
        try { await cache.ProcessReferencesAsync(photo, null, "", "", default); throw new Exception("External title overwritten"); }
        catch (InvalidDataException) { assert(XDocument.Load(file).Descendants(title.Name).Single().Value.Trim() == "Externe", "External edit preserved"); }
        File.WriteAllBytes(file, saved);
        var changes = new XmpNameChanges();
        await cache.SyncNamesAsync(owner, photo, detection.Stamp, 1, detection, [], false, false, changes, () => { }, default);
        assert(changes.ReanalysisRequired && !XDocument.Load(file).Descendants(title.Name).Any() &&
            !File.ReadAllText(file).Contains(face.Person.ToString()), "Withdrawal clears managed names and templates");

        File.WriteAllText(file, """
            <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:p="http://iptc.org/std/Iptc4xmpExt/2008-02-29/">
              <rdf:Description rdf:about=""><p:PersonInImageWDetails><rdf:Bag><rdf:li rdf:parseType="Resource">
                <p:PersonName><rdf:Alt><rdf:li xml:lang="x-default">Anne</rdf:li></rdf:Alt></p:PersonName>
                <p:PersonId><rdf:Bag><rdf:li>https://example.org/a</rdf:li></rdf:Bag></p:PersonId>
              </rdf:li></rdf:Bag></p:PersonInImageWDetails></rdf:Description>
            </rdf:RDF>
            """);
        var badHandler = new FakeHandler("[IC_F1]");
        using var rejected = new HttpClient(badHandler) { BaseAddress = http.BaseAddress };
        var snapshot = File.ReadAllBytes(file);
        try { await cache.ProcessReferencesAsync(photo, new OllamaClient(rejected, "test"), "test", "", default); }
        catch (InvalidDataException) { }
        assert(badHandler.Calls == 3 && snapshot.SequenceEqual(File.ReadAllBytes(file)), "Invalid aliases bounded without publication");
        using var external = new HttpClient(new FakeHandler("[IC_P1]")) { BaseAddress = http.BaseAddress };
        await cache.ProcessReferencesAsync(photo, new OllamaClient(external, "test"), "test", "", default);
        assert(XDocument.Load(file).Descendants(title.Name).Single().Value.Trim() == "Anne", "Unlocalized external person");
        File.WriteAllText(file, File.ReadAllText(file).Replace(">Anne</rdf:li></rdf:Alt></p:PersonName>", ">Ana</rdf:li></rdf:Alt></p:PersonName>"));
        await cache.ProcessReferencesAsync(photo, null, "", "", default);
        assert(XDocument.Load(file).Descendants(title.Name).Single().Value.Trim() == "Ana", "External rename resolved offline");
    }
}
