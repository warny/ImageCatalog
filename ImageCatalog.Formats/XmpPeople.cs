using ImageCatalog.Core;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace ImageCatalog.Formats;

/// <summary>A permitted identity, optionally bound to a persistent MWG occurrence.</summary>
public sealed record XmpIdentity(string Name, string? Occurrence, Guid Person, Guid Association);

/// <summary>Private diagnostic, deliberately excluded from shareable reports.</summary>
public sealed record XmpNameConflict(string Photo, string? Occurrence, string? Requested, string? Previous, string? Actual);

/// <summary>Counts differences in the standard fields of a single document.</summary>
public sealed class XmpNameChanges
{
    internal ManualEdit? Edit { get; init; }
    public int Added, Removed, Replaced;
    public bool Exists, ReanalysisRequired;
    public long HashBytes;
    public double HashMilliseconds;
    public List<XmpNameConflict> Conflicts { get; } = [];
}

public sealed partial class XmpFaceCache
{
    private static readonly XName People = XNamespace.Get("http://iptc.org/std/Iptc4xmpExt/2008-02-29/") + "PersonInImage";
    private static readonly XName Ledger = XNamespace.Get("https://warny.github.io/ImageCatalog/ns/people/1.0/") + "Publication";

    /// <summary>Records only values added by this catalog, never borrowed external annotations.</summary>
    private sealed record Publication(string Owner, string[] Names, Dictionary<string, string> Regions, XmpIdentity[]? Links,
        Dictionary<string, string>? Geometry = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        PublicProjection? PublicV2 = null);

    private static readonly JsonSerializerOptions Strict = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 5
    };

    /// <summary>Accepts the same persistent identifier alphabet as FaceOccurrence.</summary>
    private static bool ValidId(string id) => id is { Length: > 0 and <= 128 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '+' or '.' or '_');

    /// <summary>Checks canonical SHA-256 text without treating it as authentication.</summary>
    private static bool Digest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);

    /// <summary>Checks optional internal links against all explicitly managed values.</summary>
    private static bool ValidLinks(Publication data)
    {
        if (data.Links is not { } links) return true;
        HashSet<Guid> associations = [];
        HashSet<string> faces = [], names = [];
        Dictionary<Guid, string> persons = [];
        foreach (var link in links)
        {
            if (link == null || string.IsNullOrWhiteSpace(link.Name) || link.Person == Guid.Empty ||
                link.Association == Guid.Empty || !associations.Add(link.Association) ||
                persons.TryGetValue(link.Person, out var other) && other != link.Name) return false;
            persons[link.Person] = link.Name;
            names.Add(link.Name);
            if (link.Occurrence is { } id)
            {
                if (!ValidId(id) || !faces.Add(id)) return false;
                if (data.Regions.TryGetValue(id, out var managed))
                {
                    if (managed != link.Name) return false;
                    continue;
                }
            }
            if (!data.Names.Contains(link.Name)) return false;
        }
        return data.Names.All(names.Contains) && data.Regions.Keys.All(faces.Contains);
    }

    /// <summary>Uses explicit RDF prefixes for tools that do not recognize default namespaces on structures.</summary>
    private static void PrefixProperties(IReadOnlyList<XElement> resources)
    {
        (string Prefix, XNamespace Ns)[] bindings = [("mwg-rs", Mwg), ("stArea", Area), ("stDim", Dimensions),
            ("ic", Ic), ("icp", Ledger.Namespace), ("Iptc4xmpExt", People.Namespace)];
        foreach (var resource in resources)
        {
            var fields = resource.Elements().Where(e => e.Name == People || e.Name == Details || e.Name == Ledger ||
                e.Name == Mwg + "Regions" || e.Name == Ic + "Detection").DescendantsAndSelf().ToArray();
            foreach (var (prefix, ns) in bindings)
            {
                if (!fields.Any(e => e.Name.Namespace == ns)) continue;
                if (resource.GetNamespaceOfPrefix(prefix) is { } bound && bound != ns) continue;
                if (resource.GetNamespaceOfPrefix(prefix) == null) resource.SetAttributeValue(XNamespace.Xmlns + prefix, ns);
                foreach (var element in fields.Where(e => e.Name.Namespace == ns && (string?)e.Attribute("xmlns") == ns.NamespaceName))
                    element.Attribute("xmlns")!.Remove();
            }
        }
    }

    /// <summary>Reads a simple RDF literal without accepting competing forms or losing qualifiers.</summary>
    private static string? Literal(XElement node, XName key)
    {
        if (node.Attribute(key) is { } attribute && !node.Elements(key).Any()) return attribute.Value;
        var element = GetProperty([node], key);
        if (element != null && (element.HasElements || element.Attributes().Any(a => !a.IsNamespaceDeclaration)))
            throw new InvalidDataException("Propriété nominative qualifiée.");
        return element?.Value;
    }

    /// <summary>Enumerates both simple compact properties and expanded RDF properties.</summary>
    private static IEnumerable<XName> PropertyNames(XElement resource) =>
        resource.Elements().Select(e => e.Name).Concat(resource.Attributes().Where(a => !a.IsNamespaceDeclaration).Select(a => a.Name));

    /// <summary>Recognizes publication ownership even for an unsupported namespace version.</summary>
    private static bool IsPublication(XName name) => name.LocalName == "Publication" &&
        name.NamespaceName.StartsWith("https://warny.github.io/ImageCatalog/ns/people/", StringComparison.Ordinal);

    /// <summary>Rejects incomplete or unrecognized ownership records before any change.</summary>
    private static Publication? Previous(IReadOnlyList<XElement> resources)
    {
        if (resources.SelectMany(PropertyNames).Any(name => name != Ledger && IsPublication(name)))
            throw new InvalidDataException("Provenance XMP de version inconnue.");
        if (GetProperty(resources, Ledger) is not { } entry) return null;
        Publication? data;
        try
        {
            string json = Literal(entry.Parent!, Ledger)!;
            data = JsonSerializer.Deserialize<Publication>(json, Strict);
            if (data?.Geometry == null)
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("Geometry", out _))
                    throw new JsonException();
            }
        }
        catch (JsonException ex) { throw new InvalidDataException("Provenance XMP ambiguë ou incompatible.", ex); }
        if (data is not { Names: not null, Regions: not null } || !Digest(data.Owner) ||
            data.Names.Length + data.Regions.Count == 0 || data.Regions.Count > MaximumFaces ||
            data.Names.Any(string.IsNullOrWhiteSpace) || data.Names.Distinct().Count() != data.Names.Length ||
            data.Regions.Any(pair => !ValidId(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)) ||
            data.Geometry is { } geometry && (geometry.Count != data.Regions.Count ||
                geometry.Any(pair => !data.Regions.ContainsKey(pair.Key) || !Digest(pair.Value))) || !ValidLinks(data))
            throw new InvalidDataException("Provenance XMP invalide.");
        return data;
    }

    /// <summary>Projects small display fields without importing identities or exposing private identifiers.</summary>
    internal static void ReadNames(XElement[] resources, Dictionary<string, string> fields, List<string> warnings)
    {
        try
        {
            Publication? old = null;
            bool invalid = false;
            try { old = Previous(resources); }
            catch (InvalidDataException)
            {
                warnings.Add("Provenance XMP invalide.");
                invalid = true;
            }
            var regions = GetProperty(resources, Mwg + "Regions");
            if (regions == null) return;
            List<string> labels = [];
            foreach (var item in Resource(regions).Elements(Mwg + "RegionList").Elements(Rdf + "Bag").Elements(Rdf + "li"))
            {
                var node = Resource(item);
                if (Literal(node, Mwg + "Type") != "Face" || Literal(node, Mwg + "Name") is not { } name) continue;
                string origin = invalid ? "provenance invalide" : "externe ou non attribué";
                if (OccurrenceId(item) is { } id && old?.Regions.GetValueOrDefault(id) == name)
                {
                    origin = "ImageCatalog, ancienne publication sans empreinte";
                    if (old.Geometry != null)
                    {
                        try
                        {
                            origin = old.Geometry[id] == GeometryKey(regions, item)
                                ? "ImageCatalog" : "géométrie modifiée";
                        }
                        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or FormatException or OverflowException)
                        { origin = "géométrie non vérifiable"; }
                    }
                }
                labels.Add($"{name} ({origin})");
            }
            if (labels.Count > 0) fields["NamedRegions"] = string.Join(", ", labels);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        { warnings.Add("Provenance ou régions XMP illisibles."); }
    }

    /// <summary>Projects identities under the shared writer lock, without touching the original image.</summary>
    public async Task<SidecarWriteResult> SyncNamesAsync(Guid catalog, string image, SourceStamp stamp, int orientation,
        PhotoFaceDetection? detection, XmpIdentity[] names, bool identifiers, bool simulate,
        XmpNameChanges changes, Action verify, CancellationToken token, string? contentHash = null, bool publicIds = false)
    {
        token.ThrowIfCancellationRequested();
        if (!IsOriginal(image) || !Path.IsPathFullyQualified(image)) throw new InvalidDataException("Original non pris en charge.");
        EnsureNoLinks(image, null);
        string path = ResolveForWrite(image);
        bool exists = File.Exists(path);
        if (SourceStamp.Read(image) != stamp) throw new IOException("Source modifiée.");
        var edit = changes.Edit;
        if (edit != null && (edit.Before.Companion != path || exists != (edit.Before.Bytes != null)))
            throw new IOException("Compagnon modifié. Rechargez la photographie.");
        if (!exists && names.Length == 0 && edit == null)
        {
            verify();
            if (ResolveForWrite(image) != path || File.Exists(path)) throw new IOException("Compagnon apparu.");
            return new(false, null);
        }
        /// <summary>Reads the source once, only when publication is necessary, after preparation.</summary>
        async Task VerifyContent()
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            using var original = File.OpenRead(image);
            Interlocked.Increment(ref originalOpensForSave);
            var hash = await SHA256.HashDataAsync(original, token);
            changes.HashBytes = original.Position;
            changes.HashMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (Convert.ToHexString(hash) != contentHash)
                throw new IOException("Empreinte de la source modifiée.");
        }
        ExifData? exif = null;
        if (!exists && edit == null)
        {
            if (Path.GetExtension(image).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png")
                Interlocked.Increment(ref originalOpensForSave);
            exif = await new ImageFileFactory(new XmpSidecarWriter(appendExtension)).Open(image).ReadExifAsync(token);
        }
        if (exists) Interlocked.Increment(ref reads);
        string owner = Convert.ToHexString(SHA256.HashData(catalog.ToByteArray()));
        return await XmpSidecarWriter.UpdateAsync(path, (resources, target, found) =>
        {
            if (target.Parent!.Elements(Rdf + "Description").Except(resources).SelectMany(PropertyNames)
                .Any(name => name == People || name == Details || IsPublication(name) || name == Mwg + "Regions" || name == Ic + "Detection"))
                throw new InvalidDataException("Plusieurs sujets RDF possibles pour la projection.");
            if (found != exists) throw new IOException("Compagnon modifié.");
            changes.Exists = found;
            if (!found && edit != null)
                Original(image, stamp).Merge(resources, target, Metadata.RestoreMode.Complete, []);
            var corrections = edit == null ? ReadCorrections(resources, stamp) : null;
            var old = Previous(resources);
            if (edit is { PublishPeople: false } || names.Length == 0 && old == null)
            {
                if (edit != null)
                {
                    ApplyManual(resources, target, edit, contentHash!);
                    PrefixProperties(resources);
                }
                return;
            }
            if (old != null && old.Owner != owner)
                throw new InvalidDataException("Annotations d’un autre catalogue.");
            if (!found) XmpSidecarWriter.AddInitialMetadata(target, exif);
            if (names.Any(n => n.Occurrence != null))
            {
                if (detection == null || detection.Stamp != stamp || detection.Path != image ||
                    orientation is < 1 or > 8 || detection.Occurrences.Count > MaximumFaces ||
                    detection.Occurrences.Any(o => o.Id.StartsWith("catalog-", StringComparison.Ordinal)))
                    throw new InvalidDataException("Détection non vérifiable.");
                var cache = ReadPayload(GetProperty(resources, Ic + "Detection"));
                if (cache == null && !detection.XmpDependent)
                {
                    Interlocked.Increment(ref originalOpensForSave);
                    var header = PhotoTechnicalMetadata.Read(image);
                    if (header.Width != detection.Width || header.Height != detection.Height || (header.Orientation ?? 1) != orientation)
                        throw new InvalidDataException("Géométrie de la source incompatible.");
                    Merge(resources, target, detection, orientation);
                }
                else
                {
                    if (cache == null || (string?)cache.Attribute("version") != "1" || (string?)cache.Attribute("status") != "success" ||
                        (int?)cache.Attribute("count") != detection.Occurrences.Count || cache.Elements().Count() != detection.Occurrences.Count ||
                        (int?)cache.Attribute("orientation") != orientation ||
                        (long?)cache.Attribute("length") != stamp.Length || (long?)cache.Attribute("modifiedUtcTicks") != stamp.ModifiedTicks ||
                        (uint?)cache.Attribute("width") != detection.Width || (uint?)cache.Attribute("height") != detection.Height ||
                        (string?)cache.Attribute("detector") != detection.Detector ||
                        (string?)cache.Attribute("inferenceVersion") != detection.InferenceVersion?.ToString("N") ||
                        !cache.Elements().Select(e => new FaceOccurrence(Id(e), ReadFace(e))).OrderBy(o => o.Id, StringComparer.Ordinal)
                            .SequenceEqual(detection.Occurrences.OrderBy(o => o.Id, StringComparer.Ordinal)))
                        throw new InvalidDataException("Détection XMP différente du catalogue.");
                    ValidateProjection(detection, orientation, detection.Occurrences.Select(WriteFace).ToArray(), GetProperty(resources, Mwg + "Regions"));
                }
            }
            Reconcile(resources, target, image, old, owner, names, identifiers, changes, publicIds);
            if (edit != null) ApplyManual(resources, target, edit, contentHash!);
            else if (corrections != null) RefreshManual(resources, target, stamp, corrections);
            if (publicIds || changes.Added + changes.Removed + changes.Replaced > 0) PrefixProperties(resources);
        }, () =>
        {
            verify();
            if (SourceStamp.Read(image) != stamp || ResolveForWrite(image) != path || File.Exists(path) != exists)
                throw new IOException("Source ou compagnon modifié.");
            token.ThrowIfCancellationRequested();
        }, token, simulate, contentHash is { Length: > 0 } ? VerifyContent : null, expected: edit?.Before.Bytes);
    }

    /// <summary>Fingerprints normalized MWG coordinates and pixel dimensions independently of RDF layout.</summary>
    private static string GeometryKey(XElement regions, XElement item)
    {
        var dimensions = Resource(Resource(regions).Elements(Mwg + "AppliedToDimensions").Single());
        var node = Resource(item);
        var area = Resource(node.Elements(Mwg + "Area").Single());
        if (Literal(node, Mwg + "Type") != "Face" || Literal(area, Area + "unit") != "normalized" ||
            Literal(dimensions, Dimensions + "unit") != "pixel") throw new InvalidDataException("Type ou unité MWG modifié.");
        string[] fields = ["w", "h", "x", "y", "w", "h"];
        var numbers = fields.Select((key, i) => System.Xml.XmlConvert.ToDouble(
            (i < 2 ? Literal(dimensions, Dimensions + key) : Literal(area, Area + key)) ?? "")).ToArray();
        if (!numbers.All(double.IsFinite)) throw new InvalidDataException("Coordonnées MWG invalides.");
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(numbers)));
    }

    /// <summary>Requires the previous detection or a published geometry digest after cache rotation.</summary>
    private static bool CheckGeometry(XElement? cache, XElement regions, XElement item, Publication old, string id)
    {
        try
        {
            if (cache == null || (string?)cache.Attribute("version") != "1" || (string?)cache.Attribute("status") != "success" ||
                (int?)cache.Attribute("orientation") is not int orientation || orientation is < 1 or > 8 ||
                (int?)cache.Attribute("count") != cache.Elements().Count() || cache.Elements().Count() > MaximumFaces ||
                (uint?)cache.Attribute("width") is not > 0 || (uint?)cache.Attribute("height") is not > 0)
                throw new InvalidDataException("Cache de référence absent ou invalide.");
            if (string.IsNullOrWhiteSpace((string?)cache.Attribute("detector")) ||
                (long?)cache.Attribute("length") is not >= 0 || (long?)cache.Attribute("modifiedUtcTicks") is not >= 0 ||
                cache.Elements().Select(Id).Distinct().Count() != cache.Elements().Count())
                throw new InvalidDataException("Cache de référence ambigu.");
            var face = cache.Elements().SingleOrDefault(e => Id(e) == id);
            if (old.Geometry?.GetValueOrDefault(id) is { } hash && GeometryKey(regions, item) != hash)
                throw new InvalidDataException("Géométrie MWG modifiée.");
            if (face == null && old.Geometry != null) return true;
            _ = RegionBag(regions, StoredDimensions((uint)cache.Attribute("width")!, (uint)cache.Attribute("height")!, orientation));
            if (face == null || !Matches(Region(ReadFace(face), orientation, id), item))
                throw new InvalidDataException("Région MWG déplacée ou référence perdue.");
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException or OverflowException)
        { throw new InvalidDataException("Géométrie MWG ambiguë.", ex); }
    }

    /// <summary>Reconciles owned literals and leaves external values (even equal ones) unclaimed.</summary>
    private static void Reconcile(IReadOnlyList<XElement> resources, XElement target, string image, Publication? old,
        string owner, XmpIdentity[] names, bool identifiers, XmpNameChanges changes, bool publicIds)
    {
        var property = GetProperty(resources, People);
        XElement? bag = null;
        if (property != null)
        {
            if (property.Elements().ToArray() is not [var array] || array.Name != Rdf + "Bag" ||
                array.Elements().Any(v => v.Name != Rdf + "li" || v.HasElements))
                throw new InvalidDataException("Liste IPTC incompatible.");
            bag = array;
        }
        var wanted = names.Select(n => n.Name).Distinct().Order(StringComparer.Ordinal).ToArray();
        List<string> managed = [];
        foreach (var name in old?.Names ?? [])
        {
            var same = bag?.Elements().Where(e => e.Value == name).ToArray() ?? [];
            if (same is not [var item] || item.Attributes().Any(a => !a.IsNamespaceDeclaration))
            {
                changes.Conflicts.Add(new(image, null, string.Join(", ", wanted), name, string.Join(", ", bag?.Elements().Select(e => e.Value) ?? [])));
                continue;
            }
            if (wanted.Contains(name)) managed.Add(name);
            else { item.Remove(); changes.Removed++; }
        }
        foreach (var name in wanted)
        {
            if (bag?.Elements().Any(e => e.Value == name) == true) continue;
            if (bag == null)
            {
                bag = new XElement(Rdf + "Bag");
                target.Add(new XElement(People, bag));
            }
            bag.Add(new XElement(Rdf + "li", name));
            managed.Add(name);
            changes.Added++;
        }
        // Some readers expose indentation as a person when the last item leaves an empty bag.
        if (old?.Names.Length > 0 && property != null && bag is { HasElements: false } &&
            property.DescendantsAndSelf().Attributes().All(a => a.IsNamespaceDeclaration) &&
            property.DescendantNodes().All(n => n == bag || n is XText text && string.IsNullOrWhiteSpace(text.Value)))
            property.Remove();

        var requested = names.Where(n => n.Occurrence != null).ToDictionary(n => n.Occurrence!, n => n.Name);
        Dictionary<string, string> owned = [];
        var regions = GetProperty(resources, Mwg + "Regions");
        var items = regions == null ? [] : Resource(regions).Elements(Mwg + "RegionList").Elements(Rdf + "Bag").Elements(Rdf + "li").ToArray();
        Dictionary<string, XElement> index = [];
        foreach (var region in items)
            if (OccurrenceId(region) is { } occurrence && !index.TryAdd(occurrence, region))
                throw new InvalidDataException("Identifiant de région dupliqué.");
        if (regions != null && old?.Regions.Count > 0 &&
            (Resource(regions).Elements(Mwg + "RegionList").ToArray() is not [var list] ||
             list.Elements().ToArray() is not [var container] || container.Name != Rdf + "Bag"))
            throw new InvalidDataException("Liste de régions ambiguë.");
        XElement? reference = null;
        Dictionary<string, string> geometry = [];
        foreach (string id in requested.Keys.Union(old?.Regions.Keys.AsEnumerable() ?? []).Order(StringComparer.Ordinal))
        {
            var previous = old?.Regions.GetValueOrDefault(id);
            var next = requested.GetValueOrDefault(id);
            if (!index.TryGetValue(id, out var item))
            {
                if (next != null) throw new InvalidDataException("Occurrence XMP absente.");
                continue;
            }
            var node = Resource(item);
            var key = Mwg + "Name";
            var actual = Literal(node, key);
            if (actual != previous)
            {
                if (actual != next || previous != null)
                    changes.Conflicts.Add(new(image, id, next, previous, actual));
                continue;
            }
            bool obsolete = previous != null && CheckGeometry(reference ??= ReadPayload(GetProperty(resources, Ic + "Detection")),
                regions!, item, old!, id);
            if (next != null)
            {
                owned.Add(id, next);
                geometry.Add(id, GeometryKey(regions!, item));
            }
            if (next == actual) continue;
            if (actual == null) changes.Added++;
            else if (next == null) changes.Removed++;
            else changes.Replaced++;
            if (node.Attribute(key) != null) node.SetAttributeValue(key, next);
            else node.SetElementValue(key, next);
            if (obsolete && next == null && IsReplaceable(item)) item.Remove();
        }
        if (changes.Conflicts.Count != 0) throw new InvalidDataException("Annotation externe modifiée.");
        var projection = UpdateDetails(resources, target, old, publicIds, names, managed, owned, index);
        if (changes.Edit == null && old?.PublicV2 is { } prior) RefreshEditorial(resources, target, prior, projection, changes);
        var entry = GetProperty(resources, Ledger);
        if (managed.Count == 0 && owned.Count == 0) { entry?.Remove(); return; }
        var json = JsonSerializer.Serialize(new Publication(owner, managed.Order(StringComparer.Ordinal).ToArray(), owned,
            identifiers ? names.Where(n => managed.Contains(n.Name) || n.Occurrence != null && owned.ContainsKey(n.Occurrence)).ToArray() : null, geometry, projection));
        if (entry == null) target.Add(new XElement(Ledger, json));
        else if (entry.Value != json) entry.Value = json;
    }
}
