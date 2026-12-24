using System.Xml.Linq;

namespace ImageCatalog.Formats;

public sealed partial class XmpFaceCache
{
    private static readonly XName Details = People.Namespace + "PersonInImageWDetails";
    private static readonly XName PersonRef = Ledger.Namespace + "PersonRef";

    /// <summary>Records only public identity fields, independently of optional SQLite association diagnostics.</summary>
    private sealed record PublicProjection(Dictionary<string, string> Persons, Dictionary<string, string> Faces);

    /// <summary>Creates an IPTC Person Details resource with a multilingual name and an unordered URI list.</summary>
    private static XElement Detail(string uri, string name) =>
        new(Rdf + "li", new XAttribute(Rdf + "parseType", "Resource"),
            new XElement(People.Namespace + "PersonId", new XElement(Rdf + "Bag", new XElement(Rdf + "li", uri))),
            new XElement(People.Namespace + "PersonName", new XElement(Rdf + "Alt",
                new XElement(Rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), name))));

    /// <summary>Ignores indentation introduced by the XMP serializer on structured nodes only.</summary>
    private static bool SameDetail(XElement actual, XElement expected)
    {
        var copy = new XElement(actual);
        copy.DescendantNodes().OfType<XText>().Where(t => t.Parent!.HasElements && string.IsNullOrWhiteSpace(t.Value)).Remove();
        return XNode.DeepEquals(copy, expected);
    }

    /// <summary>Verifies the complete owned structure before allowing a change, including removal.</summary>
    private static void CheckDetails(Publication publication, XElement? property, Dictionary<string, XElement> index)
    {
        if (publication.PublicV2 is not { } projection) return;
        if (projection.Persons is not { Count: > 0 } || projection.Faces == null ||
            projection.Faces.Count != publication.Regions.Count ||
            property?.Elements().ToArray() is not [var bag] || bag.Name != Rdf + "Bag")
            throw new InvalidDataException("Projection IPTC incomplète.");
        foreach (var (uri, name) in projection.Persons)
        {
            if (!uri.StartsWith("urn:uuid:", StringComparison.Ordinal) || !Guid.TryParseExact(uri[9..], "D", out var id) ||
                id == Guid.Empty || string.IsNullOrWhiteSpace(name) ||
                !publication.Names.Contains(name) && !publication.Regions.ContainsValue(name))
                throw new InvalidDataException("Personne IPTC incohérente.");
            var matches = bag.Elements().Where(e => e.Descendants(People.Namespace + "PersonId")
                .Descendants(Rdf + "li").Any(li => li.Value == uri)).ToArray();
            if (matches is not [var match] || !SameDetail(match, Detail(uri, name)))
                throw new InvalidDataException("Identité IPTC modifiée extérieurement.");
        }
        foreach (var (id, uri) in projection.Faces)
        {
            if (!projection.Persons.TryGetValue(uri, out var name) || publication.Regions.GetValueOrDefault(id) != name ||
                !index.TryGetValue(id, out var region) || Literal(Extensions(region), PersonRef) != uri)
                throw new InvalidDataException("Lien personne-région incohérent.");
        }
    }

    /// <summary>Locates the single MWG extension resource of a managed occurrence.</summary>
    private static XElement Extensions(XElement item) => Resource(Resource(item).Elements(Mwg + "Extensions").Single());

    /// <summary>Maintains an opted-in projection and rejects ambiguous third-party ownership.</summary>
    private static PublicProjection? UpdateDetails(IReadOnlyList<XElement> resources, XElement target, Publication? old,
        bool requested, XmpIdentity[] names, List<string> managed, Dictionary<string, string> owned, Dictionary<string, XElement> index)
    {
        if (!requested && old?.PublicV2 == null) return null;
        var property = GetProperty(resources, Details);
        if (old != null) CheckDetails(old, property, index);
        var bag = property?.Element(Rdf + "Bag");
        if (property != null && (bag == null || property.Elements().Count() != 1))
            throw new InvalidDataException("Structure IPTC externe non prise en charge.");
        var previous = old?.PublicV2;
        var next = ProjectPeople(names.Where(n => managed.Contains(n.Name) || n.Occurrence != null && owned.ContainsKey(n.Occurrence)), owned);
        foreach (var (id, item) in index)
            LinkRegion(item, previous?.Faces.GetValueOrDefault(id), next.Faces.GetValueOrDefault(id));
        ReplacePeople(target, bag, previous, next);
        if (bag is { HasElements: false } && previous != null && bag.Attributes().All(a => a.IsNamespaceDeclaration) &&
            property!.Attributes().All(a => a.IsNamespaceDeclaration))
            property.Remove();
        return next.Persons.Count == 0 ? null : next;
    }

    /// <summary>Builds the public identities and rejects a person published under two names.</summary>
    private static PublicProjection ProjectPeople(IEnumerable<XmpIdentity> names, Dictionary<string, string> owned)
    {
        PublicProjection projection = new([], []);
        foreach (var n in names)
        {
            string uri = $"urn:uuid:{n.Person:D}";
            if (n.Person == Guid.Empty || !projection.Persons.TryAdd(uri, n.Name) && projection.Persons[uri] != n.Name)
                throw new InvalidDataException("Identité incohérente.");
            if (n.Occurrence is { } id && owned.ContainsKey(id)) projection.Faces.Add(id, uri);
        }
        return projection;
    }

    /// <summary>Updates a region link only when its current value is the previously published one.</summary>
    private static void LinkRegion(XElement item, string? previous, string? wanted)
    {
        var extensions = Extensions(item);
        if (previous == null && wanted == null) return;
        if (extensions.Attribute(PersonRef) != null || Literal(extensions, PersonRef) != previous ||
            extensions.Element(PersonRef) is { HasAttributes: true })
            throw new InvalidDataException("Lien externe vers une personne.");
        if (previous != wanted) extensions.SetElementValue(PersonRef, wanted);
    }

    /// <summary>Removes changed identities, then adds the new ones without adopting an external identifier.</summary>
    private static void ReplacePeople(XElement target, XElement? bag, PublicProjection? previous, PublicProjection next)
    {
        foreach (var (uri, name) in previous?.Persons ?? [])
            if (next.Persons.GetValueOrDefault(uri) != name)
                bag!.Elements().Single(e => SameDetail(e, Detail(uri, name))).Remove();
        foreach (var (uri, name) in next.Persons)
        {
            if (previous?.Persons.GetValueOrDefault(uri) == name) continue;
            if (bag == null)
            {
                bag = new XElement(Rdf + "Bag");
                target.Add(new XElement(Details, bag));
            }
            if (bag.DescendantsAndSelf().Any(e => e.Value == uri || e.Attributes().Any(a => a.Value == uri)))
                throw new InvalidDataException("Identifiant IPTC externe déjà présent.");
            bag.Add(Detail(uri, name));
        }
    }
}
