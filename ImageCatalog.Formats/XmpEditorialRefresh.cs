using ImageCatalog.Core;
using ImageCatalog.Formats.Metadata;
using System.Text.Json;
using System.Xml.Linq;

namespace ImageCatalog.Formats;

public sealed partial class XmpFaceCache
{
    /// <summary>Updates only exact keyword literals introduced by this analysis, preserving external edits and shared terms.</summary>
    private static AnalysisRecord RefreshTerms(AnalysisRecord record, IEnumerable<XElement> resources, PersonReferences? context, HashSet<string>? targets = null)
    {
        if (record.ManagedTerms == null) return record;
        var bag = (XmpMerge.Find(resources, Dublin + "subject") as XElement)?.Element(Rdf + "Bag");
        var managed = new Dictionary<string, string>();
        var introduced = record.Source?.Introduced?.ToList() ?? [];
        var generated = record.Source?.Generated.ToList() ?? [];
        var replacements = new List<KeyValuePair<string, string>>();
        foreach (var group in record.ManagedTerms.GroupBy(pair => pair.Value))
        {
            var items = bag?.Elements(Rdf + "li").Where(e => !e.HasElements && !e.HasAttributes && e.Value == group.Key).ToArray();
            if (items is not [var item]) continue;
            var next = context == null ? [] : group.Where(pair => targets == null ||
                XElement.Parse(pair.Key).Elements().All(ptr => targets.Contains((string)ptr.Attribute("target")!)))
                .Select(pair => KeyValuePair.Create(pair.Key, context.Resolve(pair.Key))).ToArray();
            if (next.All(pair => pair.Value != group.Key) && !record.Text.Keywords.Contains(group.Key))
            {
                item.Remove();
                introduced.Remove(group.Key);
                generated.Remove(group.Key);
            }
            foreach (var pair in next)
            {
                if (pair.Value == group.Key) managed[pair.Key] = pair.Value;
                else replacements.Add(pair);
            }
        }
        foreach (var group in replacements.GroupBy(pair => pair.Value))
        {
            if (!managed.ContainsValue(group.Key))
            {
                if (Has(XmpMerge.Values(bag!.Parent), group.Key)) continue;
                bag.Add(new XElement(Rdf + "li", group.Key));
                introduced.Add(group.Key);
                generated.Add(group.Key);
            }
            foreach (var pair in group) managed[pair.Key] = pair.Value;
        }
        return record with { ManagedTerms = managed.Count == 0 ? null : managed,
            Source = record.Source == null ? null : record.Source with { Introduced = introduced.ToArray(), Generated = generated.ToArray() } };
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
        if (before.Faces.Keys.All(boxes.ContainsKey))
        {
            var original = ProjectionContext(before, version, boxes);
            if (record.Source?.OwnTitle != false && original.Resolve(record.Text.Title) != title ||
                record.Source?.OwnDescription != false && original.Resolve(record.Text.Description) != description)
                throw new InvalidDataException("Résolution initiale incohérente.");
        }
        if (after == null || !before.Persons.Keys.ToHashSet().SetEquals(after.Persons.Keys) ||
            !before.Faces.ToHashSet().SetEquals(after.Faces))
        {
            WithdrawEditorial(resources, target, record);
            entry.Remove();
            changes.ReanalysisRequired = true;
            return;
        }
        var context = ProjectionContext(after, version, boxes);
        record = RefreshTerms(record, resources, context);
        if (record.Source?.OwnTitle != false) title = context.Resolve(record.Text.Title);
        if (record.Source?.OwnDescription != false) description = context.Resolve(record.Text.Description);
        string published = PublicationKey(record, title, description);
        if (published == record.Published) return;
        var writer = new XmpMerge(resources, target, []);
        if (record.Source?.OwnTitle != false) WriteEditorial(writer, "title", title);
        if (record.Source?.OwnDescription != false) WriteEditorial(writer, "description", description);
        entry.Value = JsonSerializer.Serialize(record with { Published = published });
    }

    /// <summary>Builds the pointers of a projection from normalized coordinates, without constructing a new preview.</summary>
    private static PersonReferences ProjectionContext(PublicProjection projection, Guid version, Dictionary<string, FaceRectangle> boxes) =>
        new(1, 1, projection.Persons.Select(p => new SemanticPerson(p.Key, p.Value)).ToArray(),
            projection.Faces.Select(p => new SemanticFace($"urn:imagecatalog:face:{version:N}:{p.Key}", p.Value,
                boxes.GetValueOrDefault(p.Key) ?? throw new InvalidDataException("Occurrence indisponible."))).ToArray());

    /// <summary>Restores the baseline of each owned field, or removes only its managed translation.</summary>
    private static void WithdrawEditorial(IReadOnlyList<XElement> resources, XElement target, AnalysisRecord record)
    {
        (string Field, bool? Owned, string? Baseline)[] fields =
        [
            ("title", record.Source?.OwnTitle, record.Source?.Title),
            ("description", record.Source?.OwnDescription, record.Source?.Description)
        ];
        foreach (var (field, owned, baseline) in fields)
        {
            if (owned == false) continue;
            if (baseline != null) WriteEditorial(new(resources, target, []), field, baseline);
            else RemoveDefaultTranslation(GetProperty(resources, Dublin + field)!);
        }
        RefreshTerms(record, resources, null);
    }

    /// <summary>Removes the default translation, then the property when nothing else remains.</summary>
    private static void RemoveDefaultTranslation(XElement property)
    {
        var alt = property.Element(Rdf + "Alt")!;
        alt.Elements(Rdf + "li").Single(e => (string?)e.Attribute(XNamespace.Xml + "lang") == "x-default").Remove();
        if (!alt.HasElements && property.Attributes().All(a => a.IsNamespaceDeclaration) && alt.Attributes().All(a => a.IsNamespaceDeclaration) &&
            property.DescendantNodes().All(n => n == alt || n is XText t && string.IsNullOrWhiteSpace(t.Value)))
            property.Remove();
    }
}
