using ImageCatalog.Core;
using ImageMagick;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace ImageCatalog.Formats;

public sealed partial class XmpFaceCache
{
    private static readonly XName Analysis = XNamespace.Get("https://warny.github.io/ImageCatalog/ns/analysis/1.0/") + "Analysis";
    private static readonly XNamespace Dublin = "http://purl.org/dc/elements/1.1/";

    /// <summary>Separates visual dependencies from the last published editorial values.</summary>
    private sealed record AnalysisRecord(int Version, string Visual, string Configuration, ReferencedText Text, string Published);

    /// <summary>Hashes canonical local records, never model-provided serialized JSON.</summary>
    private static string Fingerprint<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    /// <summary>Reads the exact public values that the shared writer may replace.</summary>
    private static string? Editorial(XElement[] resources, string field)
    {
        if (GetProperty(resources, Dublin + field) is not { } property) return null;
        if (property.Elements().ToArray() is not [var alt] || alt.Name != Rdf + "Alt" ||
            alt.Elements(Rdf + "li").Where(e => (string?)e.Attribute(XNamespace.Xml + "lang") == "x-default").ToArray()
                is not [var value] || value.HasElements)
            throw new InvalidDataException("Champ éditorial externe ambigu.");
        return value.Value;
    }

    /// <summary>Validates ownership before refreshing names or withdrawing managed translations after a dependency loss.</summary>
    private static void RefreshEditorial(IReadOnlyList<XElement> resources, XElement target, PublicProjection before,
        PublicProjection? after, XmpNameChanges changes)
    {
        if (GetProperty(resources, Analysis) is not { } entry) return;
        var descriptions = resources.ToArray();
        var title = Editorial(descriptions, "title");
        var description = Editorial(descriptions, "description");
        var record = ReadAnalysis(entry, title, description);
        var cache = before.Faces.Count == 0 ? null : ReadPayload(GetProperty(resources, Ic + "Detection"));
        Guid version = default;
        if (before.Faces.Count != 0 && !Guid.TryParseExact((string?)cache?.Attribute("inferenceVersion"), "N", out version))
            throw new InvalidDataException("Détection de référence indisponible.");
        var boxes = cache?.Elements().ToDictionary(Id, e => ReadFace(e).Rectangle) ?? [];
        /// <summary>Resolution only uses normalized coordinates, without constructing a new preview.</summary>
        PersonReferences Context(PublicProjection projection) => new(1, 1,
            projection.Persons.Select(p => new SemanticPerson(p.Key, p.Value)).ToArray(),
            projection.Faces.Select(p => new SemanticFace($"urn:imagecatalog:face:{version:N}:{p.Key}", p.Value,
                boxes.GetValueOrDefault(p.Key) ?? throw new InvalidDataException("Occurrence indisponible."))).ToArray());
        if (before.Faces.Keys.All(boxes.ContainsKey))
        {
            var original = Context(before);
            if (original.Resolve(record.Text.Title) != title || original.Resolve(record.Text.Description) != description)
                throw new InvalidDataException("Résolution initiale incohérente.");
        }
        if (after == null || !before.Persons.Keys.ToHashSet().SetEquals(after.Persons.Keys) ||
            !before.Faces.ToHashSet().SetEquals(after.Faces))
        {
            foreach (string field in new[] { "title", "description" })
            {
                var property = GetProperty(resources, Dublin + field)!;
                var alt = property.Element(Rdf + "Alt")!;
                alt.Elements(Rdf + "li").Single(e => (string?)e.Attribute(XNamespace.Xml + "lang") == "x-default").Remove();
                if (!alt.HasElements && property.Attributes().All(a => a.IsNamespaceDeclaration) && alt.Attributes().All(a => a.IsNamespaceDeclaration) &&
                    property.DescendantNodes().All(n => n == alt || n is XText t && string.IsNullOrWhiteSpace(t.Value)))
                    property.Remove();
            }
            entry.Remove();
            changes.ReanalysisRequired = true;
            return;
        }
        var context = Context(after);
        title = context.Resolve(record.Text.Title);
        description = context.Resolve(record.Text.Description);
        string published = Fingerprint(new { title, description, record.Text });
        if (published == record.Published) return;
        XmpSidecarWriter.MergeText(resources, target, true, new(title, description, []), null);
        entry.Value = JsonSerializer.Serialize(record with { Published = published });
    }

    /// <summary>Refuses unknown payloads and edits before any editorial mutation.</summary>
    private static AnalysisRecord ReadAnalysis(XElement entry, string? title, string? description)
    {
        try
        {
            var record = JsonSerializer.Deserialize<AnalysisRecord>(Literal(entry.Parent!, Analysis)!, Strict);
            if (record is not { Version: 1, Text.Keywords.Length: >= 3 and <= 8 } || !Digest(record.Configuration) ||
                !Digest(record.Visual) || title == null || description == null ||
                record.Published != Fingerprint(new { title, description, record.Text }))
                throw new InvalidDataException("Analyse invalide ou texte modifié extérieurement.");
            return record;
        }
        catch (JsonException ex) { throw new InvalidDataException("Provenance d’analyse invalide.", ex); }
    }

    /// <summary>Decodes the first frame and keeps all oriented pixels in a rectangular PNG without EXIF.</summary>
    private static async Task<byte[]> FullFrameAsync(Stream source, PhotoFaceDetection? detection, int orientation, CancellationToken token)
    {
        using var frame = new MagickImage();
        await frame.ReadAsync(source, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 }, token);
        if (orientation != 0 && int.Max(1, (int)frame.Orientation) != orientation) throw new InvalidDataException("Orientation incohérente.");
        frame.AutoOrient();
        if (detection != null && (frame.Width != detection.Width || frame.Height != detection.Height))
            throw new InvalidDataException("Dimensions incompatibles avec la détection.");
        frame.Resize(new MagickGeometry(512, 512));
        frame.Strip();
        return frame.ToByteArray(MagickFormat.Png);
    }

    /// <summary>Reads unlocalized third-party details without adopting them or guessing from MWG names.</summary>
    private static PublicProjection ExternalPeople(XElement? property)
    {
        if (property?.Elements().ToArray() is not [var bag] || bag.Name != Rdf + "Bag" || !bag.HasElements)
            throw new InvalidDataException("Aucune personne IPTC avec identifiant durable.");
        PublicProjection result = new([], []);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var item in bag.Elements())
        {
            if (item.Name != Rdf + "li") throw new InvalidDataException("Structure IPTC ambiguë.");
            var resource = Resource(item);
            var ids = GetProperty([resource], People.Namespace + "PersonId");
            var names = GetProperty([resource], People.Namespace + "PersonName");
            if (ids?.Elements().ToArray() is not [var values] || values.Name != Rdf + "Bag" || !values.HasElements ||
                names?.Elements().ToArray() is not [var alt] || alt.Name != Rdf + "Alt" ||
                alt.Elements(Rdf + "li").Where(e => (string?)e.Attribute(XNamespace.Xml + "lang") == "x-default")
                    .ToArray() is not [var label] || label.HasElements || string.IsNullOrWhiteSpace(label.Value))
                throw new InvalidDataException("Identifiant ou nom IPTC absent ou ambigu.");
            foreach (var id in values.Elements())
                if (id.Name != Rdf + "li" || id.HasElements || !Uri.IsWellFormedUriString(id.Value, UriKind.Absolute) ||
                    id.Value.Length > 2048 || !seen.Add(id.Value))
                    throw new InvalidDataException("Identifiant IPTC externe invalide ou dupliqué.");
            result.Persons.Add(values.Elements().Select(e => e.Value).Order(StringComparer.Ordinal).First(), label.Value);
        }
        return result;
    }

    /// <summary>Analyzes or resolves one explicitly projected photograph without a catalog or recognition engine.</summary>
    public async Task<SidecarWriteResult> ProcessReferencesAsync(string image, IReferencedIntelligence? ai,
        string model, string instruction, CancellationToken token, bool simulate = false)
    {
        image = Path.GetFullPath(image);
        if (!IsOriginal(image) || ThumbnailProvidersConfiguration.Current.ContainsDirectory(Path.GetDirectoryName(image)!)) throw new InvalidDataException("Format non pris en charge.");
        var stamp = SourceStamp.Read(image);
        string path = ResolveForWrite(image);
        var bytes = await XmpSidecarWriter.ReadBytesAsync(path, token);
        var doc = XmpSidecarWriter.Parse(bytes, path);
        var resources = doc.Descendants(Rdf + "RDF").Single().Elements(Rdf + "Description").ToArray();
        if (resources.Any(d => d.Attribute(Rdf + "ID") != null || d.Attribute(Rdf + "nodeID") != null ||
            (string?)d.Attribute(Rdf + "about") is not (null or "")))
            throw new InvalidDataException("Sujet RDF ambigu.");
        var ledger = Previous(resources);
        var details = GetProperty(resources, Details);
        var projection = ledger?.PublicV2 ?? ExternalPeople(details);
        var detection = projection.Faces.Count == 0 ? null : ReadSnapshot(image, path, stamp, null, bytes)
            ?? throw new InvalidDataException("Détection périmée.");
        var cache = detection == null ? null : ReadPayload(GetProperty(resources, Ic + "Detection"))!;
        int orientation = (int?)cache?.Attribute("orientation") ?? 0;
        var regions = GetProperty(resources, Mwg + "Regions");
        var index = regions == null ? [] : Resource(regions).Elements(Mwg + "RegionList").Elements(Rdf + "Bag")
            .Elements(Rdf + "li").Where(e => OccurrenceId(e) != null).ToDictionary(e => OccurrenceId(e)!);
        if (ledger != null) CheckDetails(ledger, details, index);
        var people = projection.Persons.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new SemanticPerson(p.Key, p.Value)).ToArray();
        var faces = projection.Faces.OrderBy(p => p.Key, StringComparer.Ordinal).Select(pair =>
        {
            var item = index[pair.Key];
            if (Literal(Resource(item), Mwg + "Name") != ledger!.Regions[pair.Key] ||
                CheckGeometry(cache, regions!, item, ledger, pair.Key) || detection!.InferenceVersion == null)
                throw new InvalidDataException("Région historique ou modifiée.");
            return new SemanticFace($"urn:imagecatalog:face:{detection.InferenceVersion:N}:{pair.Key}", pair.Value,
                detection.Occurrences.Single(o => o.Id == pair.Key).Face.Rectangle);
        }).ToArray();
        string visual = Fingerprint(new { stamp, width = detection?.Width, height = detection?.Height, orientation, ids = people.Select(p => p.Uri), faces });
        string configuration = Fingerprint(new { model, instruction, profile = 1 });
        string? title = Editorial(resources, "title"), description = Editorial(resources, "description");
        AnalysisRecord? old = null;
        if (GetProperty(resources, Analysis) is { } entry)
        {
            old = ReadAnalysis(entry, title, description);
            if (ai == null && old.Visual != visual) throw new InvalidDataException("Analyse obsolète.");
        }
        else if (title != null || description != null) throw new InvalidDataException("Texte éditorial externe protégé.");
        bool infer = old == null || ai != null && (old.Visual != visual || old.Configuration != configuration);
        if (infer && ai == null) throw new InvalidDataException("Aucune analyse à résoudre.");
        byte[]? png = null;
        int width = checked((int)(detection?.Width ?? 1)), height = checked((int)(detection?.Height ?? 1));
        if (infer)
        {
            await using var source = File.OpenRead(image);
            png = await FullFrameAsync(source, detection, orientation, token);
            var info = new MagickImageInfo(png);
            width = (int)info.Width;
            height = (int)info.Height;
        }
        var context = new PersonReferences(width, height, people, faces);
        var text = infer ? await ai!.AnalyzeReferencedAsync(png!, context, instruction, token) : old!.Text;
        title = context.Resolve(text.Title);
        description = context.Resolve(text.Description);
        var record = new AnalysisRecord(1, visual, infer ? configuration : old!.Configuration, text,
            Fingerprint(new { title, description, Text = text }));
        return await XmpSidecarWriter.UpdateAsync(path, (all, target, _) =>
        {
            if (old?.Published == record.Published && old.Configuration == record.Configuration && old.Visual == record.Visual) return;
            XmpSidecarWriter.MergeText(all, target, true, new(title, description, infer ? text.Keywords : []), null);
            var json = JsonSerializer.Serialize(record);
            if (GetProperty(all, Analysis) is { } existing) existing.Value = json;
            else target.Add(new XElement(Analysis, json));
        }, () =>
        {
            if (SourceStamp.Read(image) != stamp || ResolveForWrite(image) != path) throw new IOException("Photographie modifiée.");
        }, token, simulate, expected: bytes);
    }
}
