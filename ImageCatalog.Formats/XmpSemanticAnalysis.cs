using ImageCatalog.Core;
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
    string? Membership = null, string History = "Unknown", bool SelectionChanged = false, string Documentary = "Unchecked",
    ConfigurationCheck Configuration = ConfigurationCheck.Unknown, ProjectionCheck Projection = ProjectionCheck.Unknown,
    bool InitialOnly = false)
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

    /// <summary>Preserves the original v1 digest and binds every v2 field to its editorial output.</summary>
    private static string PublicationKey(AnalysisRecord record, string? title, string? description) =>
        record.ManagedTerms != null ? Fingerprint(new { title, description, record.Version, record.Visual, record.Configuration, record.Text, record.Series, record.Source, record.ManagedTerms }) :
        record.Source != null ? Fingerprint(new { title, description, record.Version, record.Visual, record.Configuration, record.Text, record.Series, record.Source }) :
        record.Version == 1 ? Fingerprint(new { title, description, record.Text }) :
        Fingerprint(new { title, description, record.Version, record.Visual, record.Configuration, record.Text, record.Series });

    /// <summary>Resolves the visible fields of a record, keeping those that the policy left to their author.</summary>
    private static (string? Title, string? Description) Render(AnalysisRecord record, PersonReferences context) =>
        (record.Source?.OwnTitle == false ? record.Source.FixedTitle : context.Resolve(record.Text.Title),
            record.Source?.OwnDescription == false ? record.Source.FixedDescription : context.Resolve(record.Text.Description));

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
            if (record.Series is { } series) CheckSeries(series);
            return record;
        }
        catch (JsonException ex) { throw new InvalidDataException("Provenance d’analyse invalide.", ex); }
    }

    /// <summary>Checks that the collective dependencies and their summary belong together.</summary>
    private static void CheckSeries(ReferenceHistory series)
    {
        bool complete = series.InitialOnly
            ? series.InputKey == "" && series.RevisionKey == "" && series.Summary == "" && series.Facts == null
            : series.InputKey is { Length: 128 } && series.RevisionKey is { Length: 192 } && !string.IsNullOrWhiteSpace(series.Summary);
        if (!Digest(series.Scope) || series.Initial == null || series.Width is < 1 or > 512 || series.Height is < 1 or > 512 || !complete)
            throw new InvalidDataException("Analyse invalide, dépendances de série incomplètes.");
        if (series.InitialOnly) return;
        string hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ReferenceSummary.Combine(series.Summary, series.Facts))));
        if (!series.RevisionKey.EndsWith(hash, StringComparison.Ordinal) || !series.RevisionKey.All(char.IsAsciiHexDigitUpper) ||
            (series.Membership == null ? series.RevisionKey != series.InputKey + hash : !Digest(series.Membership)) ||
            !series.InputKey.All(char.IsAsciiHexDigitUpper) || ReferenceSummary.Validate(series.Summary, [], true) != series.Summary)
            throw new InvalidDataException("Analyse invalide, synthèse incohérente.");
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
    public async Task<IReadOnlyList<ReferenceAssessment>> InspectSeriesAsync(IReadOnlyList<string> files, CancellationToken token, bool documentary = false,
        EnrichmentOptions? policy = null, string? configuration = null, Func<ReferenceInput, ProjectionCheck>? projection = null)
    {
        List<ReferenceAssessment> rows = [];
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var row = await InspectAsync(file, token, configuration, projection);
            if (documentary && row.Status is ReferenceStatus.Current or ReferenceStatus.Rename)
                row = row with { Documentary = await InspectDocumentaryAsync(row, policy, token) };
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

    /// <summary>Compares the captured documentary context and policy with the current ones.</summary>
    private async Task<string> InspectDocumentaryAsync(ReferenceAssessment row, EnrichmentOptions? policy, CancellationToken token)
    {
        try
        {
            var view = await ObserveAsync(row.Path, "", token, inspect: true);
            if (view.Old?.Source is not { } baseline) return "Unknown";
            var options = policy ?? baseline.Policy;
            var reader = new XmpFaceCache(ResolveForWrite(row.Path) == row.Path + ".xmp") { Options = options };
            var current = await reader.ObserveAsync(row.Path, "", token, inspect: true);
            if (current.Input.CompanionHash != row.CompanionHash) return "Conflict";
            if (current.Input.ContextKey != baseline.ContextKey || options.Collective != baseline.Policy.Collective) return "Stale";
            return current.PendingRecovery || options.Title != baseline.Policy.Title || options.Description != baseline.Policy.Description ||
                options.Keywords != baseline.Policy.Keywords || options.Technical != baseline.Policy.Technical ? "Publish" : "Current";
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return "Error"; }
    }

    /// <summary>Retains hashes only, so the status list cannot keep large documents or resolved names alive.</summary>
    private async Task<ReferenceAssessment> InspectAsync(string image, CancellationToken token,
        string? configuration = null, Func<ReferenceInput, ProjectionCheck>? projection = null)
    {
        try
        {
            var (input, old, _, _, _) = await ObserveAsync(image, "", token, inspect: true);
            var status = Classify(input, old);
            var complete = old?.Series is { InitialOnly: false } series ? series : null;
            return new(image, status, input.Visual, complete?.Scope, complete == null ? null : complete.InputKey + Fingerprint(complete.Summary),
                input.CompanionHash, Membership: old?.Series?.Membership,
                RevisionStale: old != null && (complete == null || status == ReferenceStatus.Stale),
                Configuration: old == null || configuration == null ? ConfigurationCheck.Unknown :
                    old.Configuration == configuration ? ConfigurationCheck.Compatible : ConfigurationCheck.Changed,
                Projection: projection?.Invoke(input) ?? ProjectionCheck.Unknown, InitialOnly: old?.Series?.InitialOnly == true);
        }
        catch (InvalidDataException ex) when (ex.Message.StartsWith("Analyse invalide", StringComparison.Ordinal) ||
            ex.Message.StartsWith("Provenance d’analyse", StringComparison.Ordinal)) { return new(image, ReferenceStatus.Conflict); }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException or FormatException or ArgumentException or
            InvalidOperationException or OverflowException) { return new(image, ReferenceStatus.InvalidProjection); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(image, ReferenceStatus.Error); }
    }

    /// <summary>Distinguishes an obsolete analysis from one whose names only need to be resolved again.</summary>
    private static ReferenceStatus Classify(ReferenceInput input, AnalysisRecord? old)
    {
        if (old == null) return input.EditorialKey == null ? ReferenceStatus.Missing : ReferenceStatus.ClassicOrExternal;
        if (old.Visual != input.Visual) return ReferenceStatus.Stale;
        var context = new PersonReferences(1, 1, input.People, input.Faces);
        if (old.ManagedTerms?.Any(pair => context.Resolve(pair.Key) != pair.Value) == true) return ReferenceStatus.Rename;
        var (title, description) = Render(old, context);
        return PublicationKey(old, title, description) == old.Published ? ReferenceStatus.Current : ReferenceStatus.Rename;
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

    /// <summary>Identifies the effective inference settings while preserving the digests of default values.</summary>
    private static string ConfigurationKey(IReferencedIntelligence? ai, string model, string instruction)
    {
        string key = Fingerprint(new { model, instruction, profile = 6, names = ai?.SendNames == true });
        if (ai == null) return key;
        if (ai.Think != "false") key = Fingerprint(new { key, ai.Think });
        if (ai.ObservationPromptKey is { } prompts) key = Fingerprint(new { key, prompts });
        if (ai.GenerationLimit != AnalysisDefaults.GenerationLimit)
            key = Fingerprint(new { key, prediction = ai.GenerationLimit });
        return key;
    }

    /// <summary>Resolves published templates offline or runs the legacy single-image adapter for independent clients.</summary>
    public async Task<SidecarWriteResult> ProcessReferencesAsync(string image, IReferencedIntelligence? ai,
        string model, string instruction, CancellationToken token, bool simulate = false)
    {
        string key = ConfigurationKey(ai, model, instruction);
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
