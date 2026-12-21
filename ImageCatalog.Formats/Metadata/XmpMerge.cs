using System.Xml.Linq;

namespace ImageCatalog.Formats.Metadata;

/// <summary>Defines explicit ownership of a single RDF property on the primary subject.</summary>
public enum MergeAction { Preserve, SetIfMissing, Replace, Merge, Remove }

/// <summary>Mutates only named properties within the primary descriptions selected by the atomic writer.</summary>
internal sealed class XmpMerge(IReadOnlyList<XElement> resources, XElement target, List<string> log)
{
    /// <summary>Defines the shared editorial term identity while preserving the original spelling in RDF.</summary>
    internal static string TermKey(string term) => term.Trim().Normalize().ToUpperInvariant();

    internal bool Changed { get; private set; }
    internal static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#",
        Dc = "http://purl.org/dc/elements/1.1/", Exif = "http://ns.adobe.com/exif/1.0/",
        Tiff = "http://ns.adobe.com/tiff/1.0/", Ps = "http://ns.adobe.com/photoshop/1.0/",
        Xmp = "http://ns.adobe.com/xap/1.0/", Aux = "http://ns.adobe.com/exif/1.0/aux/";

    /// <summary>Locates exactly one representation, irrespective of prefix and description order.</summary>
    internal static XObject? Find(IEnumerable<XElement> nodes, XName name)
    {
        var matches = nodes.SelectMany(n => n.Attributes(name).Cast<XObject>().Concat(n.Elements(name))).Take(2).ToArray();
        return matches.Length > 1 ? throw new InvalidDataException($"Propriété ambiguë : {name}") : matches.SingleOrDefault();
    }

    /// <summary>Constructs a simple RDF array without applying implicit deletion semantics.</summary>
    internal static XElement Array(XName name, string kind, IEnumerable<string> values, string? language = null) =>
        new(name, new XElement(Rdf + kind, values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v =>
            new XElement(Rdf + "li", language == null ? null : new XAttribute(XNamespace.Xml + "lang", language), v))));

    /// <summary>Reads literals or simple container members, leaving opaque structures uninterpreted.</summary>
    internal static string[] Values(XObject? node) => node switch
    {
        XAttribute a => [a.Value],
        XElement e when !e.HasElements => [e.Value],
        XElement e => e.Elements().Where(c => c.Name.Namespace == Rdf).Elements(Rdf + "li")
            .Where(i => !i.HasElements).Select(i => i.Value).ToArray(),
        _ => []
    };

    /// <summary>Applies an explicit operation. Unsupported combinations fail before publication.</summary>
    internal void Apply(XElement source, MergeAction action, string? language = null)
    {
        var name = source.Name;
        var old = Find(resources, name);
        if (action == MergeAction.Preserve || old != null && action == MergeAction.SetIfMissing)
        {
            log.Add($"Conservé {name}");
            return;
        }
        if (action == MergeAction.Remove)
        {
            if (old is XElement element) element.Remove();
            if (old is XAttribute attribute) attribute.Remove();
            Changed |= old != null;
            if (old != null) log.Add($"Retiré {name}");
            return;
        }
        if (!source.HasElements && !source.HasAttributes && string.IsNullOrWhiteSpace(source.Value)) return;
        if (old == null)
        {
            // Some XMP consumers only apply property-specific conversions to prefixed names.
            var copy = new XElement(source);
            var ns = name.Namespace;
            if (ns != XNamespace.None && string.IsNullOrEmpty(target.GetPrefixOfNamespace(ns)))
            {
                string basis = ns == Dc ? "dc" : ns == Tiff ? "tiff" : ns == Exif ? "exif" :
                    ns == Ps ? "photoshop" : ns == Aux ? "aux" : ns == Xmp ? "xmp" : "prop";
                string prefix = basis;
                for (int i = 1; target.GetNamespaceOfPrefix(prefix) != null || copy.GetNamespaceOfPrefix(prefix) != null; i++)
                    prefix = basis + i;
                target.SetAttributeValue(XNamespace.Xmlns + prefix, ns.NamespaceName);
            }
            target.Add(copy);
            Changed = true;
            log.Add($"Ajouté {name}");
            return;
        }
        if (old is XElement original && XNode.DeepEquals(original, source)) return;
        if (language != null)
        {
            var value = source.Element(Rdf + "Alt")!.Elements(Rdf + "li").Single();
            if (old is not XElement e || e.Elements().ToArray() is not [var alt] || alt.Name != Rdf + "Alt")
                throw new InvalidDataException($"Alternative ambiguë : {name}");
            var entries = alt.Elements().Where(i => string.Equals((string?)i.Attribute(XNamespace.Xml + "lang"),
                language, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (alt.Elements().Any(i => i.Name != Rdf + "li" || i.Attribute(XNamespace.Xml + "lang") == null) ||
                entries.Length > 1 || entries.Any(i => i.HasElements || i.Attribute(Rdf + "resource") != null)) throw new InvalidDataException($"Langue ambiguë : {name}");
            if (entries.Length == 0) alt.AddFirst(new XElement(value));
            else if (entries[0].Value == value.Value) return;
            else entries[0].Value = value.Value;
        }
        else if (action == MergeAction.Merge)
        {
            if (old is XElement empty && !empty.HasElements && string.IsNullOrWhiteSpace(empty.Value) &&
                empty.Attributes().All(a => a.IsNamespaceDeclaration)) empty.Add(new XElement(Rdf + "Bag"));
            if (old is not XElement e || e.Elements().ToArray() is not [var bag] || bag.Name != Rdf + "Bag" ||
                bag.Elements().Any(i => i.HasElements || i.Name != Rdf + "li" || i.Attribute(Rdf + "resource") != null) || source.Element(Rdf + "Bag") == null)
                throw new InvalidDataException($"Collection non fusionnable : {name}");
            var seen = Values(e).Select(TermKey).ToHashSet(StringComparer.Ordinal);
            var items = source.Element(Rdf + "Bag")!.Elements().ToArray();
            if (items.Any(i => i.Name != Rdf + "li" || i.HasElements || i.Attribute(Rdf + "resource") != null))
                throw new InvalidDataException($"Source non fusionnable : {name}");
            var added = items.Where(i => seen.Add(TermKey(i.Value))).ToArray();
            if (added.Length == 0) return;
            foreach (var value in added) bag.Add(new XElement(value));
        }
        else if (old is XAttribute a && !source.HasElements)
        {
            if (a.Value == source.Value) return;
            a.Value = source.Value;
        }
        else if (old is XElement scalar && !scalar.HasElements && !source.HasElements && scalar.Attributes().All(a => a.IsNamespaceDeclaration))
        {
            if (scalar.Value == source.Value) return;
            scalar.Value = source.Value;
        }
        else if (old is XElement array && array.Elements().ToArray() is [var list] &&
            (list.Name == Rdf + "Bag" || list.Name == Rdf + "Seq") && source.Element(list.Name) is { } replacement &&
            list.Elements().All(i => i.Attributes().All(a => a.IsNamespaceDeclaration) && !i.HasElements && i.Name == Rdf + "li"))
        {
            if (Values(array).SequenceEqual(Values(source))) return;
            list.ReplaceNodes(replacement.Elements().Select(i => new XElement(i)).ToArray());
        }
        else throw new InvalidDataException($"Remplacement complexe refusé : {name}");
        Changed = true;
        log.Add($"Modifié {name}");
    }
}
