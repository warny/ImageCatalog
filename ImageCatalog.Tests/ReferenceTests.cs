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
        var direct = new PersonReferences(100, 100, [new("urn:example:a", "Élise"), new("urn:example:b", "Élise Marty")], []);
        var literal = direct.Persist("E\u0301LISE MARTY et Élise, puis Élise Marty.");
        var renamed = new PersonReferences(100, 100, [new("urn:example:a", "Anne"), new("urn:example:b", "Marie")], []);
        assert(!literal.Contains("Marty") && renamed.Resolve(literal) == "Marie et Anne, puis Marie.",
            "Literal names use the longest local person match and survive offline renaming");
        const string ordinary = "Élisette, Élise-Anne, https://example.net/Élise et Élise@example.org";
        assert(renamed.Resolve(direct.Persist(ordinary)) == ordinary, "No substring or address substitution");
        assert(renamed.Resolve(direct.Persist(ptr + " et Élise Marty")) == "Anne et Marie", "Existing pointer and literal name");
        assert(context.Resolve(context.Persist("Alice &amp; &lt;Bob&gt;")) == "Alice & <Bob>", "Decode entities before matching");
        var ambiguous = new PersonReferences(100, 100, [new("urn:example:a", "Jean"), new("urn:example:b", "Jean")], []);
        try { ambiguous.Persist("Jean marche"); throw new Exception("Homonym guessed"); }
        catch (InvalidDataException) { assert(true, "Homonym requires explicit pointer"); }
        try { direct.ValidateGeneratedKeywords(["Élise Marty", "lac", "rando"]); throw new Exception("Literal keyword accepted"); }
        catch (InvalidDataException) { assert(true, "Known names excluded from generated keywords"); }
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
        var handler = new FakeHandler("<ptr type=\"face\" target=\"#IC_F1\"/> joue");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new OllamaClient(http, "test");
        await cache.ProcessReferencesAsync(photo, client, "test", "", default);
        await Sync("Élodie & Co");
        assert(!(await cache.ProcessReferencesAsync(photo, null, "", "", default)).Changed, "Resolved offline");
        assert(!(await cache.ProcessReferencesAsync(photo, client, "test", "", default)).Changed && handler.Calls == 1, "No repeat inference");
        xml = XDocument.Load(file);
        var title = xml.Descendants(XName.Get("title", "http://purl.org/dc/elements/1.1/")).Single();
        assert(title.Value.Trim() == "Élodie & Co joue", "Plain Dublin Core rename");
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
        var badHandler = new FakeHandler("<ptr type=\"face\" target=\"#IC_F1\"/>");
        using var rejected = new HttpClient(badHandler) { BaseAddress = http.BaseAddress };
        var snapshot = File.ReadAllBytes(file);
        try { await cache.ProcessReferencesAsync(photo, new OllamaClient(rejected, "test"), "test", "", default); }
        catch (InvalidDataException) { }
        assert(badHandler.Calls == 3 && snapshot.SequenceEqual(File.ReadAllBytes(file)), "Invalid aliases bounded without publication");
        using var external = new HttpClient(new FakeHandler(ptr)) { BaseAddress = http.BaseAddress };
        await cache.ProcessReferencesAsync(photo, new OllamaClient(external, "test"), "test", "", default);
        assert(XDocument.Load(file).Descendants(title.Name).Single().Value.Trim() == "Anne", "Unlocalized external person");
        File.WriteAllText(file, File.ReadAllText(file).Replace(">Anne</rdf:li></rdf:Alt></p:PersonName>", ">Ana</rdf:li></rdf:Alt></p:PersonName>"));
        await cache.ProcessReferencesAsync(photo, null, "", "", default);
        assert(XDocument.Load(file).Descendants(title.Name).Single().Value.Trim() == "Ana", "External rename resolved offline");
    }
}
