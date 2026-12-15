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
    public int Added, Removed, Replaced;
    public bool Exists;
    public List<XmpNameConflict> Conflicts { get; } = [];
}

public sealed partial class XmpFaceCache
{
    private static readonly XName People = XNamespace.Get("http://iptc.org/std/Iptc4xmpExt/2008-02-29/") + "PersonInImage";
    private static readonly XName Ledger = XNamespace.Get("https://warny.github.io/ImageCatalog/ns/people/1.0/") + "Publication";

    /// <summary>Records only values added by this catalog, never borrowed external annotations.</summary>
    private sealed record Publication(string Owner, string[] Names, Dictionary<string, string> Regions, XmpIdentity[]? Links);

    /// <summary>Uses explicit RDF prefixes for tools that do not recognize default namespaces on structures.</summary>
    private static void PrefixProperties(IReadOnlyList<XElement> resources)
    {
        (string Prefix, XNamespace Ns)[] bindings = [("mwg-rs", Mwg), ("stArea", Area), ("stDim", Dimensions),
            ("ic", Ic), ("icp", Ledger.Namespace), ("Iptc4xmpExt", People.Namespace)];
        foreach (var resource in resources)
        {
            var fields = resource.Elements().Where(e => e.Name == People || e.Name == Ledger ||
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

    /// <summary>Rejects incomplete or unrecognized ownership records before any change.</summary>
    private static Publication? Previous(IReadOnlyList<XElement> resources)
    {
        if (GetProperty(resources, Ledger) is not { } entry) return null;
        var data = JsonSerializer.Deserialize<Publication>(Literal(entry.Parent!, Ledger)!);
        if (data is not { Names: not null, Regions: not null, Owner.Length: 64 } ||
            data.Names.Any(string.IsNullOrWhiteSpace) || data.Names.Distinct().Count() != data.Names.Length ||
            data.Regions.Values.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Provenance XMP invalide.");
        return data;
    }

    /// <summary>Projects small display fields without importing identities or exposing private identifiers.</summary>
    internal static void ReadNames(XElement[] resources, Dictionary<string, string> fields, List<string> warnings)
    {
        try
        {
            var old = Previous(resources);
            var regions = GetProperty(resources, Mwg + "Regions");
            if (regions == null) return;
            List<string> labels = [];
            foreach (var item in Resource(regions).Elements(Mwg + "RegionList").Elements(Rdf + "Bag").Elements(Rdf + "li"))
            {
                var node = Resource(item);
                if (Literal(node, Mwg + "Type") != "Face" || Literal(node, Mwg + "Name") is not { } name) continue;
                bool managed = OccurrenceId(item) is { } id && old?.Regions.GetValueOrDefault(id) == name;
                labels.Add(name + (managed ? " (ImageCatalog)" : " (externe ou non attribué)"));
            }
            if (labels.Count > 0) fields["NamedRegions"] = string.Join(", ", labels);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        { warnings.Add("Provenance ou régions XMP illisibles."); }
    }

    /// <summary>Projects identities under the shared writer lock, without touching the original image.</summary>
    public async Task<SidecarWriteResult> SyncNamesAsync(Guid catalog, string image, SourceStamp stamp, int orientation,
        PhotoFaceDetection? detection, XmpIdentity[] names, bool identifiers, bool simulate,
        XmpNameChanges changes, Action verify, CancellationToken token, string? contentHash = null)
    {
        token.ThrowIfCancellationRequested();
        if (!IsOriginal(image) || !Path.IsPathFullyQualified(image)) throw new InvalidDataException("Original non pris en charge.");
        EnsureNoLinks(image, null);
        string path = ResolveForWrite(image);
        bool exists = File.Exists(path);
        if (SourceStamp.Read(image) != stamp) throw new IOException("Source modifiée.");
        if (!exists && names.Length == 0)
        {
            verify();
            if (ResolveForWrite(image) != path || File.Exists(path)) throw new IOException("Compagnon apparu.");
            return new(false, null);
        }
        if (contentHash is { Length: > 0 })
        {
            using var original = File.OpenRead(image);
            Interlocked.Increment(ref originalOpensForSave);
            if (Convert.ToHexString(await SHA256.HashDataAsync(original, token)) != contentHash)
                throw new IOException("Empreinte de la source modifiée.");
        }
        ExifData? exif = null;
        if (!exists)
        {
            if (Path.GetExtension(image).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png")
                Interlocked.Increment(ref originalOpensForSave);
            exif = await new ImageFileFactory(new XmpSidecarWriter(appendExtension)).Open(image).ReadExifAsync(token);
        }
        if (exists) Interlocked.Increment(ref reads);
        string owner = Convert.ToHexString(SHA256.HashData(catalog.ToByteArray()));
        return await XmpSidecarWriter.UpdateAsync(path, (resources, target, found) =>
        {
            if (target.Parent!.Elements(Rdf + "Description").Except(resources).Any(d =>
                d.Elements().Any(e => e.Name == People || e.Name == Ledger || e.Name == Mwg + "Regions" || e.Name == Ic + "Detection")))
                throw new InvalidDataException("Plusieurs sujets RDF possibles pour la projection.");
            if (found != exists) throw new IOException("Compagnon modifié.");
            changes.Exists = found;
            var old = Previous(resources);
            if (names.Length == 0 && old == null) return;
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
            Reconcile(resources, target, image, old, owner, names, identifiers, changes);
            if (changes.Added + changes.Removed + changes.Replaced > 0) PrefixProperties(resources);
        }, () =>
        {
            verify();
            if (SourceStamp.Read(image) != stamp || ResolveForWrite(image) != path || File.Exists(path) != exists)
                throw new IOException("Source ou compagnon modifié.");
            token.ThrowIfCancellationRequested();
        }, token, simulate);
    }

    /// <summary>Reconciles owned literals and leaves external values (even equal ones) unclaimed.</summary>
    private static void Reconcile(IReadOnlyList<XElement> resources, XElement target, string image, Publication? old,
        string owner, XmpIdentity[] names, bool identifiers, XmpNameChanges changes)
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
        var index = items.Where(i => OccurrenceId(i) != null).ToDictionary(i => OccurrenceId(i)!);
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
            if (next != null) owned.Add(id, next);
            if (next == actual) continue;
            if (actual == null) changes.Added++;
            else if (next == null) changes.Removed++;
            else changes.Replaced++;
            if (node.Attribute(key) != null) node.SetAttributeValue(key, next);
            else node.SetElementValue(key, next);
        }
        if (changes.Conflicts.Count != 0) throw new InvalidDataException("Annotation externe modifiée.");
        var entry = GetProperty(resources, Ledger);
        if (managed.Count == 0 && owned.Count == 0) { entry?.Remove(); return; }
        var json = JsonSerializer.Serialize(new Publication(owner, managed.Order(StringComparer.Ordinal).ToArray(), owned,
            identifiers ? names.Where(n => managed.Contains(n.Name) || n.Occurrence != null && owned.ContainsKey(n.Occurrence)).ToArray() : null));
        if (entry == null) target.Add(new XElement(Ledger, json));
        else if (entry.Value != json) entry.Value = json;
    }
}
