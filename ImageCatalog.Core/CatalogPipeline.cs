using System.Diagnostics;

namespace ImageCatalog.Core;

/// <summary>
/// Pipeline for processing image files with AI analysis.
/// Reads images, analyzes them with an AI model, and writes metadata to XMP sidecar files.
/// </summary>
internal sealed class CatalogPipeline(IImageFileFactory factory, ICheckpointFixture? fixture, Action<string>? log = null,
    FaceDetectionService? faceDetection = null, Action<IReadOnlyList<PhotoFaceDetection>>? facesDetected = null,
    Func<PhotoFaceDetection, CancellationToken, Task>? saveFace = null,
    Func<string, ConfirmedPhotographContext?>? confirmedContext = null,
    Func<string, CancellationToken, Task>? sidecarPublished = null, ReferenceCampaign? references = null,
    Action<AggregateException>? parallelFailures = null)
{
    private readonly PipelineDependencies dependencies = new(factory, fixture, log, faceDetection, facesDetected, saveFace,
        confirmedContext, sidecarPublished, references, parallelFailures);

    /// <summary>
    /// Runs the complete image analysis pipeline.
    /// Reads all images, analyzes each with AI, generates context summaries, and revises descriptions.
    /// Writes validated metadata to XMP sidecar files for each image.
    /// </summary>
    /// <param name="files">List of image file paths to process</param>
    /// <param name="settings">Configuration settings for the pipeline (workers, queue size, context limit)</param>
    /// <param name="store">State store for persisting analysis results between runs</param>
    /// <param name="state">Current run state containing previously cached photos</param>
    /// <param name="dryRun">If true, analyzes but does not write XMP files</param>
    /// <param name="cancellationToken">Token to cancel the operation</param>
    /// <param name="progress">Optional structured reporting for pipeline clients.</param>
    /// <param name="reportCompletion">Whether the pipeline owns the terminal progress notification.</param>
    /// <exception cref="ArgumentOutOfRangeException">When settings have invalid values</exception>
    /// <exception cref="InvalidOperationException">When multiple images share the same XMP file</exception>
    public async Task RunAsync(IReadOnlyList<string> files, RunSettings settings, StateStore store,
        RunState state, bool dryRun, CancellationToken cancellationToken, IProgress<AnalysisProgress>? progress = null, bool reportCompletion = true)
    {
        AnalysisDefaults.ValidateWorkers(settings);
        if (files.Count == 0) return;
        if (files.Select(factory.SidecarPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new InvalidOperationException("Plusieurs images partagent le même XMP. Utiliser --sidecar-naming append.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = linked.Token;
        using var checkpoint = new PipelineCheckpoint(state, store);
        var reporting = new PipelineProgress(progress, files.Count, dryRun, faceDetection is not null);
        var contexts = new ConfirmedContexts(confirmedContext);

        var detectedSources = await new FaceDetectionStage(dependencies, reporting).RunAsync(files, dryRun, token);
        contexts.Capture(files, token);
        await PrepareReferencesAsync(files, state, token);
        reporting.IsResuming = state.Photos.Count > 0;

        await new PhotoAnalysisStage(dependencies, settings, checkpoint, reporting, contexts, detectedSources).RunAsync(files, linked);
        // Barrier: every image has been read and analyzed before context/revision/writes.
        await ConsolidateAsync(files, settings, checkpoint, reporting, contexts, token);

        var publication = new PublicationStage(dependencies, checkpoint, reporting, contexts);
        await publication.VerifyAsync(files, dryRun, token);
        if (dryRun) log?.Invoke("Simulation terminée : aucun XMP écrit.");
        else await publication.WriteAsync(files, token);
        token.ThrowIfCancellationRequested();
        if (references != null) checkpoint.CopyMetrics(references.Report);
        if (reportCompletion) reporting.Complete();
    }

    /// <summary>Captures the referenced series before any inference.</summary>
    private async Task PrepareReferencesAsync(IReadOnlyList<string> files, RunState state, CancellationToken token)
    {
        if (references == null) return;
        if (confirmedContext != null) throw new InvalidOperationException("Modes nominatifs incompatibles.");
        var capture = Stopwatch.StartNew();
        await references.PrepareAsync(files, state, token);
        references.Report.CaptureMs = capture.Elapsed.TotalMilliseconds;
    }

    /// <summary>Synthesizes the series and revises its photographs unless consolidation is disabled.</summary>
    private async Task ConsolidateAsync(IReadOnlyList<string> files, RunSettings settings, PipelineCheckpoint checkpoint,
        PipelineProgress reporting, ConfirmedContexts contexts, CancellationToken token)
    {
        var timing = Stopwatch.StartNew();
        if (references != null && references.Report.Analyzed != 0) await references.BarrierAsync(token);
        var revision = new RevisionStage(dependencies, settings, checkpoint, reporting);
        if (references is { Consolidation.Enabled: false })
        {
            await revision.KeepInitialAsync(files, token);
            return;
        }
        var context = await new SeriesContextStage(dependencies, settings, checkpoint, reporting, contexts).RunAsync(files, timing, token);
        await revision.RunAsync(files, context, token);
    }
}
