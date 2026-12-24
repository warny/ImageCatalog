using ImageCatalog.Core;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace ImageCatalog.Formats;

public sealed partial class XmpFaceCache
{
    /// <summary>Holds the captured inputs of one identity projection.</summary>
    private sealed record NameRequest(string Owner, string Image, SourceStamp Stamp, int Orientation, PhotoFaceDetection? Detection,
        XmpIdentity[] Names, bool Identifiers, bool PublicIds, string? ContentHash, XmpNameChanges Changes);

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
        var exif = exists || edit != null ? null : await ReadInitialMetadataAsync(image, token);
        if (exists) Interlocked.Increment(ref reads);
        var request = new NameRequest(Convert.ToHexString(SHA256.HashData(catalog.ToByteArray())), image, stamp, orientation,
            detection, names, identifiers, publicIds, contentHash, changes);
        return await XmpSidecarWriter.UpdateAsync(path, (resources, target, found) =>
        {
            RequireSingleSubject(resources, target);
            if (found != exists) throw new IOException("Compagnon modifié.");
            changes.Exists = found;
            MergeNames(request, exif, resources, target);
        }, () =>
        {
            verify();
            if (SourceStamp.Read(image) != stamp || ResolveForWrite(image) != path || File.Exists(path) != exists)
                throw new IOException("Source ou compagnon modifié.");
            token.ThrowIfCancellationRequested();
        }, token, simulate, contentHash is { Length: > 0 } ? () => VerifyContentAsync(request, token) : null, expected: edit?.Before.Bytes);
    }

    /// <summary>Reads the EXIF values that initialize a new companion.</summary>
    private async Task<ExifData?> ReadInitialMetadataAsync(string image, CancellationToken token)
    {
        if (Path.GetExtension(image).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png")
            Interlocked.Increment(ref originalOpensForSave);
        return await new ImageFileFactory(new XmpSidecarWriter(appendExtension)).Open(image).ReadExifAsync(token);
    }

    /// <summary>Reads the source once, only when publication is necessary, after preparation.</summary>
    private async Task VerifyContentAsync(NameRequest request, CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        using var original = File.OpenRead(request.Image);
        Interlocked.Increment(ref originalOpensForSave);
        var hash = await SHA256.HashDataAsync(original, token);
        request.Changes.HashBytes = original.Position;
        request.Changes.HashMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (Convert.ToHexString(hash) != request.ContentHash)
            throw new IOException("Empreinte de la source modifiée.");
    }

    /// <summary>Rejects projections attached to another RDF subject of the same document.</summary>
    private static void RequireSingleSubject(IReadOnlyList<XElement> resources, XElement target)
    {
        if (target.Parent!.Elements(Rdf + "Description").Except(resources).SelectMany(PropertyNames)
            .Any(name => name == People || name == Details || IsPublication(name) || name == Mwg + "Regions" || name == Ic + "Detection"))
            throw new InvalidDataException("Plusieurs sujets RDF possibles pour la projection.");
    }

    /// <summary>Applies the optional manual edit and the authorized identities to one document.</summary>
    private void MergeNames(NameRequest request, ExifData? exif, IReadOnlyList<XElement> resources, XElement target)
    {
        var changes = request.Changes;
        var edit = changes.Edit;
        if (!changes.Exists && edit != null)
            Original(request.Image, request.Stamp).Merge(resources, target, Metadata.RestoreMode.Complete, []);
        var corrections = edit == null ? ReadCorrections(resources, request.Stamp) : null;
        var old = Previous(resources);
        if (edit is { PublishPeople: false } || request.Names.Length == 0 && old == null)
        {
            if (edit == null) return;
            ApplyManual(resources, target, edit, request.ContentHash!);
            PrefixProperties(resources);
            return;
        }
        if (old != null && old.Owner != request.Owner)
            throw new InvalidDataException("Annotations d’un autre catalogue.");
        if (!changes.Exists) XmpSidecarWriter.AddInitialMetadata(target, exif);
        if (request.Names.Any(name => name.Occurrence != null)) EnsureDetection(request, resources, target);
        new NameReconciliation(request, old, resources, target).Apply();
        if (edit != null) ApplyManual(resources, target, edit, request.ContentHash!);
        else if (corrections != null) RefreshManual(resources, target, request.Stamp, corrections);
        if (request.PublicIds || changes.Added + changes.Removed + changes.Replaced > 0) PrefixProperties(resources);
    }

    /// <summary>Writes the catalog detection when it is absent, or requires the stored one to be identical.</summary>
    private void EnsureDetection(NameRequest request, IReadOnlyList<XElement> resources, XElement target)
    {
        if (request.Detection is not { } detection || detection.Stamp != request.Stamp || detection.Path != request.Image ||
            request.Orientation is < 1 or > 8 || detection.Occurrences.Count > MaximumFaces ||
            detection.Occurrences.Any(occurrence => occurrence.Id.StartsWith("catalog-", StringComparison.Ordinal)))
            throw new InvalidDataException("Détection non vérifiable.");
        var cache = ReadPayload(GetProperty(resources, Ic + "Detection"));
        if (cache == null && !detection.XmpDependent)
        {
            Interlocked.Increment(ref originalOpensForSave);
            var header = PhotoTechnicalMetadata.Read(request.Image);
            if (header.Width != detection.Width || header.Height != detection.Height || (header.Orientation ?? 1) != request.Orientation)
                throw new InvalidDataException("Géométrie de la source incompatible.");
            Merge(resources, target, detection, request.Orientation);
            return;
        }
        if (cache == null || !IsSameDetection(cache, detection, request.Orientation))
            throw new InvalidDataException("Détection XMP différente du catalogue.");
        ValidateProjection(detection, request.Orientation, detection.Occurrences.Select(WriteFace).ToArray(), GetProperty(resources, Mwg + "Regions"));
    }

    /// <summary>Compares every technical attribute and face with the catalog detection.</summary>
    private static bool IsSameDetection(XElement cache, PhotoFaceDetection detection, int orientation) =>
        (string?)cache.Attribute("version") == "1" && (string?)cache.Attribute("status") == "success" &&
        (int?)cache.Attribute("count") == detection.Occurrences.Count && cache.Elements().Count() == detection.Occurrences.Count &&
        (int?)cache.Attribute("orientation") == orientation &&
        (long?)cache.Attribute("length") == detection.Stamp.Length && (long?)cache.Attribute("modifiedUtcTicks") == detection.Stamp.ModifiedTicks &&
        (uint?)cache.Attribute("width") == detection.Width && (uint?)cache.Attribute("height") == detection.Height &&
        (string?)cache.Attribute("detector") == detection.Detector &&
        (string?)cache.Attribute("inferenceVersion") == detection.InferenceVersion?.ToString("N") &&
        cache.Elements().Select(entry => new FaceOccurrence(Id(entry), ReadFace(entry))).OrderBy(face => face.Id, StringComparer.Ordinal)
            .SequenceEqual(detection.Occurrences.OrderBy(face => face.Id, StringComparer.Ordinal));

    /// <summary>Reconciles owned literals and leaves external values (even equal ones) unclaimed.</summary>
    private sealed class NameReconciliation(NameRequest request, Publication? old, IReadOnlyList<XElement> resources, XElement target)
    {
        private readonly XmpNameChanges changes = request.Changes;
        private readonly List<string> managed = [];
        private readonly Dictionary<string, string> owned = [], geometry = [];

        /// <summary>Updates the list, the regions, the person details and finally the ownership record.</summary>
        public void Apply()
        {
            ReconcileList();
            var regions = GetProperty(resources, Mwg + "Regions");
            var index = IndexRegions(regions);
            ReconcileRegions(regions, index);
            if (changes.Conflicts.Count != 0) throw new InvalidDataException("Annotation externe modifiée.");
            var projection = UpdateDetails(resources, target, old, request.PublicIds, request.Names, managed, owned, index);
            if (changes.Edit == null && old?.PublicV2 is { } prior) RefreshEditorial(resources, target, prior, projection, changes);
            WriteOwnership(projection);
        }

        /// <summary>Withdraws obsolete owned names, then adds the missing ones to the IPTC list.</summary>
        private void ReconcileList()
        {
            var property = GetProperty(resources, People);
            var bag = property == null ? null : ReadBag(property);
            var wanted = request.Names.Select(name => name.Name).Distinct().Order(StringComparer.Ordinal).ToArray();
            foreach (var name in old?.Names ?? []) ReconcileOwnedName(bag, name, wanted);
            foreach (var name in wanted)
            {
                if (bag?.Elements().Any(item => item.Value == name) == true) continue;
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
            if (old?.Names.Length > 0 && property != null && bag is { HasElements: false } && IsPlain(property, bag)) property.Remove();
        }

        /// <summary>Accepts only an unqualified RDF bag of literals.</summary>
        private static XElement ReadBag(XElement property)
        {
            if (property.Elements().ToArray() is not [var bag] || bag.Name != Rdf + "Bag" ||
                bag.Elements().Any(item => item.Name != Rdf + "li" || item.HasElements))
                throw new InvalidDataException("Liste IPTC incompatible.");
            return bag;
        }

        /// <summary>Keeps or removes an owned name, or reports an external change.</summary>
        private void ReconcileOwnedName(XElement? bag, string name, string[] wanted)
        {
            var same = bag?.Elements().Where(item => item.Value == name).ToArray() ?? [];
            if (same is not [var entry] || entry.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration))
                changes.Conflicts.Add(new(request.Image, null, string.Join(", ", wanted), name,
                    string.Join(", ", bag?.Elements().Select(item => item.Value) ?? [])));
            else if (wanted.Contains(name)) managed.Add(name);
            else
            {
                entry.Remove();
                changes.Removed++;
            }
        }

        /// <summary>Checks that removing an empty property loses neither qualifiers nor foreign content.</summary>
        private static bool IsPlain(XElement property, XElement bag) =>
            property.DescendantsAndSelf().Attributes().All(attribute => attribute.IsNamespaceDeclaration) &&
            property.DescendantNodes().All(node => node == bag || node is XText text && string.IsNullOrWhiteSpace(text.Value));

        /// <summary>Indexes the identified regions and rejects ambiguous containers.</summary>
        private Dictionary<string, XElement> IndexRegions(XElement? regions)
        {
            Dictionary<string, XElement> index = [];
            if (regions == null) return index;
            var lists = Resource(regions).Elements(Mwg + "RegionList").ToArray();
            foreach (var region in lists.Elements(Rdf + "Bag").Elements(Rdf + "li"))
                if (OccurrenceId(region) is { } occurrence && !index.TryAdd(occurrence, region))
                    throw new InvalidDataException("Identifiant de région dupliqué.");
            if (old?.Regions.Count > 0 && (lists is not [var list] ||
                list.Elements().ToArray() is not [var container] || container.Name != Rdf + "Bag"))
                throw new InvalidDataException("Liste de régions ambiguë.");
            return index;
        }

        /// <summary>Visits every requested or previously owned occurrence in a stable order.</summary>
        private void ReconcileRegions(XElement? regions, Dictionary<string, XElement> index)
        {
            var requested = request.Names.Where(name => name.Occurrence != null).ToDictionary(name => name.Occurrence!, name => name.Name);
            var reference = new Lazy<XElement?>(() => ReadPayload(GetProperty(resources, Ic + "Detection")));
            foreach (string id in requested.Keys.Union(old?.Regions.Keys.AsEnumerable() ?? []).Order(StringComparer.Ordinal))
            {
                var next = requested.GetValueOrDefault(id);
                if (index.TryGetValue(id, out var item)) ReconcileRegion(regions!, item, id, next, reference);
                else if (next != null) throw new InvalidDataException("Occurrence XMP absente.");
            }
        }

        /// <summary>Changes a region name only while its last owned value and geometry are intact.</summary>
        private void ReconcileRegion(XElement regions, XElement item, string id, string? next, Lazy<XElement?> reference)
        {
            var previous = old?.Regions.GetValueOrDefault(id);
            var node = Resource(item);
            var key = Mwg + "Name";
            var actual = Literal(node, key);
            if (actual != previous)
            {
                if (actual != next || previous != null)
                    changes.Conflicts.Add(new(request.Image, id, next, previous, actual));
                return;
            }
            bool obsolete = previous != null && CheckGeometry(reference.Value, regions, item, old!, id);
            if (next != null)
            {
                owned.Add(id, next);
                geometry.Add(id, GeometryKey(regions, item));
            }
            if (next == actual) return;
            if (actual == null) changes.Added++;
            else if (next == null) changes.Removed++;
            else changes.Replaced++;
            if (node.Attribute(key) != null) node.SetAttributeValue(key, next);
            else node.SetElementValue(key, next);
            if (obsolete && next == null && IsReplaceable(item)) item.Remove();
        }

        /// <summary>Stores the exact values owned by this catalog, or removes an empty record.</summary>
        private void WriteOwnership(PublicProjection? projection)
        {
            var entry = GetProperty(resources, Ledger);
            if (managed.Count == 0 && owned.Count == 0)
            {
                entry?.Remove();
                return;
            }
            var links = request.Identifiers ? request.Names.Where(name =>
                managed.Contains(name.Name) || name.Occurrence != null && owned.ContainsKey(name.Occurrence)).ToArray() : null;
            var json = JsonSerializer.Serialize(new Publication(request.Owner, managed.Order(StringComparer.Ordinal).ToArray(),
                owned, links, geometry, projection));
            if (entry == null) target.Add(new XElement(Ledger, json));
            else if (entry.Value != json) entry.Value = json;
        }
    }
}
