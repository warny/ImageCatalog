using System.Text.Json;

namespace ImageCatalog.Core;

/// <summary>Durable inputs and results of one referenced revision. No resolved names are retained.</summary>
public sealed record ReferenceHistory(ReferencedText Initial, string InputKey, string Summary, string RevisionKey,
    int Width, int Height, string Scope,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Facts = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Membership = null);

/// <summary>Immutable observation for an individual file, excluding the potentially large sidecar bytes.</summary>
public sealed record ReferenceInput(string Path, SourceStamp Stamp, string Visual, string Configuration,
    SemanticPerson[] People, SemanticFace[] Faces, PhotoFaceDetection? Detection, int Orientation,
    ReferenceHistory? History, ReferencedText? Revised, string? EditorialKey, string? CompanionHash);

/// <summary>Complete oriented preview with actual encoded dimensions.</summary>
public sealed record ReferencePreview(byte[] Bytes, int Width, int Height);

/// <summary>Identifies the representation used in CachedPhoto.Initial and Revised.</summary>
public sealed record ReferenceCheckpoint(int Version, string Visual, string Configuration, int Width, int Height);

/// <summary>Provides format-specific observations and conditional publication to the shared pipeline.</summary>
public interface IReferenceStore
{
    /// <summary>Captures and validates a single companion.</summary>
    Task<ReferenceInput> CaptureAsync(string path, string configuration, CancellationToken token);
    /// <summary>Produces a full-field oriented preview.</summary>
    Task<ReferencePreview> PreviewAsync(ReferenceInput input, CancellationToken token);
    /// <summary>Publishes only against the observed dependencies.</summary>
    Task<SidecarWriteResult> PublishAsync(ReferenceInput input, ReferencedText revised, ReferenceHistory history,
        bool simulate, CancellationToken token);
}

/// <summary>Supplies photo-specific authority to the revision phase.</summary>
public interface IReferenceModel : IPhotoIntelligence, IReferencedIntelligence
{
    /// <summary>Produces a structured reduction restricted to the supplied subset.</summary>
    Task<string> SummarizeReferencesAsync(IReadOnlyList<string> group, string instruction, bool final, CancellationToken token);

    /// <summary>Revises only the local observation with validated collective context.</summary>
    Task<ReferencedText> ReviseReferencesAsync(PhotoText local, PersonReferences references, string context,
        string instruction, CancellationToken token);
}

/// <summary>Adapts the shared pipeline stages to persistent pointers without exposing names to the model.</summary>
public sealed class ReferenceCampaign(IReferenceStore store, IReferenceModel model, string configuration, bool force, ReferenceReport report,
    Func<string, SidecarWriteResult, CancellationToken, Task>? reconcile = null)
{
    internal ReferenceReport Report => report;
    internal IReferenceModel Model => model;
    internal Dictionary<string, string> ObservationPaths { get; } = new();
    private string membership = "";
    private string scopeKey = "";

    /// <summary>Hashes ordered paths and visual inputs locally, without publishing paths.</summary>
    public static string ScopeKey(IEnumerable<(string Path, string Visual)> entries) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            entries.Select(e => new { e.Path, e.Visual }))));

    private readonly HashSet<string> published = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReferenceInput> inputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> aliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> photographs = new(StringComparer.Ordinal);

    /// <summary>Captures the whole scope before inference and rebuilds stable collective aliases.</summary>
    internal async Task PrepareAsync(IReadOnlyList<string> files, RunState state, CancellationToken token)
    {
        foreach (string path in files.Order(StringComparer.Ordinal))
        {
            var input = await store.CaptureAsync(path, configuration, token);
            inputs.Add(path, input);
            photographs.Add(path, FormattableString.Invariant($"IC_I{photographs.Count + 1}"));
            if (state.Photos.TryGetValue(path, out var item) && item.Stamp == input.Stamp &&
                item.References is { Version: 1 } cached && cached.Visual == input.Visual && cached.Configuration == configuration)
            {
                if (cached.Width is < 1 or > 512 || cached.Height is < 1 or > 512)
                    throw new InvalidDataException("Dimensions d’aperçu invalides dans le checkpoint.");
                Validate(input, item.Initial);
                if (item.Revised != null) Validate(input, item.Revised);
                continue;
            }
            state.Photos.Remove(path);
            if (!force && input.History is { } history && input.Revised is { } revised)
            {
                var initial = ToPhoto(history.Initial);
                Validate(input, initial);
                Validate(input, ToPhoto(revised));
                state.Photos[path] = new(input.Stamp, initial, ToPhoto(revised), history.RevisionKey,
                    References: new(1, input.Visual, configuration, history.Width, history.Height));
            }
        }
        membership = ScopeKey(inputs.Keys.Select(path => (path, "")));
        scopeKey = ScopeKey(inputs.Select(p => (p.Key, p.Value.Visual)));
        foreach (var uri in inputs.Values.SelectMany(i => i.People).Select(p => p.Uri).Distinct().Order(StringComparer.Ordinal))
            aliases.Add(uri, FormattableString.Invariant($"IC_P{aliases.Count + 1}"));
    }

    /// <summary>Rejects corrupt checkpoint templates before they can influence a summary.</summary>
    private static void Validate(ReferenceInput input, PhotoText text)
    {
        if (text == null) throw new InvalidDataException("Template manquant dans le checkpoint.");
        var refs = new PersonReferences(1, 1, input.People, input.Faces);
        _ = refs.Resolve(text.Title);
        _ = refs.Resolve(text.Description);
        refs.ValidateLocalKeywords(text.Keywords);
    }

    /// <summary>Uses the shared checkpoint envelope with explicit template versioning.</summary>
    private static PhotoText ToPhoto(ReferencedText text) => new(text.Title, text.Description, text.Keywords);

    /// <summary>Does not retain raster buffers beyond the bounded producer queue.</summary>
    internal Task<ReferencePreview> PreviewAsync(string path, CancellationToken token) => store.PreviewAsync(inputs[path], token);

    /// <summary>Keeps individual alias numbering independent of campaign membership.</summary>
    internal async Task<CachedPhoto> AnalyzeAsync(string path, ReferencePreview preview, string instruction, CancellationToken token)
    {
        var input = inputs[path];
        var refs = new PersonReferences(preview.Width, preview.Height, input.People, input.Faces);
        var text = ToPhoto(await model.AnalyzeReferencedAsync(preview.Bytes, refs, instruction, token));
        await VerifyAsync(path, token);
        Validate(input, text);
        Interlocked.Increment(ref report.Analyzed);
        return new(input.Stamp, text, References: new(1, input.Visual, configuration, preview.Width, preview.Height));
    }

    /// <summary>Restricts collective aliases to people in this photo and qualifies each occurrence.</summary>
    private PersonReferences Scope(string path, CachedPhoto photo)
    {
        var input = inputs[path];
        return new(photo.References!.Width, photo.References.Height, input.People, input.Faces, aliases, photographs[path]);
    }

    /// <summary>Removes persistent targets before any observation enters an Ollama prompt.</summary>
    internal string Observation(string path, CachedPhoto photo)
    {
        var scope = Scope(path, photo);
        var json = JsonSerializer.Serialize(new { image = photographs[path], projection = JsonSerializer.Deserialize<JsonElement>(scope.Json),
            observation = scope.Aliased(photo.Initial) });
        ObservationPaths.Add(json, path);
        return json;
    }

    /// <summary>Checks URLs in reduced text against known human identities before redistribution.</summary>
    internal void CheckLinks(string json)
    {
        if (!json.Contains("://", StringComparison.Ordinal)) return;
        foreach (System.Text.RegularExpressions.Match link in System.Text.RegularExpressions.Regex.Matches(
            json, @"[a-zA-Z][a-zA-Z0-9+.-]*://[^""\\\s]+", System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(1)))
            if (aliases.ContainsKey(link.Value.TrimEnd('.', ',', ')', '!', '?')))
                throw new InvalidDataException("Identifiant humain dans la synthèse.");
    }

    /// <summary>Restores only a validated common summary for exactly the same scope and inputs.</summary>
    internal string? RestoreSummary(string key, RunState state)
    {
        if (force || inputs.Values.Any(i => i.History?.InputKey != key)) return null;
        var common = inputs.Values.First().History!.Summary;
        if (inputs.Values.Any(i => i.History!.Summary != common)) return null;
        state.LocalFacts = inputs.Values.Where(i => i.History!.Facts != null)
            .ToDictionary(i => photographs[i.Path], i => i.History!.Facts!);
        return common;
    }

    /// <summary>Projects only evidence for this exact photograph.</summary>
    internal string Local(string path, RunState state, string observation) =>
        ReferenceSummary.Local(state.Context!, state.LocalFacts?.GetValueOrDefault(photographs[path]), observation);

    /// <summary>Checks collective dependencies at a bounded number of barriers.</summary>
    internal async Task BarrierAsync(CancellationToken token)
    {
        report.Barriers++;
        foreach (var path in inputs.Keys) await VerifyAsync(path, token);
    }

    /// <summary>Revision receives the common setting and only its own qualified pointers.</summary>
    internal async Task<PhotoText> ReviseAsync(string path, CachedPhoto photo, string context, string instruction, CancellationToken token)
    {
        var scope = Scope(path, photo);
        var text = ToPhoto(await model.ReviseReferencesAsync(scope.Aliased(photo.Initial), scope, context, instruction, token));
        await VerifyAsync(path, token);
        Validate(inputs[path], text);
        Interlocked.Increment(ref report.Revised);
        return text;
    }

    /// <summary>Rechecks the collective barrier while allowing name-only changes.</summary>
    internal async Task VerifyAsync(string path, CancellationToken token)
    {
        Interlocked.Increment(ref report.Verifications);
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        var current = await store.CaptureAsync(path, configuration, token);
        Interlocked.Add(ref report.VerificationTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
        if (current.Visual != inputs[path].Visual || current.Stamp != inputs[path].Stamp ||
            (!published.Contains(path) && current.EditorialKey != inputs[path].EditorialKey))
        {
            report.Obsolete = true;
            throw new IOException("Dépendance de série modifiée. Reprendre l’analyse.");
        }
    }

    /// <summary>Writes both phases together for reuse after temporary state cleanup.</summary>
    internal async Task<SidecarWriteResult> PublishAsync(string path, CachedPhoto photo, RunState state, bool simulate, CancellationToken token)
    {
        var revised = photo.Revised!;
        var initial = photo.Initial;
        var result = await store.PublishAsync(inputs[path], new(revised.Title, revised.Description, revised.Keywords),
            new(new(initial.Title, initial.Description, initial.Keywords), state.ContextInputKey!, state.Context!,
                photo.ContextKey!, photo.References!.Width, photo.References.Height, scopeKey, state.LocalFacts?.GetValueOrDefault(photographs[path]), membership), simulate, token);
        if (!simulate) published.Add(path);
        if (!result.Changed) report.Unchanged++;
        else if (inputs[path].CompanionHash == null) report.Created++;
        else report.Modified++;
        if (!simulate && reconcile != null) await reconcile(path, result, token);
        return result;
    }
}

/// <summary>Collects non-nominative phase counters. In simulation writes are predictions.</summary>
public sealed class ReferenceReport
{
    public int Selected, Excluded, Analyzed, ReusedInitial, Summaries, ReusedSummaries, Revised, ReusedRevisions;
    public int Created, Modified, Unchanged, Errors, CatalogErrors, Indexed;
    public bool Cancelled, Obsolete, Completed, Simulated;
    public bool Partial => !Simulated && !Completed && Created + Modified > 0;
    public bool IndexPending => CatalogErrors > 0;
    public int Checkpoints, Verifications, Barriers, Decodes, CompanionReads;
    internal long VerificationTicks;
    public double VerificationMs => VerificationTicks * 1000d / System.Diagnostics.Stopwatch.Frequency;
    public long SerializedBytes, WrittenBytes, MaxBytes;
    public double SerializationMs, WriteMs, LockMs;
    public double AverageBytes => Checkpoints == 0 ? 0 : (double)SerializedBytes / Checkpoints;
    public double CaptureMs, ObservationsMs, SummaryMs, PublicationMs, CheckpointMs;

    /// <summary>Formats the counters shared by desktop and diagnostic consumers.</summary>
    public override string ToString() =>
        $"{Selected} photos · analyses {Analyzed} ({ReusedInitial} reprises) · synthèses {Summaries} ({ReusedSummaries} reprises) · " +
        $"révisions {Revised} ({ReusedRevisions} reprises) · XMP créés {Created}, modifiés {Modified}, inchangés {Unchanged} · indexés {Indexed}, en attente catalogue {CatalogErrors}";
}
