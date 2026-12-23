using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace ImageCatalog.Core;

/// <summary>A literal or an indivisible TEI pointer with its resolved display label.</summary>
public sealed record EditorialPart(string Text, string? Target = null, string Type = "person");

/// <summary>Converts user edits without parsing aliases, markup or names in literal text.</summary>
public static class EditorialText
{
    private static readonly XNamespace Tei = "http://www.tei-c.org/ns/1.0";

    /// <summary>Escapes text and serializes only explicit references.</summary>
    public static string Template(IEnumerable<EditorialPart> parts) =>
        new XElement(Tei + "seg", parts.Select(p => p.Target == null ? (XNode)new XText(p.Text) :
            new XElement(Tei + "ptr", new XAttribute("type", p.Type), new XAttribute("target", p.Target))))
            .ToString(SaveOptions.DisableFormatting);

    /// <summary>Rehydrates only validated pointers and preserves whitespace around them.</summary>
    public static EditorialPart[] Parts(string template, PersonReferences references)
    {
        references.ResolveManual(template);
        return XElement.Parse(template, LoadOptions.PreserveWhitespace).Nodes().Select(n =>
            n is XElement ptr ? new EditorialPart(references.ResolveManual(new XElement(Tei + "seg", ptr).ToString(SaveOptions.DisableFormatting)),
                (string)ptr.Attribute("target")!, (string)ptr.Attribute("type")!) : new EditorialPart(((XText)n).Value)).ToArray();
    }

    /// <summary>Folds accents and case for search only.</summary>
    public static string SearchKey(string text) => string.Concat(text.Normalize(NormalizationForm.FormD)
        .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)).ToUpperInvariant();

    /// <summary>Recognizes a multi-word query at a word boundary without interpreting email addresses.</summary>
    public static (int Start, bool Global, string Query)? Query(string prefix)
    {
        int at = prefix.LastIndexOf('@');
        if (at < 0) return null;
        bool global = at > 0 && prefix[at - 1] == '@';
        int start = global ? at - 1 : at;
        if (start > 0 && !char.IsWhiteSpace(prefix[start - 1]) && !"([{«".Contains(prefix[start - 1])) return null;
        var query = prefix[(at + 1)..];
        return query.IndexOfAny(['\n', '\r', '\uFFFC']) >= 0 ? null : (start, global, query);
    }
}
