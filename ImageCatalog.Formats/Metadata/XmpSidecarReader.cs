using System.Xml;
using System.Xml.Linq;

namespace ImageCatalog.Formats.Metadata;

/// <summary>Preserves the selected language and the document's default text for a localized property.</summary>
public sealed record XmpLanguageVariant(string Language, string? DefaultValue);

/// <summary>Returns supported RDF properties with localized variants and recoverable structural warnings.</summary>
public sealed record XmpMetadata(IReadOnlyDictionary<string, string> Fields, IReadOnlyList<string> Warnings,
    IReadOnlyDictionary<string, XmpLanguageVariant>? Languages = null, IReadOnlyList<string>? Keywords = null,
    bool AnalysisPresent = false, bool? Edited = null, bool? Anonymous = null);

/// <summary>Reads existing XMP in isolation from the writer and the analysis pipeline.</summary>
public sealed class XmpSidecarReader
{
    public const int MaximumCharacters = 512 * 1024;
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly IReadOnlyDictionary<XName, string> Names = PropertyNames();

    /// <summary>Opens a companion in read-only mode and delegates parsing to the bounded XML reader.</summary>
    public async Task<XmpMetadata> ReadAsync(string path, string? imageName, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > 4L * MaximumCharacters) throw new InvalidDataException("Le fichier XMP dépasse la taille maximale.");
        return await ParseAsync(stream, imageName, token).ConfigureAwait(false);
    }

    /// <summary>Parses the bounded byte snapshot used to compute an index fingerprint.</summary>
    public async Task<XmpMetadata> ReadSnapshotAsync(byte[] bytes, string imageName, CancellationToken token)
    {
        if (bytes.Length > 4 * MaximumCharacters) throw new InvalidDataException("Le fichier XMP dépasse la taille maximale.");
        using var stream = new MemoryStream(bytes, writable: false);
        return await ParseAsync(stream, imageName, token).ConfigureAwait(false);
    }

    /// <summary>Parses XML with external resolution disabled and merges descriptions of only one RDF resource.</summary>
    private static async Task<XmpMetadata> ParseAsync(Stream stream, string? imageName, CancellationToken token)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = MaximumCharacters, MaxCharactersFromEntities = 1024
        });
        var document = await XDocument.LoadAsync(reader, LoadOptions.None, token).ConfigureAwait(false);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var warnings = new List<string>();
        IReadOnlyList<string>? keywords = null;
        var graph = document.Root?.Name == Rdf + "RDF" ? document.Root :
            document.Root?.Elements(Rdf + "RDF").FirstOrDefault();
        if (graph is null) return new(fields, ["Structure RDF XMP non prise en charge."]);
        var resources = graph.Elements(Rdf + "Description").Select((element, index) => new
        {
            Element = element,
            Resource = (string?)element.Attribute(Rdf + "about"),
            Anonymous = (string?)element.Attribute(Rdf + "nodeID") ?? "#" + index
        }).GroupBy(item => (item.Resource, Anonymous: item.Resource is null ? item.Anonymous : null),
            item => item.Element).ToArray();
        var resource = resources.FirstOrDefault(group => group.Key.Resource == "") ??
            resources.FirstOrDefault(group => imageName is not null && group.Key.Resource == imageName) ??
            (resources.Length == 1 ? resources[0] : null);
        if (resource is null) return new(fields, ["Ressource RDF principale indéterminée."]);
        var localized = new Dictionary<string, int>(StringComparer.Ordinal);
        var selectedLanguages = new Dictionary<string, string>(StringComparer.Ordinal);
        var defaultTexts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var description in resource)
        {
            foreach (var attribute in description.Attributes()) Add(attribute.Name, attribute.Value, attribute.Parent?.Attribute(XNamespace.Xml + "lang")?.Value);
            foreach (var property in description.Elements())
            {
                if (!Names.ContainsKey(property.Name)) continue;
                var container = property.Elements().FirstOrDefault();
                if (container?.Name == Rdf + "Alt")
                {
                    foreach (var value in container.Elements(Rdf + "li").Where(item => !item.HasElements))
                        Add(property.Name, value.Value, (string?)value.Attribute(XNamespace.Xml + "lang"));
                }
                else if (container?.Name == Rdf + "Bag" || container?.Name == Rdf + "Seq")
                {
                    var values = container.Elements(Rdf + "li").Where(item => !item.HasElements)
                        .Select(item => item.Value.Trim()).Where(value => value.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    Add(property.Name, string.Join("\n", values));
                    if (Names[property.Name] == "Keywords")
                    {
                        if (keywords is not null && !keywords.SequenceEqual(values, StringComparer.Ordinal))
                            warnings.Add("Propriété XMP en double : mots-clés.");
                        keywords ??= Array.AsReadOnly(values);
                    }
                }
                else if (container is null) Add(property.Name, property.Value, (string?)property.Attribute(XNamespace.Xml + "lang"));
                else warnings.Add($"Structure XMP non prise en charge pour {Labels.GetValueOrDefault(Names[property.Name], Names[property.Name])}.");
            }
        }
        XmpFaceCache.ReadNames(resource.ToArray(), fields, warnings);
        var languages = selectedLanguages.ToDictionary(entry => entry.Key,
            entry => new XmpLanguageVariant(entry.Value, defaultTexts.GetValueOrDefault(entry.Key)), StringComparer.Ordinal);
        bool? edited = false, anonymous = false;
        var edits = resource.Elements(XName.Get("Edits", "https://warny.github.io/ImageCatalog/ns/manual/1.0/")).FirstOrDefault();
        if (edits != null)
        {
            try
            {
                using var payload = System.Text.Json.JsonDocument.Parse(edits.Value);
                var data = payload.RootElement;
                edited = data.GetProperty("Title").ValueKind != System.Text.Json.JsonValueKind.Null ||
                    data.GetProperty("Description").ValueKind != System.Text.Json.JsonValueKind.Null || data.GetProperty("Keywords").GetBoolean();
                anonymous = data.GetProperty("Regions").EnumerateArray().Any(r =>
                    r.GetProperty("Person").ValueKind == System.Text.Json.JsonValueKind.Null);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
            { edited = anonymous = null; }
        }
        return new(fields, warnings.Distinct().ToArray(), languages, keywords ?? [],
            resource.Elements(XName.Get("Analysis", "https://warny.github.io/ImageCatalog/ns/analysis/1.0/")).Any(), edited, anonymous);

        /// <summary>Retains the best localized scalar and reports conflicting duplicates.</summary>
        void Add(XName name, string raw, string? language = null)
        {
            if (!Names.TryGetValue(name, out var key)) return;
            var value = raw.Trim();
            if (value.Length == 0) return;
            language = string.IsNullOrWhiteSpace(language) ? null : language.Trim();
            bool retainLanguage = key is "Title" or "Description";
            bool isDefault = language?.Equals("x-default", StringComparison.OrdinalIgnoreCase) == true;
            if (retainLanguage && isDefault && !defaultTexts.TryAdd(key, value) && defaultTexts[key] != value)
                warnings.Add($"Propriété XMP en double : {Labels.GetValueOrDefault(key, key)}.");
            int rank = language?.Equals("fr-FR", StringComparison.OrdinalIgnoreCase) == true ? 0 :
                language?.Equals("fr", StringComparison.OrdinalIgnoreCase) == true ||
                language?.StartsWith("fr-", StringComparison.OrdinalIgnoreCase) == true ? 1 :
                language?.Equals("x-default", StringComparison.OrdinalIgnoreCase) == true ? 2 : 3;
            if (!fields.TryGetValue(key, out var previous) || rank < localized[key])
            {
                fields[key] = value;
                localized[key] = rank;
                if (retainLanguage)
                {
                    if (language is not null) selectedLanguages[key] = isDefault ? "x-default" : language;
                    else selectedLanguages.Remove(key);
                }
            }
            else if (value != previous && rank == localized[key])
                warnings.Add($"Propriété XMP en double : {Labels.GetValueOrDefault(key, key)}.");
        }
    }

    private static readonly Dictionary<string, string> Labels = new()
    {
        ["Title"] = "titre", ["Description"] = "description", ["Keywords"] = "mots-clés"
    };

    /// <summary>Maps qualified names and well-defined vendor aliases to consultation field identifiers.</summary>
    private static IReadOnlyDictionary<XName, string> PropertyNames()
    {
        var names = new Dictionary<XName, string>();
        Map("http://iptc.org/std/Iptc4xmpExt/2008-02-29/", "PersonInImage:People");
        Map("http://purl.org/dc/elements/1.1/", "title:Title description:Description subject:Keywords creator:Author rights:Copyright");
        Map("http://ns.adobe.com/tiff/1.0/", "Make Model Orientation Software ImageWidth:DeclaredWidth ImageLength:DeclaredHeight Copyright");
        Map("http://ns.adobe.com/exif/1.0/", "DateTimeOriginal FocalLength FNumber:Aperture ExposureTime ISOSpeedRatings:Iso PhotographicSensitivity:Iso PixelXDimension:DeclaredWidth PixelYDimension:DeclaredHeight GPSLatitude GPSLatitudeRef GPSLongitude GPSLongitudeRef GPSAltitude GPSAltitudeRef ImageNumber:Sequence SequenceNumber:Sequence");
        Map("http://cipa.jp/exif/1.0/", "LensModel LensSerialNumber LensConstruction:LensModel PhotographicSensitivity:Iso");
        Map("http://ns.adobe.com/exif/1.0/aux/", "Lens:LensModel LensSerialNumber ImageNumber:Sequence");
        Map("http://ns.adobe.com/xap/1.0/", "Rating MetadataDate ModifyDate CreatorTool:Software");
        Map("http://ns.adobe.com/photoshop/1.0/", "City State Country Headline:Caption");
        Map("http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/", "Location");
        Map("http://ns.adobe.com/xap/1.0/rights/", "UsageTerms");
        return names;

        /// <summary>Adds whitespace-delimited property aliases for a namespace.</summary>
        void Map(XNamespace space, string entries)
        {
            foreach (var entry in entries.Split(' '))
            {
                var parts = entry.Split(':');
                names.Add(space + parts[0], parts[^1]);
            }
        }
    }
}
