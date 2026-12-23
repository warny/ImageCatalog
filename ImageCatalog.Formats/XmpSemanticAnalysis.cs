using ImageCatalog.Core;
using ImageCatalog.Formats.Metadata;
using ImageMagick;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace ImageCatalog.Formats;

/// <summary>Offline local status, independent of the model and series selection.</summary>
public enum ReferenceStatus { Missing, ClassicOrExternal, Current, Rename, Stale, InvalidProjection, Conflict, Error }

/// <summary>Describes local and collective freshness independently of catalog availability.</summary>
public sealed record ReferenceAssessment(string Path, ReferenceStatus Status, string Visual = "", string? Scope = null,
    string? Revision = null, string? CompanionHash = null, bool CollectiveStale = false, bool RevisionStale = false,
    string? Membership = null, string History = "Unknown", bool SelectionChanged = false, string Documentary = "Unchecked")
{
    /// <summary>Indicates scope compatibility only, independently of model configuration.</summary>
    public bool NeedsInference => Status is ReferenceStatus.Missing or ReferenceStatus.Stale || Documentary == "Stale" || RevisionStale;
    public bool ScopeCompatible => History == "Current" && !SelectionChanged;
}

public sealed partial class XmpFaceCache : IReferenceStore
{
    private static readonly XName Analysis = XNamespace.Get("https://warny.github.io/ImageCatalog/ns/analysis/1.0/") + "Analysis";
    private static readonly XNamespace Dublin = "http://purl.org/dc/elements/1.1/";

    /// <summary>Separates visual dependencies from the last published editorial values.</summary>
    private sealed record AnalysisRecord(int Version, string Visual, string Configuration, ReferencedText Text, string Published,
        ReferenceHistory? Series = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        EditorialSource? Source = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Dictionary<string, string>? ManagedTerms = null);

    /// <summary>Caches one bounded observation for byte-verified reuse within the campaign.</summary>
    private sealed record Observation(ReferenceInput Input, AnalysisRecord? Old, byte[]? Bytes, string Path, EditorialSource? Source = null)
    {
        public required Fields Before { get; init; }
        public bool PendingRecovery { get; init; }
    }

    /// <summary>Preserves the original v1 digest and binds every v2 field to its editorial output.</summary>
    private static string PublicationKey(AnalysisRecord record, string? title, string? description) =>
        record.ManagedTerms != null ? Fingerprint(new { title, description, record.Version, record.Visual, record.Configuration, record.Text, record.Series, record.Source, record.ManagedTerms }) :
        record.Source != null ? Fingerprint(new { title, description, record.Version, record.Visual, record.Configuration, record.Text, record.Series, record.Source }) :
        record.Version == 1 ? Fingerprint(new { title, description, record.Text }) :
        Fingerprint(new { title, description, record.Version, record.Visual, record.Configuration, record.Text, record.Series });

    /// <summary>Hashes canonical local records, never model-provided serialized JSON.</summary>
    private static string Fingerprint<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    /// <summary>Reads the exact public values that the shared writer may replace.</summary>
    private static string? Editorial(XElement[] resources, string field)
    {
        if (GetProperty(resources, Dublin + field) is not { } property) return null;
        if (property.Elements().ToArray() is not [var alt] || alt.Name != Rdf + "Alt" ||
            alt.Elements().Any(e => e.Name != Rdf + "li" || e.HasElements ||
                string.IsNullOrWhiteSpace((string?)e.Attribute(XNamespace.Xml + "lang"))))
            throw new InvalidDataException("Champ éditorial externe ambigu.");
        var defaults = alt.Elements().Where(e => string.Equals((string?)e.Attribute(XNamespace.Xml + "lang"),
            "x-default", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (defaults.Length == 0) return null;
        if (defaults is not [var value] || (string?)value.Attribute(XNamespace.Xml + "lang") != "x-default" ||
            value.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name != XNamespace.Xml + "lang"))
            throw new InvalidDataException("Champ éditorial externe ambigu.");
        return value.Value;
    }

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
        /// <summary>Resolution only uses normalized coordinates, without constructing a new preview.</summary>
        PersonReferences Context(PublicProjection projection) => new(1, 1,
            projection.Persons.Select(p => new SemanticPerson(p.Key, p.Value)).ToArray(),
            projection.Faces.Select(p => new SemanticFace($"urn:imagecatalog:face:{version:N}:{p.Key}", p.Value,
                boxes.GetValueOrDefault(p.Key) ?? throw new InvalidDataException("Occurrence indisponible."))).ToArray());
        if (before.Faces.Keys.All(boxes.ContainsKey))
        {
            var original = Context(before);
            if (record.Source?.OwnTitle != false && original.Resolve(record.Text.Title) != title || record.Source?.OwnDescription != false && original.Resolve(record.Text.Description) != description)
                throw new InvalidDataException("Résolution initiale incohérente.");
        }
        if (after == null || !before.Persons.Keys.ToHashSet().SetEquals(after.Persons.Keys) ||
            !before.Faces.ToHashSet().SetEquals(after.Faces))
        {
            foreach (string field in new[] { "title", "description" })
            {
                if ((field == "title" ? record.Source?.OwnTitle : record.Source?.OwnDescription) == false) continue;
                var baseline = field == "title" ? record.Source?.Title : record.Source?.Description;
                if (baseline != null)
                {
                    WriteEditorial(new(resources, target, []), field, baseline);
                    continue;
                }
                var property = GetProperty(resources, Dublin + field)!;
                var alt = property.Element(Rdf + "Alt")!;
                alt.Elements(Rdf + "li").Single(e => (string?)e.Attribute(XNamespace.Xml + "lang") == "x-default").Remove();
                if (!alt.HasElements && property.Attributes().All(a => a.IsNamespaceDeclaration) && alt.Attributes().All(a => a.IsNamespaceDeclaration) &&
                    property.DescendantNodes().All(n => n == alt || n is XText t && string.IsNullOrWhiteSpace(t.Value)))
                    property.Remove();
            }
            RefreshTerms(record, resources, null);
            entry.Remove();
            changes.ReanalysisRequired = true;
            return;
        }
        var context = Context(after);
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

    /// <summary>Refuses unknown payloads and edits before any editorial mutation.</summary>
    private static AnalysisRecord ReadAnalysis(XElement entry, string? title, string? description, AnalysisRecord? parsed = null)
    {
        try
        {
            var record = parsed ?? JsonSerializer.Deserialize<AnalysisRecord>(Literal(entry.Parent!, Analysis)!, Strict);
            if (record is not { Version: 1 or 2, Text.Keywords.Length: > 0 } || !Digest(record.Configuration) ||
                !Digest(record.Visual) || (record.Source == null && (title == null || description == null)) ||
                (record.Version == 2) != (record.Series != null) || record.Published != PublicationKey(record, title, description))
                throw new InvalidDataException("Analyse invalide ou texte modifié extérieurement.");
            if (record.ManagedTerms?.Keys.Any(key => !PersonReferences.IsKeywordTemplate(key) || !record.Text.Keywords.Contains(key) &&
                record.Source?.RetainedTemplates?.Contains(key) != true) == true)
                throw new InvalidDataException("Analyse invalide, provenance de mot-clé inconnue.");
            if (record.Series is { } history && (!Digest(history.Scope) || history.Initial == null ||
                history.Width is < 1 or > 512 || history.Height is < 1 or > 512 ||
                (history.InitialOnly
                    ? history.InputKey != "" || history.RevisionKey != "" || history.Summary != "" || history.Facts != null
                    : history.InputKey is not { Length: 128 } || history.RevisionKey is not { Length: 192 } || string.IsNullOrWhiteSpace(history.Summary))))
                throw new InvalidDataException("Analyse invalide, dépendances de série incomplètes.");
            if (record.Series is { InitialOnly: false } series)
            {
                string hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ReferenceSummary.Combine(series.Summary, series.Facts))));
                if (!series.RevisionKey.EndsWith(hash, StringComparison.Ordinal) ||
                    !series.RevisionKey.All(char.IsAsciiHexDigitUpper) ||
                    (series.Membership == null ? series.RevisionKey != series.InputKey + hash : !Digest(series.Membership)) || !series.InputKey.All(char.IsAsciiHexDigitUpper) ||
                    ReferenceSummary.Validate(series.Summary, [], true) != series.Summary)
                    throw new InvalidDataException("Analyse invalide, synthèse incohérente.");
            }
            return record;
        }
        catch (JsonException ex) { throw new InvalidDataException("Provenance d’analyse invalide.", ex); }
    }

    /// <summary>Decodes the first frame and keeps all oriented pixels in a rectangular PNG without EXIF.</summary>
    private static async Task<ReferencePreview> FullFrameAsync(Stream source, PhotoFaceDetection? detection, int orientation, CancellationToken token)
    {
        using var frame = new MagickImage();
        await frame.ReadAsync(source, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 }, token);
        if (orientation != 0 && int.Max(1, (int)frame.Orientation) != orientation) throw new InvalidDataException("Orientation incohérente.");
        frame.AutoOrient();
        if (detection != null && (frame.Width != detection.Width || frame.Height != detection.Height))
            throw new InvalidDataException("Dimensions incompatibles avec la détection.");
        frame.Resize(new MagickGeometry(512, 512));
        frame.Strip();
        return new(frame.ToByteArray(MagickFormat.Png), (int)frame.Width, (int)frame.Height);
    }

    /// <summary>Reads unlocalized third-party details without adopting them or guessing from MWG names.</summary>
    private static PublicProjection ExternalPeople(XElement? property)
    {
        // Unidentified labels are documentary data, never pointer targets.
        if (property == null || !property.Descendants(People.Namespace + "PersonId").Any()) return new([], []);
        if (property.Elements().ToArray() is not [var bag] || bag.Name != Rdf + "Bag" || !bag.HasElements)
            throw new InvalidDataException("Aucune personne IPTC avec identifiant durable.");
        PublicProjection result = new([], []);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var item in bag.Elements())
        {
            if (item.Name != Rdf + "li") throw new InvalidDataException("Structure IPTC ambiguë.");
            var resource = Resource(item);
            var ids = GetProperty([resource], People.Namespace + "PersonId");
            if (ids == null) continue;
            var names = GetProperty([resource], People.Namespace + "PersonName");
            if (ids?.Elements().ToArray() is not [var values] || values.Name != Rdf + "Bag" || !values.HasElements ||
                names?.Elements().ToArray() is not [var alt] || alt.Name != Rdf + "Alt" ||
                alt.Elements(Rdf + "li").Where(e => (string?)e.Attribute(XNamespace.Xml + "lang") == "x-default")
                    .ToArray() is not [var label] || label.HasElements || string.IsNullOrWhiteSpace(label.Value))
                throw new InvalidDataException("Identifiant ou nom IPTC absent ou ambigu.");
            foreach (var id in values.Elements())
                if (id.Name != Rdf + "li" || id.HasElements || !Uri.IsWellFormedUriString(id.Value, UriKind.Absolute) ||
                    id.Value.Length > 2048 || !seen.Add(id.Value))
                    throw new InvalidDataException("Identifiant IPTC externe invalide ou dupliqué.");
            result.Persons.Add(values.Elements().Select(e => e.Value).Order(StringComparer.Ordinal).First(), label.Value);
        }
        return result;
    }

    /// <summary>Classifies local freshness without opening the image or requesting a model.</summary>
    public async Task<ReferenceStatus> InspectReferencesAsync(string image, CancellationToken token) =>
        (await InspectAsync(image, token)).Status;

    /// <summary>Collects independent local, collective and revision indicators for a selected scope.</summary>
    public async Task<IReadOnlyList<ReferenceAssessment>> InspectSeriesAsync(IReadOnlyList<string> files, CancellationToken token, bool documentary = false, EnrichmentOptions? policy = null)
    {
        List<ReferenceAssessment> rows = [];
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var row = await InspectAsync(file, token);
            if (documentary && row.Status is ReferenceStatus.Current or ReferenceStatus.Rename)
            {
                try
                {
                    var view = await ObserveAsync(file, "", token, inspect: true);
                    if (view.Old?.Source is { } baseline)
                    {
                        var reader = new XmpFaceCache(ResolveForWrite(file) == file + ".xmp") { Options = policy ?? baseline.Policy };
                        var checkedView = await reader.ObserveAsync(file, "", token, inspect: true);
                        row = row with { Documentary = checkedView.Input.CompanionHash != row.CompanionHash ? "Conflict" :
                            checkedView.Input.ContextKey != baseline.ContextKey || reader.Options.Collective != baseline.Policy.Collective ? "Stale" :
                            checkedView.PendingRecovery || reader.Options.Title != baseline.Policy.Title ||
                            reader.Options.Description != baseline.Policy.Description || reader.Options.Keywords != baseline.Policy.Keywords ||
                            reader.Options.Technical != baseline.Policy.Technical ? "Publish" : "Current" };
                    }
                    else row = row with { Documentary = "Unknown" };
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { row = row with { Documentary = "Error" }; }
            }
            rows.Add(row);
        }
        var scope = ReferenceCampaign.ScopeKey(rows.Select(row => (row.Path, row.Visual)));
        var membership = ReferenceCampaign.ScopeKey(rows.Select(row => (row.Path, "")));
        bool staleContext = rows.Any(r => r.Documentary == "Stale");
        bool incomplete = rows.Any(row => row.Scope == null);
        bool inconsistent = rows.Select(row => row.Revision).Distinct().Count() > 1;
        return rows.Select(row =>
        {
            bool known = row.Membership == membership;
            bool changed = row.Membership != null && !known;
            string history = row.Scope == null ? "Unknown" :
                known && incomplete ? "Incomplete" :
                known && row.Scope != scope ? "Stale" :
                row.Scope == scope && !inconsistent ? "Current" :
                known ? "Incomplete" : "Unknown";
            return row with
            {
                History = history, SelectionChanged = changed,
                CollectiveStale = staleContext || history == "Stale",
                RevisionStale = staleContext || row.RevisionStale || history == "Stale"
            };
        }).ToArray();
    }

    /// <summary>Retains hashes only, so the status list cannot keep large documents or resolved names alive.</summary>
    private async Task<ReferenceAssessment> InspectAsync(string image, CancellationToken token)
    {
        try
        {
            var (input, old, _, _, _) = await ObserveAsync(image, "", token, inspect: true);
            var status = input.EditorialKey == null ? ReferenceStatus.Missing : ReferenceStatus.ClassicOrExternal;
            if (old != null)
            {
                status = ReferenceStatus.Stale;
                if (old.Visual == input.Visual)
                {
                    var context = new PersonReferences(1, 1, input.People, input.Faces);
                    bool termsCurrent = old.ManagedTerms?.All(pair => context.Resolve(pair.Key) == pair.Value) != false;
                    status = termsCurrent && PublicationKey(old, old.Source?.OwnTitle == false ? old.Source.FixedTitle : context.Resolve(old.Text.Title), old.Source?.OwnDescription == false ? old.Source.FixedDescription : context.Resolve(old.Text.Description)) == old.Published
                        ? ReferenceStatus.Current : ReferenceStatus.Rename;
                }
            }
            return new(image, status, input.Visual, old?.Series is { InitialOnly: false } complete ? complete.Scope : null, old?.Series is { InitialOnly: false } series ? series.InputKey + Fingerprint(series.Summary) : null, input.CompanionHash,
                Membership: old?.Series?.Membership, RevisionStale: old != null && (old.Series is not { InitialOnly: false } || status == ReferenceStatus.Stale));
        }
        catch (InvalidDataException ex) when (ex.Message.StartsWith("Analyse invalide", StringComparison.Ordinal) ||
            ex.Message.StartsWith("Provenance d’analyse", StringComparison.Ordinal)) { return new(image, ReferenceStatus.Conflict); }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException or FormatException or ArgumentException or
            InvalidOperationException or OverflowException) { return new(image, ReferenceStatus.InvalidProjection); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(image, ReferenceStatus.Error); }
    }

    /// <summary>Observes the primary projection and optionally enriches it with cached header metadata.</summary>
    private async Task<Observation> ObserveAsync(string image, string configuration, CancellationToken token, bool inspect = false, bool manualPreview = false)
    {
        image = Path.GetFullPath(image);
        if (!IsOriginal(image) || ThumbnailProvidersConfiguration.Current.ContainsDirectory(Path.GetDirectoryName(image)!)) throw new InvalidDataException("Format non pris en charge.");
        var stamp = SourceStamp.Read(image);
        string path = ResolveForWrite(image);
        var bytes = File.Exists(path) ? await XmpSidecarWriter.ReadBytesAsync(path, token) : null;
        if (Options != null && snapshots.TryGetValue(image, out var saved) && saved.Path == path &&
            saved.Input.Stamp == stamp && saved.Input.Configuration == configuration &&
            (bytes == null ? saved.Bytes == null : saved.Bytes != null && bytes.AsSpan().SequenceEqual(saved.Bytes)))
        {
            if (XmpSidecarWriter.Metrics.Value is { } report) Interlocked.Increment(ref report.SnapshotHits);
            return saved;
        }
        var doc = bytes == null ? new XDocument(new XElement(Rdf + "RDF")) : XmpSidecarWriter.Parse(bytes, path);
        var resources = doc.Descendants(Rdf + "RDF").Single().Elements(Rdf + "Description")
            .Where(d => d.Attribute(Rdf + "ID") == null && d.Attribute(Rdf + "nodeID") == null &&
                (string?)d.Attribute(Rdf + "about") is null or "").ToArray();
        if (resources.SelectMany(PropertyNames).Any(n => n.LocalName == "Analysis" && n != Analysis &&
            n.NamespaceName.StartsWith("https://warny.github.io/ImageCatalog/ns/analysis/", StringComparison.Ordinal)))
            throw new InvalidDataException("Provenance d’analyse inconnue.");
        if (manualPreview && bytes == null)
        {
            resources = [new XElement(Rdf + "Description")];
            Original(image, stamp).Merge(resources, resources[0], RestoreMode.Complete, []);
        }
        string? physicalTitle = Editorial(resources, "title"), physicalDescription = Editorial(resources, "description");
        var edits = ReadCorrections(resources, stamp);
        if (edits is { Regions.Length: > 0 } && !inspect)
        {
            await using var stream = File.OpenRead(image);
            if (Convert.ToHexString(await SHA256.HashDataAsync(stream, token)) != edits.Digest)
                throw new IOException("Contenu incompatible avec les zones manuelles.");
        }
        var externalTerms = XmpMerge.Values(XmpMerge.Find(resources, Dublin + "subject"));
        List<string> recovery = [];
        // Preview the exact same recovery plan used by the final guarded publication.
        AnalysisRecord? parsed = null;
        bool pending = false;
        if (Options != null)
        {
            if (resources.Length == 0) resources = [new XElement(Rdf + "Description")];
            var previous = GetProperty(resources, Analysis);
            if (previous != null)
            {
                try { parsed = JsonSerializer.Deserialize<AnalysisRecord>(Literal(previous.Parent!, Analysis)!, Strict); }
                catch (JsonException ex) { throw new InvalidDataException("Provenance d’analyse invalide.", ex); }
            }
            bool protectBag = edits?.Keywords == true || previous != null && parsed?.Source?.Policy.Technical != RestoreMode.Preserve;
            pending = Original(image, stamp).Merge(resources, resources[0], Options.Technical, recovery, protectBag,
                mergeTerms: edits?.Keywords != true && Options.Keywords == EditorialMode.Merge,
                protectTitle: edits?.Title != null, protectDescription: edits?.Description != null);
        }
        var ledger = Previous(resources);
        if (ledger != null)
        {
            var names = GetProperty(resources, People)?.Elements(Rdf + "Bag").Elements(Rdf + "li").ToArray() ?? [];
            if (ledger.Names.Any(name => names.Count(e => !e.HasElements && e.Value == name) != 1))
                throw new InvalidDataException("PersonInImage modifié extérieurement.");
        }
        var details = GetProperty(resources, Details);
        var owned = ledger?.PublicV2;
        PublicProjection projection = new(ExternalPeople(details).Persons, owned?.Faces ?? []);
        var detection = projection.Faces.Count == 0 ? null : ReadSnapshot(image, path, stamp, null, bytes!)
            ?? throw new InvalidDataException("Détection périmée.");
        var cache = detection == null ? null : ReadPayload(GetProperty(resources, Ic + "Detection"))!;
        int orientation = (int?)cache?.Attribute("orientation") ?? (edits is { Regions.Length: > 0 } ? edits.Orientation : 0);
        var regions = GetProperty(resources, Mwg + "Regions");
        var index = regions == null ? [] : Resource(regions).Elements(Mwg + "RegionList").Elements(Rdf + "Bag")
            .Elements(Rdf + "li").Where(e => OccurrenceId(e) != null).ToDictionary(e => OccurrenceId(e)!);
        if (ledger != null) CheckDetails(ledger, details, index);
        if (projection.Persons.Count > 128 || projection.Faces.Count > 256)
            throw new InvalidDataException("Contexte humain trop volumineux.");
        var people = projection.Persons.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new SemanticPerson(p.Key, p.Value)).ToArray();
        if (edits != null)
        {
            foreach (var group in edits.Regions.Where(r => r.Person != null).GroupBy(r => r.Person))
            {
                int person = Array.FindIndex(people, p => p.Uri == group.Key);
                if (person < 0) throw new InvalidDataException("Association de zone obsolète.");
                people[person] = people[person] with { ManualRegions = group.Select(r => r.Bounds).ToArray() };
            }
        }
        var faces = projection.Faces.OrderBy(p => p.Key, StringComparer.Ordinal).Select(pair =>
        {
            var item = index[pair.Key];
            if (Literal(Resource(item), Mwg + "Name") != ledger!.Regions[pair.Key] ||
                CheckGeometry(cache, regions!, item, ledger, pair.Key) || detection!.InferenceVersion == null)
                throw new InvalidDataException("Région historique ou modifiée.");
            return new SemanticFace($"urn:imagecatalog:face:{detection.InferenceVersion:N}:{pair.Key}", pair.Value,
                detection.Occurrences.Single(o => o.Id == pair.Key).Face.Rectangle);
        }).ToArray();
        string visual = Fingerprint(new { stamp, width = detection?.Width, height = detection?.Height, orientation, ids = people.Select(p => p.Uri), faces });

        if (edits is { Regions.Length: > 0 }) visual = Fingerprint(new { visual, edits.Regions });
        string? title = Editorial(resources, "title"), description = Editorial(resources, "description");
        AnalysisRecord? old = null;
        string? corrected = null;
        if (GetProperty(resources, Analysis) is { } entry)
        {
            try { old = ReadAnalysis(entry, physicalTitle, physicalDescription, parsed); }
            catch (InvalidDataException) when (Options?.AdoptEdits == true && !inspect)
            {
                // Verify the private record against the previous rendering before accepting any new literals.
                var candidate = JsonSerializer.Deserialize<AnalysisRecord>(entry.Value, Strict);
                if (candidate?.Source is not { } previous || candidate.Visual != visual) throw;
                var context = new PersonReferences(1, 1, people, faces);
                var priorTitle = previous.OwnTitle ? context.Resolve(candidate.Text.Title) : previous.FixedTitle;
                var priorDescription = previous.OwnDescription ? context.Resolve(candidate.Text.Description) : previous.FixedDescription;
                var valid = ReadAnalysis(entry, priorTitle, priorDescription);
                corrected = Fingerprint(new { valid, title, description });
                old = valid with { Source = previous with {
                    Title = priorTitle == title ? previous.Title : title,
                    Description = priorDescription == description ? previous.Description : description } };
            }
        }
        else if (edits == null && !inspect && Options == null && (title != null || description != null)) throw new InvalidDataException("Texte éditorial externe protégé.");
        bool compatible = old != null && old.Visual == visual && old.Configuration == configuration;
        EditorialSource? source = null;
        string contextual = "";
        if (Options != null)
        {
            var policy = edits == null ? Options : Options with
            {
                Title = edits.Title != null && Options.Title != EditorialMode.Replace ? EditorialMode.Preserve : Options.Title,
                Description = edits.Description != null && Options.Description != EditorialMode.Replace ? EditorialMode.Preserve : Options.Description,
                Keywords = edits.Keywords && Options.Keywords != EditorialMode.Replace ? EditorialMode.Preserve : Options.Keywords
            };
            (source, contextual) = Consolidate(image, resources, Original(image, stamp), policy, old, title, description, people, externalTerms);
            compatible &= old?.Source?.ContextKey == source.ContextKey;
        }
        var input = new ReferenceInput(image, stamp, visual, configuration, people, faces, detection, orientation,
            compatible ? old!.Series : null, compatible ? old!.Text : null,
            corrected ?? (old == null ? (title == null && description == null ? null : Fingerprint(new { title, description })) : Fingerprint(old with { Published = "" })),
            bytes == null ? null : Convert.ToHexString(SHA256.HashData(bytes)), contextual, source?.ContextKey ?? "")
        {
            PublicationOwner = ledger?.Owner,
            Exported = ledger?.Links?.Select(l => new ExportedAssociation($"urn:uuid:{l.Person:D}", l.Name, l.Occurrence, l.Association)).ToArray()
                ?? (owned == null ? [] : owned.Faces.Select(f => new ExportedAssociation(f.Value, owned.Persons[f.Value], f.Key, null))
                    .Concat(owned.Persons.Where(p => !owned.Faces.ContainsValue(p.Key)).Select(p => new ExportedAssociation(p.Key, p.Value, null, null))).ToArray())
        };
        var observation = new Observation(input, old, bytes, path, source)
        {
            Before = new(physicalTitle, physicalDescription, externalTerms), PendingRecovery = pending
        };
        if (Options != null && bytes is not { Length: > 65536 } && (snapshots.Count < 512 || snapshots.ContainsKey(image)))
            snapshots[image] = observation;
        return observation;
    }

    /// <inheritdoc />
    public async Task<ReferenceInput> CaptureAsync(string path, string configuration, CancellationToken token) =>
        (await ObserveAsync(path, configuration, token)).Input;

    /// <inheritdoc />
    public async Task<ReferencePreview> PreviewAsync(ReferenceInput input, CancellationToken token)
    {
        if (XmpSidecarWriter.Metrics.Value is { } report) Interlocked.Increment(ref report.Decodes);
        await using var source = File.OpenRead(input.Path);
        return await FullFrameAsync(source, input.Detection, input.Orientation, token);
    }

    /// <inheritdoc />
    public Task<SidecarWriteResult> PublishAsync(ReferenceInput input, ReferencedText revised, ReferenceHistory history,
        bool simulate, CancellationToken token) => CommitAsync(input, revised, history, true, simulate, token);

    /// <summary>Describes only the three semantic fields from the actual merged RDF tree.</summary>
    private sealed record Fields(string? Title, string? Description, string[] Terms)
    {
        /// <summary>Compares physical values independently of changes to internal provenance.</summary>
        public string Describe(Fields before, EditorialSource? source)
        {
            /// <summary>Labels the observed change without guessing editorial intent.</summary>
            static string Action(string? prior, string? value, bool? owned) =>
                prior == value ? owned == false ? "conservé" : "inchangé" : prior == null ? "créé" : "remplacé";
            string keywords = Terms.SequenceEqual(before.Terms) ? "inchangés" : before.Terms.Length == 0 ? "créés" :
                source?.Policy.Keywords == EditorialMode.Replace ? "remplacés" : "fusionnés";
            return $"Titre ({Action(before.Title, Title, source?.OwnTitle)}) · {Title}\n" +
                $"Description ({Action(before.Description, Description, source?.OwnDescription)}) · {Description}\n" +
                $"Mots-clés ({keywords}) · {string.Join(", ", Terms)}";
        }
    }

    /// <summary>Returns the selected fields only after the guarded writer succeeds.</summary>
    private async Task<SidecarWriteResult> CommitAsync(ReferenceInput input, ReferencedText text, ReferenceHistory? history,
        bool inference, bool simulate, CancellationToken token)
    {
        var observed = await ObserveAsync(input.Path, input.Configuration, token);
        var (current, old, bytes, path, captured) = observed;
        if (current.Stamp != input.Stamp || current.ContextKey != input.ContextKey || current.Visual != input.Visual || current.EditorialKey != input.EditorialKey)
            throw new IOException("Projection ou provenance modifiée depuis la capture.");
        var context = new PersonReferences(1, 1, current.People, current.Faces);
        var terms = context.ResolveKeywords(text.Keywords);
        string title = context.Resolve(text.Title), description = context.Resolve(text.Description);
        var source = inference ? captured : old?.Source;
        string[] additions = [];
        if (inference && source != null)
        {
            var policy = source.Policy;
            var incoming = source.OriginalTerms ?? [];
            bool hasKeywords = source.Keywords.Length + source.Generated.Length > 0 ||
                incoming.Length > 0 && policy.Technical is RestoreMode.Complete or RestoreMode.Reconstruct;
            bool generate = policy.Keywords is EditorialMode.Replace or EditorialMode.Merge ||
                policy.Keywords == EditorialMode.Complete && !hasKeywords;
            var accepted = terms.Where(term => policy.Keywords == EditorialMode.Replace || !Has(source.Suppressed ?? [], term)).DistinctBy(XmpMerge.TermKey).ToArray();
            if (generate) additions = accepted;
            var existing = source.Keywords.Concat(source.ExternalTerms ?? []).Concat(incoming)
                .Select(XmpMerge.TermKey).ToHashSet();
            var owned = source.Introduced ?? [];
            if (generate)
                owned = owned.Concat(accepted.Where(t => !existing.Contains(XmpMerge.TermKey(t)))).DistinctBy(XmpMerge.TermKey).ToArray();
            if (policy.Keywords == EditorialMode.Replace)
                owned = owned.Where(t => Has(accepted, t)).ToArray();
            source = source with
            {
                Generated = generate ? accepted : source.Generated,
                Introduced = owned,
                Suppressed = policy.Keywords == EditorialMode.Replace ? [] : source.Suppressed
            };
        }
        var managed = new Dictionary<string, string>();
        for (int i = 0; i < terms.Length; i++)
        {
            var term = terms[i];
            var template = text.Keywords[i];
            if (!PersonReferences.IsKeywordTemplate(template) || Has(text.Keywords, term)) continue;
            bool alreadyManaged = old?.ManagedTerms?.GetValueOrDefault(template) == term && Has(observed.Before.Terms, term);
            bool introduced = source == null ? !Has(observed.Before.Terms, term) :
                Has(additions, term) && Has(source.Introduced ?? [], term);
            if (introduced || alreadyManaged) managed[template] = term;
        }
        // Merge can leave managed literals from an earlier response in the bag. Preserve their
        // exact templates separately from the new model output, never adopting a user literal.
        if (inference && source != null && source.Policy.Keywords != EditorialMode.Replace && old?.ManagedTerms != null)
        {
            foreach (var (template, literal) in old.ManagedTerms)
                if (observed.Before.Terms.Contains(literal) && !text.Keywords.Contains(literal) &&
                    context.Resolve(template) == literal)
                    managed.TryAdd(template, literal);
            var retainedTemplates = managed.Keys.Except(text.Keywords).ToArray();
            if (retainedTemplates.Length > 0) source = source with { RetainedTemplates = retainedTemplates };
        }
        var managedTerms = inference ? managed : old?.ManagedTerms;
        var record = new AnalysisRecord(history == null ? 1 : 2, input.Visual, input.Configuration, text, "", history, source,
            managedTerms is { Count: > 0 } ? managedTerms : null);
        record = record with { Published = PublicationKey(record, source?.OwnTitle == false ? source.FixedTitle : title,
            source?.OwnDescription == false ? source.FixedDescription : description) };
        // This capture was just byte-checked. The campaign still performs its final series barrier.
        if (inference && !observed.PendingRecovery && old?.Published == record.Published &&
            old.Configuration == record.Configuration && old.Visual == record.Visual && current.CompanionHash != null)
            return new SidecarWriteResult(false, current.CompanionHash) { EditorialKey = current.EditorialKey,
                SemanticResult = observed.Before.Describe(observed.Before, source) };
        Fields retained = observed.Before;
        var result = await XmpSidecarWriter.UpdateAsync(path, (all, target, exists) =>
        {
            if (exists != (bytes != null)) throw new IOException("Compagnon apparu ou disparu.");
            List<string> changes = [];
            var edits = ReadCorrections(all, input.Stamp);
            if (edits != null && inference)
            {
                if (source == null) throw new InvalidDataException("Politique éditoriale requise pour une photo annotée.");
                var next = edits with
                {
                    Title = source.Policy.Title == EditorialMode.Replace ? null : edits.Title,
                    Description = source.Policy.Description == EditorialMode.Replace ? null : edits.Description,
                    Keywords = edits.Keywords && source.Policy.Keywords != EditorialMode.Replace
                };
                if (next != edits) StoreCorrections(all, target, next);
            }
            if (inference && source != null) Original(input.Path, input.Stamp).Merge(all, target, source.Policy.Technical, changes, analysis: edits?.Keywords == true || old != null && old.Source?.Policy.Technical != RestoreMode.Preserve,
                mergeTerms: source.Policy.Keywords == EditorialMode.Merge,
                protectTitle: edits?.Title != null, protectDescription: edits?.Description != null);
            if (!inference && record.ManagedTerms != null)
            {
                record = RefreshTerms(record, all, context);
                record = record with { Published = PublicationKey(record, source?.OwnTitle == false ? source.FixedTitle : title,
                    source?.OwnDescription == false ? source.FixedDescription : description) };
            }
            if (old?.Published != record.Published || old.Configuration != record.Configuration || old.Visual != record.Visual)
            {
                var merge = new XmpMerge(all, target, changes);
                if (source?.OwnTitle != false) WriteEditorial(merge, "title", title);
                if (source?.OwnDescription != false) WriteEditorial(merge, "description", description);
                if (source == null && inference && (old == null || !old.Text.Keywords.SequenceEqual(text.Keywords)))
                    additions = terms;
                if (additions.Length > 0)
                    merge.Apply(XmpMerge.Array(Dublin + "subject", "Bag", additions),
                        source?.Policy.Keywords == EditorialMode.Replace ? MergeAction.Replace : MergeAction.Merge);
                var json = JsonSerializer.Serialize(record);
                if (GetProperty(all, Analysis) is { } existing) existing.Value = json;
                else target.Add(new XElement(Analysis, json));
            }
            var tree = all.ToArray();
            retained = new(Editorial(tree, "title"), Editorial(tree, "description"), XmpMerge.Values(XmpMerge.Find(tree, Dublin + "subject")));
        }, () =>
        {
            if (SourceStamp.Read(input.Path) != input.Stamp || ResolveForWrite(input.Path) != path)
                throw new IOException("Photographie modifiée.");
        }, token, simulate, expected: bytes);
        return result with { SemanticResult = retained.Describe(observed.Before, source), EditorialKey = Fingerprint(record with { Published = "" }) };
    }

    /// <summary>Resolves published templates offline or runs the legacy single-image adapter for independent clients.</summary>
    public async Task<SidecarWriteResult> ProcessReferencesAsync(string image, IReferencedIntelligence? ai,
        string model, string instruction, CancellationToken token, bool simulate = false)
    {
        string key = Fingerprint(new { model, instruction, profile = 6, names = ai?.SendNames == true });
        if (ai != null && ai.Think != "false") key = Fingerprint(new { key, ai.Think });
        if (ai?.ObservationPromptKey is { } prompts) key = Fingerprint(new { key, prompts });
        if (ai != null && ai.GenerationLimit != AnalysisDefaults.GenerationLimit)
            key = Fingerprint(new { key, prediction = ai.GenerationLimit });
        var (input, old, before, companion, _) = await ObserveAsync(image, key, token);
        if (ai == null && before != null && GetProperty(XmpSidecarWriter.Parse(before, companion).Descendants(Rdf + "Description").ToArray(), Manual) != null)
            return await XmpSidecarWriter.UpdateAsync(companion, (nodes, target, _) => RefreshManual(nodes, target, input.Stamp),
                () => { if (SourceStamp.Read(image) != input.Stamp) throw new IOException("Original modifié."); },
                token, simulate, expected: before);
        if (ai == null || input.Revised != null)
        {
            if (old == null || old.Visual != input.Visual) throw new InvalidDataException("Analyse absente ou obsolète.");
            return await CommitAsync(input with { Configuration = old.Configuration }, old.Text, old.Series, false, simulate, token);
        }
        var preview = await PreviewAsync(input, token);
        var context = new PersonReferences(preview.Width, preview.Height, input.People, input.Faces);
        var text = await ai.AnalyzeReferencedAsync(preview.Bytes, context, instruction, token);
        return await CommitAsync(input, text, null, true, simulate, token);
    }
}
