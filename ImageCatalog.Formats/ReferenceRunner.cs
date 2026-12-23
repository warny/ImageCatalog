using ImageCatalog.Core;
using System.Security.Cryptography;
using System.Text.Json;

namespace ImageCatalog.Formats;

/// <summary>Shares selection leases, pipeline scheduling and checkpoint finalization across both clients.</summary>
public static class ReferenceRunner
{
    /// <summary>Runs a versioned campaign with deterministic photo numbering and bounded pipeline workers.</summary>
    public static async Task<RunCompletion> RunAsync(string directory, IReadOnlyList<string> selection,
        IReferenceModel model, string tag, Uri endpoint, int window, string naming, string statePath,
        RunSettings settings, bool force, bool simulate, CancellationToken token,
        Action<string>? opened = null, IProgress<AnalysisProgress>? progress = null, Action<string>? diagnostic = null,
        Func<string, CancellationToken, Task>? published = null, ReferenceReport? report = null,
        Func<string, SidecarWriteResult, CancellationToken, Task>? reconcile = null, EnrichmentOptions? enrichment = null,
        Action<AggregateException>? parallelFailures = null, Action<ReferenceInput>? checkProjection = null,
        FaceDetectionService? detection = null, Action<IReadOnlyList<PhotoFaceDetection>>? detected = null,
        Func<PhotoFaceDetection, CancellationToken, Task>? saveDetection = null,
        Func<ReferenceInput, CancellationToken, Task<bool>>? prepareProjection = null, ConsolidationOptions? consolidation = null)
    {
        consolidation ??= new();
        if (consolidation.Only && (!consolidation.Enabled || force || detection != null))
            throw new ArgumentException("La consolidation seule exige des observations existantes, sans nouvelle détection ni réanalyse forcée.");
        var reducer = consolidation.Model ?? model;
        if (reducer.SendNames != model.SendNames) throw new ArgumentException("Politique de divulgation incompatible.");
        // Preserve the serialized null PromptKey of existing default-prompt campaigns.
        string reductionKey = consolidation.Model == null ? "" : Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { consolidation.Tag, reducer.Think, reducer.GenerationLimit, PromptKey = (string?)null })));
        string summaryKey = reductionKey + (enrichment?.Collective == false ? null : reducer.SummaryPromptKey);
        string revisionKey = reductionKey + reducer.RevisionPromptKey;
        var files = selection.Select(Path.GetFullPath).Order(StringComparer.Ordinal).ToArray();
        if (files.Length == 0) throw new InvalidDataException("Aucune photographie sélectionnée.");
        var factory = new ImageFileFactory(new XmpSidecarWriter(naming == "append"));
        string configuration = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            mode = "references/6-unified/2", model.SendNames, preview = "oriented-fit-512/1", tag, endpoint = endpoint.AbsoluteUri,
            window, settings.Instruction, temperature = 0, prediction = model.GenerationLimit
        })));
        if (model.ObservationPromptKey is { } prompts)
            configuration = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { configuration, prompts })));
        if (model.Think != "false")
            configuration = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { configuration, model.Think })));
        string key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            configuration, files, naming, settings.ContextBatchChars
        })));
        if (consolidation.Enabled && (summaryKey != reductionKey || revisionKey != reductionKey))
            key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { key, summaryKey, revisionKey })));
        if (reductionKey.Length != 0 || !consolidation.Enabled || consolidation.Only)
            key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { key, reductionKey, consolidation.Enabled, consolidation.Only })));
        var extensions = ImageSelection.ExtensionsForStateValidation;
        var path = StateSession.Resolve(statePath, directory, extensions);
        using var session = await StateSession.OpenActiveAsync(path, key, force, factory, files, extensions, token);
        opened?.Invoke(session.Path);
        report ??= new();
        report.Selected = files.Length;
        report.Simulated = simulate;
        if (force)
        {
            session.State.ForceReferenceInference = true;
            await session.Store.SaveAsync(session.State, token);
        }
        enrichment ??= new();
        var campaign = new ReferenceCampaign(new XmpFaceCache(naming == "append") { Options = enrichment }, model, configuration,
            session.State.ForceReferenceInference, report, reconcile) {
                Collective = enrichment.Collective, CheckProjection = checkProjection,
                PrepareProjection = simulate || consolidation.Only ? null : prepareProjection,
                Consolidation = consolidation, SummaryKey = summaryKey, RevisionKey = revisionKey
            };
        var pipeline = new CatalogPipeline(factory, null, diagnostic, detection, detected, saveDetection, sidecarPublished: published, references: campaign,
            parallelFailures: parallelFailures);
        var previous = XmpSidecarWriter.Metrics.Value;
        XmpSidecarWriter.Metrics.Value = report;
        try
        {
            var result = await session.ExecuteAsync(pipeline, files, settings, simulate, token, progress);
            report.Completed = true;
            return result;
        }
        catch (OperationCanceledException)
        {
            report.Cancelled = true;
            throw;
        }
        catch (Exception ex) when (!simulate && report.Partial && ex is not OperationCanceledException)
        {
            throw new IOException($"Publication partielle ({report.Created + report.Modified}/{files.Length}). Reprendre la campagne. {ex.Message}", ex);
        }
        finally { XmpSidecarWriter.Metrics.Value = previous; }
    }
}
