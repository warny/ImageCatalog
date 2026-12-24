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
    internal Func<string, OriginalMetadata> ReadHeader { get; init; } = OriginalMetadata.Read;
    internal EnrichmentOptions? Options { get; init; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string, SourceStamp), Lazy<OriginalMetadata>> originals = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Observation> snapshots = new(StringComparer.Ordinal);

    /// <summary>Keeps the original editorial baseline separate from generated output.</summary>
    private sealed record EditorialSource(string? Title, string? Description, string[] Keywords, string[] Generated,
        string ContextKey, EnrichmentOptions Policy, bool OwnTitle, bool OwnDescription, Dictionary<string, string> Redactions, string? FixedTitle, string? FixedDescription,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? OriginalTerms = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Suppressed = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ExternalTerms = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Introduced = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? RetainedTemplates = null);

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
        var metadata = ReadHeader(image);
        List<string> log = [];
        bool created = false;
        var result = await XmpSidecarWriter.UpdateAsync(path, (all, target, exists) =>
        {
            created = !exists;
            var nodes = all.ToArray();
            var entry = GetProperty(all, Analysis);
            var prior = entry == null ? null : ReadAnalysis(entry, Editorial(nodes, "title"), Editorial(nodes, "description"));
            bool human = GetProperty(all, Details) != null;
            if (!metadata.Merge(all, target, mode, log, false, properties) || prior == null) return;
            if (!human && GetProperty(all, Details) != null)
                log.Add("Identités récupérées, validité de la projection à contrôler.");
            if (prior.Source is not { } baseline) return;
            var record = Reseal(prior, baseline, metadata, nodes);
            if (record.Published != prior.Published) entry!.Value = JsonSerializer.Serialize(record);
            if (Consolidate(image, nodes, metadata, baseline.Policy, record, Editorial(nodes, "title"), Editorial(nodes, "description"), [],
                Values(Find(nodes, Dc + "subject"))).Source.ContextKey != baseline.ContextKey)
                log.Add("Contexte documentaire modifié, analyse à vérifier.");
        }, () =>
        {
            if (stamp != SourceStamp.Read(image) || ResolveForWrite(image) != path)
                throw new IOException("Original ou compagnon modifié pendant la reconstitution.");
        }, token, simulate);
        return new(image, !result.Changed ? "Inchangé" : created ? "Créé" :
            mode == RestoreMode.RepairTechnical ? "Réparé" : "Complété", log, result);
    }

    /// <summary>Refreshes only the integrity seal after a restoration.</summary>
    /// <remarks>This never certifies a new inference context or visual identity.</remarks>
    private static AnalysisRecord Reseal(AnalysisRecord prior, EditorialSource baseline, OriginalMetadata metadata, XElement[] nodes)
    {
        var title = Editorial(nodes, "title");
        var description = Editorial(nodes, "description");
        var terms = Values(Find(nodes, Dc + "subject"));
        var record = prior with
        {
            Source = baseline with
            {
                Title = baseline.OwnTitle ? baseline.Title : title,
                Description = baseline.OwnDescription ? baseline.Description : description,
                FixedTitle = baseline.OwnTitle ? baseline.FixedTitle : title,
                FixedDescription = baseline.OwnDescription ? baseline.FixedDescription : description,
                OriginalTerms = metadata.Fields.TryGetValue(Dc + "subject", out var bag) ? Values(bag.Value) : baseline.OriginalTerms,
                Suppressed = baseline.Suppressed?.Where(term => !Has(terms, term)).ToArray()
            }
        };
        return record with { Published = PublicationKey(record, title, description) };
    }

    /// <summary>Shares a single extraction per stamped original without locking unrelated photos.</summary>
    private OriginalMetadata Original(string image, SourceStamp stamp)
    {
        if (Options is { Technical: RestoreMode.Preserve, Embedded: false, Exif: false, Iptc: false }) return new();
        var key = (image, stamp);
        var lazy = originals.GetOrAdd(key, _ => new Lazy<OriginalMetadata>(() =>
        {
            if (XmpSidecarWriter.Metrics.Value is { } report) Interlocked.Increment(ref report.HeaderReads);
            var metadata = ReadHeader(image);
            if (SourceStamp.Read(image) != stamp) throw new IOException("Original modifié pendant la lecture des métadonnées.");
            return metadata;
        }));
        try { return lazy.Value; }
        catch
        {
            originals.TryRemove(new KeyValuePair<(string, SourceStamp), Lazy<OriginalMetadata>>(key, lazy));
            throw;
        }
    }

    /// <summary>Compares keyword membership with the same normalization as RDF merge.</summary>
    private static bool Has(IEnumerable<string> terms, string value) =>
        terms.Any(term => TermKey(term) == TermKey(value));

    /// <summary>Builds the editorial baseline and the untrusted context from explicitly enabled sources.</summary>
    private static (EditorialSource Source, string Json) Consolidate(string image, XElement[] nodes, OriginalMetadata original,
        EnrichmentOptions policy, AnalysisRecord? old, string? title, string? description, SemanticPerson[] people, string[] externalTerms)
    {
        var baseline = old?.Source;
        var terms = ClassifyKeywords(nodes, original, policy, old, externalTerms);
        var originalTitle = baseline != null ? baseline.Title ?? (baseline.OwnTitle ? null : title) : old == null ? title : null;
        var originalDescription = baseline != null ? baseline.Description ?? (baseline.OwnDescription ? null : description) : old == null ? description : null;
        var redactor = new Redactor(HiddenNames(nodes, original, people), baseline?.Redactions ?? []);
        var fields = new DocumentaryFields(original, OriginalMetadata.Recovered(nodes), policy, redactor);
        fields.AddEditorial(originalTitle, originalDescription, terms.Manual);
        fields.AddTechnical(nodes);
        string json = JsonSerializer.Serialize(new { metadata = fields.Values, filingHints = FilingHints(image, policy, redactor) });
        if (json.Length > 8192) throw new InvalidDataException("Contexte documentaire trop volumineux.");
        bool ownTitle = OwnsField(policy.Title, title, baseline is { OwnTitle: true, Policy.Title: EditorialMode.Complete });
        bool ownDescription = OwnsField(policy.Description, description, baseline is { OwnDescription: true, Policy.Description: EditorialMode.Complete });
        return (new(originalTitle, originalDescription, terms.Manual, terms.Generated, Fingerprint(json), policy,
            ownTitle, ownDescription, redactor.Redactions, ownTitle ? null : title, ownDescription ? null : description,
            terms.Incoming, terms.Suppressed, terms.External, terms.Introduced), json);
    }

    /// <summary>Separates the keywords by author. Only the introduced ones may be withdrawn by an analysis.</summary>
    private sealed record KeywordOrigins(string[] Incoming, string[] External, string[] Introduced, string[] Manual,
        string[] Suppressed, string[] Generated);

    /// <summary>Attributes the current bag from the previous baseline without claiming a user literal.</summary>
    private static KeywordOrigins ClassifyKeywords(XElement[] nodes, OriginalMetadata original, EnrichmentOptions policy,
        AnalysisRecord? old, string[] externalTerms)
    {
        var baseline = old?.Source;
        var existing = Values(Find(nodes, Dc + "subject"));
        var incoming = original.Fields.TryGetValue(Dc + "subject", out var bag) ? Values(bag.Value) : baseline?.OriginalTerms ?? [];
        var previous = baseline?.Generated ?? old?.Text.Keywords ?? [];
        var external = baseline?.ExternalTerms ?? externalTerms;
        // A proposal alone cannot establish exclusive authorship in a legacy record.
        var introduced = baseline?.Introduced ?? previous.Where(term =>
            !Has(external, term) && !Has(incoming, term) && !Has(baseline?.Keywords ?? [], term)).ToArray();
        var externalKeys = external.Concat(baseline?.Keywords ?? []).Select(TermKey).ToHashSet();
        var introducedKeys = introduced.Select(TermKey).ToHashSet();
        var originalKeys = incoming.Select(TermKey).ToHashSet();
        var existingKeys = existing.Select(TermKey).ToHashSet();
        var manual = existing.Where(term => externalKeys.Contains(TermKey(term)) ||
            !introducedKeys.Contains(TermKey(term)) && !originalKeys.Contains(TermKey(term))).DistinctBy(TermKey).ToArray();
        // Replacement hides the earlier bag only while that same policy remains in effect.
        if (baseline?.Policy.Keywords == EditorialMode.Replace && policy.Keywords == EditorialMode.Replace)
            manual = baseline.Keywords.Concat(manual).DistinctBy(TermKey).ToArray();
        var suppressed = (baseline?.Suppressed ?? []).Concat(introduced).Where(term => !existingKeys.Contains(TermKey(term)))
            .DistinctBy(TermKey).ToArray();
        return new(incoming, external, introduced.Where(term => existingKeys.Contains(TermKey(term))).ToArray(), manual, suppressed,
            previous.Where(term => Has(existing, term)).ToArray());
    }

    /// <summary>Lists every known person name and identifier, longest first.</summary>
    private static string[] HiddenNames(XElement[] nodes, OriginalMetadata original, SemanticPerson[] people) =>
        people.Select(person => person.Name).Concat(people.Select(person => person.Uri))
            .Concat(original.Fields.Values.SelectMany(field => field.Value.DescendantsAndSelf())
                .Concat(nodes.SelectMany(node => node.Descendants()))
                .Where(element => element.Name.LocalName is "PersonInImage" or "PersonName" or "PersonId").SelectMany(Values))
            .Where(name => name.Length > 0).Distinct().OrderByDescending(name => name.Length).ToArray();

    /// <summary>Uses only the names enabled by the policy, never a full path.</summary>
    private static List<string> FilingHints(string image, EnrichmentOptions policy, Redactor redactor)
    {
        List<string> hints = [];
        if (policy.FileName) hints.Add(redactor.Clean(Path.GetFileNameWithoutExtension(image)));
        var directory = Directory.GetParent(image);
        for (int i = 0; i < policy.FolderDepth && directory?.Parent != null; i++, directory = directory.Parent)
            hints.Add(redactor.Clean(directory.Name));
        return hints;
    }

    /// <summary>Decides whether the analysis may write a field. Completion keeps a field that it already owns.</summary>
    private static bool OwnsField(EditorialMode mode, string? value, bool completedBefore) =>
        mode is EditorialMode.Enrich or EditorialMode.Replace ||
        mode == EditorialMode.Complete && (string.IsNullOrWhiteSpace(value) || completedBefore);

    /// <summary>Redacts all matches including homonyms without assigning a speculative pointer.</summary>
    private sealed class Redactor(string[] hidden, Dictionary<string, string> previous)
    {
        /// <summary>Gets the redacted values by digest, so that a later removal of a name reveals nothing.</summary>
        public Dictionary<string, string> Redactions { get; } = new(previous);

        /// <summary>Masks names and identifiers, then bounds the length.</summary>
        public string Clean(string value)
        {
            var key = Fingerprint(value);
            string start = value;
            value = Redactions.GetValueOrDefault(key, value);
            foreach (var name in hidden) value = value.Replace(name, "[personne]", StringComparison.OrdinalIgnoreCase);
            if (value != start && Redactions.Count < 256) Redactions[key] = value;
            value = Regex.Replace(value, @"(?i)urn:[^\s]+|[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}|IC_[IPF]\d+", "[masqué]");
            return value.Length > 1024 ? value[..1024] : value;
        }
    }

    /// <summary>Collects the enabled documentary properties in a stable order, without paths or person identifiers.</summary>
    private sealed class DocumentaryFields(OriginalMetadata original, Dictionary<string, int> recovered, EnrichmentOptions policy, Redactor redactor)
    {
        /// <summary>Gets the bounded and redacted values by local property name.</summary>
        public Dictionary<string, object> Values { get; } = [];

        /// <summary>Adds the editorial baseline rather than the generated text.</summary>
        public void AddEditorial(string? title, string? description, string[] keywords)
        {
            Include(Dc + "title", policy.UseTitle, title == null ? [] : [title]);
            Include(Dc + "description", policy.UseDescription, description == null ? [] : [description]);
            Include(Dc + "subject", policy.UseKeywords, keywords);
        }

        /// <summary>Adds the capture, location and headline properties of the companion.</summary>
        public void AddTechnical(XElement[] nodes)
        {
            foreach (var name in new[] { Exif + "DateTimeOriginal", Tiff + "Make", Tiff + "Model", Aux + "Lens", Exif + "FocalLength" })
                Include(name, policy.Exif, XmpMerge.Values(Find(nodes, name)));
            foreach (var name in new[] { Ps + "City", Ps + "Country", Ps + "State", Xmp + "Location",
                XNamespace.Get("http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/") + "Location" })
                Include(name, policy.Location, XmpMerge.Values(Find(nodes, name)));
            Include(Ps + "Headline", policy.Iptc, XmpMerge.Values(Find(nodes, Ps + "Headline")));
        }

        /// <summary>Combines editorial and recoverable values for one enabled property.</summary>
        private void Include(XName name, bool enabled, string[] sidecar)
        {
            if (!enabled) return;
            var raw = sidecar.Where(value => original.Allowed(name, value, recovered, policy, false)).ToArray();
            if (original.Fields.TryGetValue(name, out var candidate) && (sidecar.Length == 0 || name == Dc + "subject"))
                raw = raw.Concat(XmpMerge.Values(candidate.Value).Where(value => original.Allowed(name, value, recovered, policy, true))).ToArray();
            if (name == Dc + "subject") raw = raw.Select(v => v.Trim().Normalize()).DistinctBy(TermKey).ToArray();
            if (raw.Length > 0) Values[name.LocalName] = raw.Take(48).Select(redactor.Clean).ToArray();
        }
    }

    /// <summary>Applies only authorized default-language values while leaving translations untouched.</summary>
    private static void WriteEditorial(XmpMerge merge, string field, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            merge.Apply(Array(Dc + field, "Alt", [value], "x-default"), MergeAction.Replace, "x-default");
    }
}
