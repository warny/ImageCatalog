using ImageCatalog.Core;

namespace ImageCatalog.Formats;

/// <summary>Shares selection leases, pipeline scheduling and checkpoint finalization across both clients.</summary>
public static class ReferenceRunner
{
    /// <summary>Uses the campaign identity algorithm for explicit checks without opening checkpoints or running inference.</summary>
    public static string ObservationConfiguration(IReferenceModel model, string tag, Uri endpoint, int window, RunSettings settings) =>
        CampaignIdentity.ConfigurationKey(model, tag, endpoint, window, settings);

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
        if ((consolidation.Model ?? model).SendNames != model.SendNames) throw new ArgumentException("Politique de divulgation incompatible.");
        var files = selection.Select(Path.GetFullPath).Order(StringComparer.Ordinal).ToArray();
        if (files.Length == 0) throw new InvalidDataException("Aucune photographie sélectionnée.");
        enrichment ??= new();
        var identity = CampaignIdentity.Create(model, tag, endpoint, window, naming, settings, files, consolidation, enrichment.Collective);
        var factory = new ImageFileFactory(new XmpSidecarWriter(naming == "append"));
        var extensions = ImageSelection.ExtensionsForStateValidation;
        var path = StateSession.Resolve(statePath, directory, extensions);
        using var session = await StateSession.OpenActiveAsync(path, identity.Checkpoint, force, factory, files, extensions, token);
        opened?.Invoke(session.Path);
        report ??= new();
        report.Selected = files.Length;
        report.Simulated = simulate;
        if (force)
        {
            session.State.ForceReferenceInference = true;
            await session.Store.SaveAsync(session.State, token);
        }
        var campaign = new ReferenceCampaign(new XmpFaceCache(naming == "append") { Options = enrichment }, model,
            identity.Configuration, session.State.ForceReferenceInference, report, reconcile)
        {
            Collective = enrichment.Collective, CheckProjection = checkProjection,
            PrepareProjection = simulate || consolidation.Only ? null : prepareProjection,
            Consolidation = consolidation, SummaryKey = identity.SummaryKey, RevisionKey = identity.RevisionKey
        };
        var pipeline = new CatalogPipeline(factory, null, diagnostic, detection, detected, saveDetection, sidecarPublished: published, references: campaign,
            parallelFailures: parallelFailures);
        return await ExecuteAsync(() => session.ExecuteAsync(pipeline, files, settings, simulate, token, progress), files.Length, report, simulate);
    }

    /// <summary>Collects the I/O metrics of the campaign and records how it ended.</summary>
    private static async Task<RunCompletion> ExecuteAsync(Func<Task<RunCompletion>> run, int selected, ReferenceReport report, bool simulate)
    {
        var previous = XmpSidecarWriter.Metrics.Value;
        XmpSidecarWriter.Metrics.Value = report;
        try
        {
            var result = await run();
            report.Completed = true;
            return result;
        }
        catch (OperationCanceledException)
        {
            report.Cancelled = true;
            throw;
        }
        catch (Exception ex) when (!simulate && report.Partial)
        {
            throw new IOException($"Publication partielle ({report.Created + report.Modified}/{selected}). Reprendre la campagne. {ex.Message}", ex);
        }
        finally { XmpSidecarWriter.Metrics.Value = previous; }
    }
}
