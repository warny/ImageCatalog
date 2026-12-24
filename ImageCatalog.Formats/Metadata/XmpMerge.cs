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
            Remove(old, name);
            return;
        }
        if (!source.HasElements && !source.HasAttributes && string.IsNullOrWhiteSpace(source.Value)) return;
        if (old == null)
        {
            Add(source);
            return;
        }
        if (old is XElement original && XNode.DeepEquals(original, source)) return;
        bool modified = language != null ? ReplaceLanguage(old, source, language) :
            action == MergeAction.Merge ? MergeCollection(old, source) : ReplaceValue(old, source);
        if (!modified) return;
        Changed = true;
        log.Add($"Modifié {name}");
    }

    /// <summary>Removes the element or compact attribute when it exists.</summary>
    private void Remove(XObject? old, XName name)
    {
        if (old == null) return;
        if (old is XElement element) element.Remove();
        if (old is XAttribute attribute) attribute.Remove();
        Changed = true;
        log.Add($"Retiré {name}");
    }

    /// <summary>Adds a missing property with an explicit prefix, required by some XMP consumers.</summary>
    private void Add(XElement source)
    {
        var copy = new XElement(source);
        var ns = source.Name.Namespace;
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
        log.Add($"Ajouté {source.Name}");
    }

    /// <summary>Changes one translation and leaves the others untouched.</summary>
    /// <returns>False when the translation already has the requested value.</returns>
    private static bool ReplaceLanguage(XObject old, XElement source, string language)
    {
        var value = source.Element(Rdf + "Alt")!.Elements(Rdf + "li").Single();
        if (old is not XElement e || e.Elements().ToArray() is not [var alt] || alt.Name != Rdf + "Alt")
            throw new InvalidDataException($"Alternative ambiguë : {source.Name}");
        var entries = alt.Elements().Where(i => string.Equals((string?)i.Attribute(XNamespace.Xml + "lang"),
            language, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (alt.Elements().Any(i => i.Name != Rdf + "li" || i.Attribute(XNamespace.Xml + "lang") == null) ||
            entries.Length > 1 || entries.Any(i => i.HasElements || i.Attribute(Rdf + "resource") != null))
            throw new InvalidDataException($"Langue ambiguë : {source.Name}");
        if (entries.Length == 0) alt.AddFirst(new XElement(value));
        else if (entries[0].Value == value.Value) return false;
        else entries[0].Value = value.Value;
        return true;
    }

    /// <summary>Adds only the normalized terms missing from an unordered list.</summary>
    /// <returns>False when every term is already present.</returns>
    private static bool MergeCollection(XObject old, XElement source)
    {
        if (old is XElement empty && !empty.HasElements && string.IsNullOrWhiteSpace(empty.Value) &&
            empty.Attributes().All(a => a.IsNamespaceDeclaration)) empty.Add(new XElement(Rdf + "Bag"));
        if (old is not XElement e || e.Elements().ToArray() is not [var bag] || bag.Name != Rdf + "Bag" ||
            !bag.Elements().All(IsLiteralItem) || source.Element(Rdf + "Bag") is not { } incoming)
            throw new InvalidDataException($"Collection non fusionnable : {source.Name}");
        var seen = Values(e).Select(TermKey).ToHashSet(StringComparer.Ordinal);
        var items = incoming.Elements().ToArray();
        if (!items.All(IsLiteralItem))
            throw new InvalidDataException($"Source non fusionnable : {source.Name}");
        var added = items.Where(i => seen.Add(TermKey(i.Value))).ToArray();
        foreach (var value in added) bag.Add(new XElement(value));
        return added.Length > 0;
    }

    /// <summary>Recognizes a list item that holds only text.</summary>
    private static bool IsLiteralItem(XElement item) =>
        item.Name == Rdf + "li" && !item.HasElements && item.Attribute(Rdf + "resource") == null;

    /// <summary>Replaces an unqualified scalar or a simple list, and refuses any other structure.</summary>
    /// <returns>False when the value is already the requested one.</returns>
    private static bool ReplaceValue(XObject old, XElement source)
    {
        if (old is XAttribute attribute && !source.HasElements)
        {
            if (attribute.Value == source.Value) return false;
            attribute.Value = source.Value;
            return true;
        }
        if (old is XElement scalar && !scalar.HasElements && !source.HasElements && scalar.Attributes().All(a => a.IsNamespaceDeclaration))
        {
            if (scalar.Value == source.Value) return false;
            scalar.Value = source.Value;
            return true;
        }
        if (old is XElement array && array.Elements().ToArray() is [var list] &&
            (list.Name == Rdf + "Bag" || list.Name == Rdf + "Seq") && source.Element(list.Name) is { } replacement &&
            list.Elements().All(i => i.Attributes().All(a => a.IsNamespaceDeclaration) && !i.HasElements && i.Name == Rdf + "li"))
        {
            if (Values(array).SequenceEqual(Values(source))) return false;
            list.ReplaceNodes(replacement.Elements().Select(i => new XElement(i)).ToArray());
            return true;
        }
        throw new InvalidDataException($"Remplacement complexe refusé : {source.Name}");
    }
}
