using System.Text.Json;
using System.Xml.Linq;
using ImageCatalog.Core;
using ImageCatalog.Formats.Metadata;

namespace ImageCatalog.Formats;

/// <summary>A user-drawn box in the oriented image, independent of all detector versions.</summary>
public sealed record ManualRegion(Guid Id, FaceRectangle Bounds, string? Person = null);

/// <summary>Immutable open-time values used to detect changes and guard the shared writer.</summary>
public sealed record ManualSnapshot(string Path, string Companion, byte[]? Bytes, SourceStamp Stamp,
    PhotoTechnicalMetadata Header, string Title, string Description, string[] Keywords, ManualRegion[] Regions,
    SemanticPerson[] People, SemanticFace[] Faces, string[] RegionOnly, string[] Owned, string? Digest, ReferenceInput Input);

/// <summary>One explicit user submission, with final rather than additive keyword semantics.</summary>
public sealed record ManualEdit(ManualSnapshot Before, string Title, string Description, string[] Keywords,
    ManualRegion[] Regions, string[] RegionOnly, bool PublishPeople)
{
    /// <summary>Keeps the first spelling in editor order, using the shared comparison rule.</summary>
    public static string[] Terms(string text) => text.Split(['\r', '\n']).Select(t => t.Trim().Normalize())
        .Where(t => t.Length != 0).DistinctBy(XmpMerge.TermKey).ToArray();

    public bool Changed => Title != Before.Title || Description != Before.Description ||
        !Keywords.SequenceEqual(Before.Keywords) || !Regions.SequenceEqual(Before.Regions) || PublishPeople;
}

public sealed partial class XmpFaceCache
{
    private static readonly XNamespace ManualNs = "https://warny.github.io/ImageCatalog/ns/manual/1.0/";
    private static readonly XName Manual = ManualNs + "Edits";

    /// <summary>Records only user-owned fields and free regions, never synthetic inference results.</summary>
    private sealed record Corrections(string? Title, string? Description, bool Keywords, ManualRegion[] Regions,
        string[] RegionOnly, SourceStamp Stamp, int Orientation, string Digest = "", string Publication = "");

    /// <summary>Binds only protected values, leaving unrelated translations and properties editable elsewhere.</summary>
    private static string ManualKey(IReadOnlyList<XElement> nodes, Corrections edits) => Fingerprint(new
    {
        title = edits.Title == null ? null : Editorial(nodes.ToArray(), "title"),
        description = edits.Description == null ? null : Editorial(nodes.ToArray(), "description"),
        terms = edits.Keywords ? XmpMerge.Values(XmpMerge.Find(nodes, Dublin + "subject")) : null,
        labels = OwnedRegions(nodes).Select(i => (string?)Resource(i).Element(Mwg + "Name")),
        templates = edits with { Publication = "" }
    });

    /// <summary>Updates the ownership check following an intentional publication.</summary>
    private static void StoreCorrections(IReadOnlyList<XElement> nodes, XElement target, Corrections edits)
    {
        var json = JsonSerializer.Serialize(edits with { Publication = ManualKey(nodes, edits) });
        if (GetProperty(nodes, Manual) is { } entry) entry.Value = json;
        else target.Add(new XElement(Manual, json));
    }

    /// <summary>Returns isolated manual geometry to the gallery without invoking a detector or reading image pixels.</summary>
    public static ManualRegion[] ReadManualRegions(string path, SourceStamp stamp, byte[] bytes)
    {
        var nodes = XmpSidecarWriter.Parse(bytes, path).Descendants(Rdf + "RDF").Single().Elements(Rdf + "Description")
            .Where(e => (string?)e.Attribute(Rdf + "about") is null or "").ToArray();
        return ReadCorrections(nodes, stamp)?.Regions ?? [];
    }

    /// <summary>Validates ownership before replacing any existing MWG entry.</summary>
    private static Corrections? ReadCorrections(IReadOnlyList<XElement> nodes, SourceStamp stamp)
    {
        if (GetProperty(nodes, Manual) is not { } entry) return null;
        var data = JsonSerializer.Deserialize<Corrections>(entry.Value, Strict);
        if (data is not { Regions: not null, RegionOnly: not null, Orientation: >= 1 and <= 8 } ||
            data.Regions.Any(r => r == null || r.Id == Guid.Empty || r.Bounds == null) ||
            data.Regions.DistinctBy(r => r.Id).Count() != data.Regions.Length)
            throw new InvalidDataException("Annotations manuelles invalides.");
        if (data.Stamp != stamp)
            throw new IOException("Original remplacé. Vérifiez le compagnon et restaurez la version correspondante avant de modifier les zones.");
        if (data.Publication != ManualKey(nodes, data))
            throw new InvalidDataException("Correction manuelle modifiée à l’extérieur. Comparez le XMP avec sa sauvegarde.");
        var items = OwnedRegions(nodes);
        if (items.Length != data.Regions.Length) throw new InvalidDataException("Liste de zones modifiée extérieurement.");
        foreach (var region in data.Regions)
        {
            var item = items.SingleOrDefault(i => i.Descendants(ManualNs + "Id").Single().Value == region.Id.ToString("N"));
            if (item == null || !SameArea(RegionArea(region.Bounds, data.Orientation), Resource(item).Element(Mwg + "Area")) ||
                (string?)item.Descendants(PersonRef).SingleOrDefault() != region.Person)
                throw new InvalidDataException("Zone manuelle déplacée ou réaffectée à l’extérieur.");
        }
        return data;
    }

    /// <summary>Never adopts an anonymous third-party MWG entry by proximity.</summary>
    private static XElement[] OwnedRegions(IReadOnlyList<XElement> nodes) =>
        GetProperty(nodes, Mwg + "Regions")?.Descendants(Rdf + "li")
            .Where(item => item.Descendants(ManualNs + "Id").Any()).ToArray() ?? [];

    /// <summary>Opens the same verified public projection used by offline resolution.</summary>
    public async Task<ManualSnapshot> OpenManualAsync(string path, CancellationToken token)
    {
        var observation = await ObserveAsync(path, "", token, inspect: true, manualPreview: true);
        var input = observation.Input;
        var nodes = observation.Bytes == null ? [] : XmpSidecarWriter.Parse(observation.Bytes, observation.Path)
            .Descendants(Rdf + "RDF").Single().Elements(Rdf + "Description")
            .Where(e => e.Attribute(Rdf + "ID") == null && e.Attribute(Rdf + "nodeID") == null &&
                (string?)e.Attribute(Rdf + "about") is null or "").ToArray();
        var edits = ReadCorrections(nodes, input.Stamp);
        var old = observation.Old;
        var header = PhotoTechnicalMetadata.Read(path);
        if (edits is { Regions.Length: > 0 })
        {
            if (edits.Orientation != (header.Orientation ?? 1)) throw new InvalidDataException("Orientation de zone incompatible.");
            _ = RegionBag(GetProperty(nodes, Mwg + "Regions")!, StoredDimensions(header.Width, header.Height, edits.Orientation));
        }
        if (input.Stamp != SourceStamp.Read(path)) throw new IOException("Photo modifiée pendant l’ouverture.");
        return new(input.Path, observation.Path, observation.Bytes, input.Stamp, header,
            edits?.Title ?? (old?.Source?.OwnTitle != false ? old?.Text.Title : null) ??
                EditorialText.Template([new(observation.Before.Title ?? "")]),
            edits?.Description ?? (old?.Source?.OwnDescription != false ? old?.Text.Description : null) ??
                EditorialText.Template([new(observation.Before.Description ?? "")]),
            observation.Before.Terms, edits?.Regions ?? [], input.People, input.Faces, edits?.RegionOnly ?? [],
            Previous(nodes)?.PublicV2?.Persons.Keys.ToArray() ?? [], edits?.Digest, input);
    }

    /// <summary>Publishes the complete draft through the same gate, fences and atomic rename as R6a.</summary>
    public Task<SidecarWriteResult> SaveManualAsync(ManualEdit edit, Guid catalog, PhotoFaceDetection? detection,
        XmpIdentity[] names, string hash, CancellationToken token)
    {
        var snap = edit.Before;
        if (!edit.Changed) return Task.FromResult(new SidecarWriteResult(false, null));
        return SyncNamesAsync(catalog, snap.Path, snap.Stamp, snap.Header.Orientation ?? 1, detection, names,
            false, false, new() { Edit = edit }, () => { }, token, hash, true);
    }

    /// <summary>Edits only the default language; a cleared value never removes translations.</summary>
    private static void PutText(IReadOnlyList<XElement> nodes, XElement target, string field, string value)
    {
        if (value.Length != 0)
        {
            var property = new XElement(Dublin + field, new XElement(Rdf + "Alt",
                new XElement(Rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), value)));
            new XmpMerge(nodes, target, []).Apply(property, MergeAction.Replace, "x-default");
            return;
        }
        var original = GetProperty(nodes, Dublin + field);
        var alt = original?.Element(Rdf + "Alt");
        alt?.Elements(Rdf + "li").SingleOrDefault(i => (string?)i.Attribute(XNamespace.Xml + "lang") == "x-default")?.Remove();
        if (alt is { HasElements: false, HasAttributes: false } && !original!.HasAttributes) original.Remove();
    }

    /// <summary>Replaces simple keywords while refusing to discard structured RDF qualifiers.</summary>
    private static void PutTerms(IReadOnlyList<XElement> nodes, XElement target, string[] terms)
    {
        var name = Dublin + "subject";
        if (GetProperty(nodes, name) is { } existing)
        {
            if (existing.Elements().ToArray() is not [var bag] || bag.Name != Rdf + "Bag" ||
                bag.Elements().Any(i => i.Name != Rdf + "li" || i.HasElements || i.HasAttributes))
                throw new InvalidDataException("Mots-clés qualifiés ou structurés. Modification refusée.");
            bag.ReplaceNodes(terms.Select(term => new XElement(Rdf + "li", term)));
            if (terms.Length == 0 && !existing.HasAttributes && !bag.HasAttributes) existing.Remove();
        }
        else if (terms.Length != 0)
            new XmpMerge(nodes, target, []).Apply(XmpMerge.Array(name, "Bag", terms), MergeAction.Replace);
    }

    /// <summary>Clears detector-independent ownership only for explicitly changed fields.</summary>
    private static void ApplyManual(IReadOnlyList<XElement> nodes, XElement target, ManualEdit edit, string hash)
    {
        var snap = edit.Before;
        var prior = ReadCorrections(nodes, snap.Stamp);
        var title = Editorial(nodes.ToArray(), "title");
        var description = Editorial(nodes.ToArray(), "description");
        var property = GetProperty(nodes, Analysis);
        var old = property == null ? null : ReadAnalysis(property, title, description);
        var people = ExternalPeople(GetProperty(nodes, Details)).Persons;
        var projection = Previous(nodes)?.PublicV2;
        var faces = snap.Faces.Where(f => projection?.Faces.Any(pair => f.Uri.EndsWith(":" + pair.Key, StringComparison.Ordinal)
            && f.PersonUri == pair.Value) == true).ToArray();
        var refs = new PersonReferences(1, 1, people.Select(p => new SemanticPerson(p.Key, p.Value)).ToArray(), faces);
        var next = new Corrections(edit.Title != snap.Title ? edit.Title : prior?.Title,
            edit.Description != snap.Description ? edit.Description : prior?.Description,
            prior?.Keywords == true || !edit.Keywords.SequenceEqual(snap.Keywords), edit.Regions,
            edit.RegionOnly, snap.Stamp, snap.Header.Orientation ?? 1, hash);
        // Keep the original visual fingerprint. A changed projection makes the inference stale,
        // while its templates, generated terms and French rendering remain independently owned.
        if (next.Title != null) PutText(nodes, target, "title", refs.ResolveManual(next.Title));
        if (next.Description != null) PutText(nodes, target, "description", refs.ResolveManual(next.Description));
        if (!edit.Keywords.SequenceEqual(snap.Keywords)) PutTerms(nodes, target, edit.Keywords);
        if (!snap.Regions.SequenceEqual(edit.Regions) || edit.PublishPeople)
            WriteRegions(nodes, target, snap.Header, next, people);
        if (old != null)
        {
            if (edit.PublishPeople && old.ManagedTerms != null)
            {
                var targets = people.Keys.Concat(faces.Select(f => f.Uri)).ToHashSet();
                old = RefreshTerms(old, nodes, refs, targets);
            }
            UpdateOwnership(nodes, property!, old, next);
        }
        StoreCorrections(nodes, target, next);
    }

    /// <summary>Maintains the actual inference and its digest while relinquishing corrected properties.</summary>
    private static void UpdateOwnership(IReadOnlyList<XElement> nodes, XElement property, AnalysisRecord old, Corrections next)
    {
        var title = Editorial(nodes.ToArray(), "title");
        var description = Editorial(nodes.ToArray(), "description");
        var baseline = old.Source ?? new EditorialSource(null, null, [], old.Text.Keywords, "", new(),
            true, true, [], null, null);
        var source = baseline with
        {
            Title = next.Title != null ? title : baseline.Title,
            Description = next.Description != null ? description : baseline.Description,
            OwnTitle = next.Title == null && baseline.OwnTitle,
            OwnDescription = next.Description == null && baseline.OwnDescription,
            FixedTitle = next.Title != null ? title : baseline.FixedTitle,
            FixedDescription = next.Description != null ? description : baseline.FixedDescription
        };
        var terms = XmpMerge.Values(XmpMerge.Find(nodes, Dublin + "subject"));
        var managed = old.ManagedTerms?.Where(pair => terms.Contains(pair.Value)).ToDictionary();
        var updated = old with
        {
            Source = old.Source == null && next.Title == null && next.Description == null ? null : source,
            ManagedTerms = managed is { Count: > 0 } ? managed : null
        };
        property.Value = JsonSerializer.Serialize(updated with { Published = PublicationKey(updated, title, description) });
    }

    /// <summary>Re-resolves user templates and manual MWG names during an offline identity export.</summary>
    private static void RefreshManual(IReadOnlyList<XElement> nodes, XElement target, SourceStamp stamp, Corrections? verified = null)
    {
        if ((verified ?? ReadCorrections(nodes, stamp)) is not { } edits) return;
        var people = ExternalPeople(GetProperty(nodes, Details)).Persons;
        var faces = Previous(nodes)?.PublicV2?.Faces ?? [];
        var cache = ReadPayload(GetProperty(nodes, Ic + "Detection"));
        var version = (string?)cache?.Attribute("inferenceVersion");
        var boxes = cache?.Elements().ToDictionary(Id, e => ReadFace(e).Rectangle) ?? [];
        var refs = new PersonReferences(1, 1, people.Select(p => new SemanticPerson(p.Key, p.Value)).ToArray(),
            faces.Select(f => new SemanticFace($"urn:imagecatalog:face:{version}:{f.Key}", f.Value, boxes[f.Key])).ToArray());
        var property = GetProperty(nodes, Analysis);
        var old = property == null ? null : ReadAnalysis(property, Editorial(nodes.ToArray(), "title"), Editorial(nodes.ToArray(), "description"));
        // The catalogue has already reconciled generated fields before supplying verified edits.
        // A standalone refresh must also render each still-owned field and its exact managed terms.
        if (verified == null && old != null)
        {
            old = RefreshTerms(old, nodes, refs);
            if (edits.Title == null && old.Source?.OwnTitle != false)
                PutText(nodes, target, "title", refs.Resolve(old.Text.Title));
            if (edits.Description == null && old.Source?.OwnDescription != false)
                PutText(nodes, target, "description", refs.Resolve(old.Text.Description));
        }
        if (edits.Title != null) PutText(nodes, target, "title", refs.ResolveManual(edits.Title));
        if (edits.Description != null) PutText(nodes, target, "description", refs.ResolveManual(edits.Description));
        foreach (var item in OwnedRegions(nodes))
        {
            if (item.Descendants(PersonRef).SingleOrDefault() is not { } pointer) continue;
            if (!people.TryGetValue(pointer.Value, out string? name))
                throw new InvalidDataException("Désidentifiez la zone dans l’éditeur avant de retirer cette association.");
            if (Resource(item).Element(Mwg + "Name")?.Value != name) Resource(item).SetElementValue(Mwg + "Name", name);
        }
        StoreCorrections(nodes, target, edits);
        if (old != null) UpdateOwnership(nodes, property!, old, edits);
    }

    /// <summary>Rewrites only owned boxes, with no face type, detector version or score.</summary>
    private static void WriteRegions(IReadOnlyList<XElement> nodes, XElement target, PhotoTechnicalMetadata header,
        Corrections next, Dictionary<string, string> people)
    {
        var existing = OwnedRegions(nodes).ToDictionary(i => Guid.ParseExact(i.Descendants(ManualNs + "Id").Single().Value, "N"));
        foreach (var (id, item) in existing)
        {
            if (next.Regions.Any(box => box.Id == id)) continue;
            XName[] allowed = [Rdf + "li", Mwg + "Area", Mwg + "Name", Mwg + "Extensions", ManualNs + "Id",
                PersonRef, Area + "x", Area + "y", Area + "w", Area + "h", Area + "unit"];
            if (item.DescendantsAndSelf().Any(e => !allowed.Contains(e.Name) ||
                e.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name != Rdf + "parseType")))
                throw new InvalidDataException("La zone contient des propriétés externes à conserver.");
            item.Remove();
        }
        if (next.Regions.Length == 0) return;
        var dimensions = StoredDimensions(header.Width, header.Height, next.Orientation);
        var regions = GetProperty(nodes, Mwg + "Regions");
        if (regions == null)
        {
            regions = new XElement(Mwg + "Regions", new XAttribute(Rdf + "parseType", "Resource"),
                dimensions, new XElement(Mwg + "RegionList", new XElement(Rdf + "Bag")));
            target.Add(regions);
        }
        var bag = RegionBag(regions, dimensions);
        foreach (var box in next.Regions)
        {
            if (existing.TryGetValue(box.Id, out var previous))
            {
                var node = Resource(previous);
                var actual = Resource(node.Element(Mwg + "Area")!);
                foreach (var field in RegionArea(box.Bounds, next.Orientation).Elements())
                {
                    if (EquivalentValue(actual, field)) continue;
                    if (actual.Attribute(field.Name) is { } attribute) attribute.Value = field.Value;
                    else actual.SetElementValue(field.Name, field.Value);
                }
                Extensions(previous).SetElementValue(PersonRef, box.Person);
                node.SetElementValue(Mwg + "Name", box.Person == null ? null : people[box.Person]);
                continue;
            }
            var extension = new XElement(Mwg + "Extensions", new XAttribute(Rdf + "parseType", "Resource"),
                new XElement(ManualNs + "Id", box.Id.ToString("N")));
            var item = new XElement(Rdf + "li", new XAttribute(Rdf + "parseType", "Resource"),
                RegionArea(box.Bounds, next.Orientation), extension);
            if (box.Person != null)
            {
                if (!people.TryGetValue(box.Person, out var name)) throw new InvalidDataException("Identité de zone absente.");
                extension.Add(new XElement(PersonRef, box.Person));
                item.Add(new XElement(Mwg + "Name", name));
            }
            bag.Add(item);
        }
    }
}
