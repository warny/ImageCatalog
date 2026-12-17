using ImageCatalog.Core;
using ImageCatalog.Formats.Metadata;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static ImageCatalog.Formats.Metadata.XmpMerge;

namespace ImageCatalog.Formats;

/// <summary>Controls independent editorial fields. Only keyword collections allow Merge.</summary>
public enum EditorialMode { Preserve, Complete, Enrich, Replace, Merge }

/// <summary>Describes the sources that may reach the model and the independent publication policy.</summary>
public sealed record EnrichmentOptions(
    EditorialMode Title = EditorialMode.Enrich, EditorialMode Description = EditorialMode.Enrich,
    EditorialMode Keywords = EditorialMode.Merge, RestoreMode Technical = RestoreMode.Complete,
    bool UseTitle = true, bool UseDescription = true, bool UseKeywords = true, bool FileName = true,
    int FolderDepth = 0, bool Exif = true, bool Iptc = true, bool Embedded = true,
    bool Location = true, bool Collective = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AdoptEdits = false);

/// <summary>Describes actual or simulated property changes without copying their private values.</summary>
public sealed record Restoration(string Image, string Outcome, List<string> Details, SidecarWriteResult Result);

public sealed partial class XmpFaceCache
{
    internal EnrichmentOptions? Options { get; init; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, OriginalMetadata> originals = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Observation> snapshots = new(StringComparer.Ordinal);

    /// <summary>Keeps the original editorial baseline separate from generated output.</summary>
    private sealed record EditorialSource(string? Title, string? Description, string[] Keywords, string[] Generated,
        string ContextKey, EnrichmentOptions Policy, bool OwnTitle, bool OwnDescription, Dictionary<string, string> Redactions, string? FixedTitle, string? FixedDescription,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? OriginalTerms = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Suppressed = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ExternalTerms = null);

    /// <summary>Restores only allowed properties from the original in a single guarded update.</summary>
    public async Task<Restoration> RestoreAsync(string image, RestoreMode mode, bool simulate,
        CancellationToken token, IReadOnlySet<string>? properties = null)
    {
        token.ThrowIfCancellationRequested();
        image = Path.GetFullPath(image);
        if (!IsOriginal(image)) throw new InvalidDataException("Format non pris en charge.");
        var path = ResolveForWrite(image);
        if (properties is { Count: 0 }) throw new InvalidDataException("Liste de propriétés vide.");
        var stamp = SourceStamp.Read(image);
        var metadata = OriginalMetadata.Read(image);
        List<string> log = [];
        bool created = false;
        var result = await XmpSidecarWriter.UpdateAsync(path, (all, target, exists) =>
        {
            created = !exists;
            metadata.Merge(all, target, mode, log, GetProperty(all, Analysis) != null, properties);
        }, () =>
        {
            if (stamp != SourceStamp.Read(image) || ResolveForWrite(image) != path)
                throw new IOException("Original ou compagnon modifié pendant la reconstitution.");
        }, token, simulate);
        return new(image, !result.Changed ? "Inchangé" : created ? "Créé" :
            mode == RestoreMode.RepairTechnical ? "Réparé" : "Complété", log, result);
    }

    /// <summary>Recovers original keywords independently of contextual disclosure settings.</summary>
    private string[] OriginalsKeywords(string path) => Original(path).Fields.TryGetValue(Dc + "subject", out var item)
        ? Values(item.Value) : [];

    /// <summary>Reads the original once per campaign, then reuses immutable candidates across verification barriers.</summary>
    private OriginalMetadata Original(string image)
    {
        if (originals.TryGetValue(image, out var cached)) return cached;
        if (Options is { Technical: RestoreMode.Preserve, Embedded: false, Exif: false, Iptc: false }) return new();
        if (XmpSidecarWriter.Metrics.Value is { } report) Interlocked.Increment(ref report.HeaderReads);
        return originals[image] = OriginalMetadata.Read(image);
    }

    /// <summary>Compares keyword membership with the same normalization as RDF merge.</summary>
    private static bool Has(IEnumerable<string> terms, string value) =>
        terms.Any(term => string.Equals(term.Trim().Normalize(), value.Trim().Normalize(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Builds untrusted context from explicitly enabled sources, without paths or person identifiers.</summary>
    private static (EditorialSource Source, string Json) Consolidate(string image, XElement[] nodes, OriginalMetadata original,
        EnrichmentOptions policy, AnalysisRecord? old, string? title, string? description, SemanticPerson[] people, string[] externalTerms)
    {
        var baseline = old?.Source;
        var existing = Values(Find(nodes, Dc + "subject"));
        var incoming = original.Fields.TryGetValue(Dc + "subject", out var bag) ? Values(bag.Value) : [];
        var previous = baseline?.Generated ?? old?.Text.Keywords ?? [];
        var external = baseline?.ExternalTerms ?? externalTerms;
        var manual = existing.Where(term => !Has(previous, term) || Has(baseline?.Keywords ?? [], term))
            .Where(term => !Has(incoming, term) || Has(external, term) || Has(baseline?.Keywords ?? [], term)).ToArray();
        if (baseline?.Policy.Keywords == EditorialMode.Replace)
            manual = baseline.Keywords.Concat(manual).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var suppressed = (baseline?.Suppressed ?? []).Concat(previous).Where(term => !Has(existing, term))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var originalTitle = baseline != null ? baseline.Title : old == null ? title : null;
        var originalDescription = baseline != null ? baseline.Description : old == null ? description : null;
        var hidden = people.Select(p => p.Name).Concat(people.Select(p => p.Uri))
            .Concat(original.Fields.Values.SelectMany(field => field.Value.DescendantsAndSelf())
                .Where(e => e.Name.LocalName is "PersonInImage" or "PersonName" or "PersonId").SelectMany(Values))
            .Concat(nodes.SelectMany(n => n.Descendants().Where(e => e.Name.LocalName is "PersonInImage" or "PersonName" or "PersonId")
                .SelectMany(Values))).Where(s => s.Length > 0).Distinct().OrderByDescending(s => s.Length).ToArray();

        var redactions = new Dictionary<string, string>(baseline?.Redactions ?? []);

        /// <summary>Redacts all matches including homonyms without assigning a speculative pointer.</summary>
        string Clean(string value)
        {
            var key = Fingerprint(value);
            string start = value;
            value = redactions.GetValueOrDefault(key, value);
            foreach (var name in hidden) value = value.Replace(name, "[personne]", StringComparison.OrdinalIgnoreCase);
            if (value != start && redactions.Count < 256) redactions[key] = value;
            value = Regex.Replace(value, @"(?i)urn:[^\s]+|[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}|IC_[IPF]\d+", "[masqué]");
            return value.Length > 1024 ? value[..1024] : value;
        }

        Dictionary<string, object> fields = [];
        /// <summary>Combines editorial and recoverable values for one enabled property.</summary>
        void Include(XName name, bool enabled, string[] sidecar)
        {
            if (!enabled) return;
            var raw = sidecar;
            if (original.Fields.TryGetValue(name, out var candidate))
            {
                bool allowed = candidate.Origin switch { "XMP" => policy.Embedded, "IPTC" => policy.Iptc, _ => policy.Exif };
                if (allowed && (sidecar.Length == 0 || name == Dc + "subject"))
                    raw = sidecar.Concat(Values(candidate.Value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            if (raw.Length > 0) fields[name.LocalName] = raw.Take(48).Select(Clean).ToArray();
        }
        Include(Dc + "title", policy.UseTitle, originalTitle == null ? [] : [originalTitle]);
        Include(Dc + "description", policy.UseDescription, originalDescription == null ? [] : [originalDescription]);
        Include(Dc + "subject", policy.UseKeywords, manual);
        foreach (var name in new[] { Exif + "DateTimeOriginal", Tiff + "Make", Tiff + "Model", Aux + "Lens", Exif + "FocalLength" })
            Include(name, policy.Exif, Values(Find(nodes, name)));
        foreach (var name in new[] { Ps + "City", Ps + "Country", Ps + "State", Xmp + "Location",
            XNamespace.Get("http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/") + "Location" })
            Include(name, policy.Location, Values(Find(nodes, name)));
        Include(Ps + "Headline", policy.Iptc, Values(Find(nodes, Ps + "Headline")));
        List<string> hints = [];
        if (policy.FileName) hints.Add(Clean(Path.GetFileNameWithoutExtension(image)));
        var directory = Directory.GetParent(image);
        for (int i = 0; i < policy.FolderDepth && directory?.Parent != null; i++, directory = directory.Parent)
            hints.Add(Clean(directory.Name));
        string json = JsonSerializer.Serialize(new { metadata = fields, filingHints = hints });
        if (json.Length > 8192) throw new InvalidDataException("Contexte documentaire trop volumineux.");
        var generated = previous.Where(term => Has(existing, term)).ToArray();
        bool ownTitle = policy.Title is EditorialMode.Enrich or EditorialMode.Replace ||
            policy.Title == EditorialMode.Complete && (string.IsNullOrWhiteSpace(title) || baseline is { OwnTitle: true, Policy.Title: EditorialMode.Complete });
        bool ownDescription = policy.Description is EditorialMode.Enrich or EditorialMode.Replace ||
            policy.Description == EditorialMode.Complete && (string.IsNullOrWhiteSpace(description) || baseline is { OwnDescription: true, Policy.Description: EditorialMode.Complete });
        return (new(originalTitle, originalDescription, manual, generated, Fingerprint(json), policy,
            ownTitle, ownDescription, redactions, ownTitle ? null : title, ownDescription ? null : description, incoming, suppressed, external), json);
    }

    /// <summary>Applies only authorized default-language values while leaving translations untouched.</summary>
    private static void WriteEditorial(XmpMerge merge, string field, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            merge.Apply(Array(Dc + field, "Alt", [value], "x-default"), MergeAction.Replace, "x-default");
    }
}
