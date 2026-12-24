using ImageCatalog.Faces;
using System.Net.Http;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Ollama;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Captures a run's inputs before control is returned to the user.</summary>
public sealed record AnalysisRequest(string Directory, IReadOnlyList<string> Files, string Instruction,
    CatalogPreferences Preferences, bool Force, bool FacesOnly = false, bool ResolveOnly = false, ReferenceReport? Report = null, ImageCatalog.Formats.Metadata.RestoreMode? Restoration = null, Conversation? History = null, bool ConsolidateOnly = false);

/// <summary>Executes an independent run with its own cancellation and reporting.</summary>
public interface IAnalysisRunner
{
    /// <summary>Executes the request and returns after the final checkpoint or write.</summary>
    Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
        Action<string> diagnostic, CancellationToken token);

    /// <summary>Reports validated face outcomes separately from display progress.</summary>
    Task RunWithFacesAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
        Action<string> diagnostic, Action<IReadOnlyList<FaceDetectionOutcome>> publishFaces, CancellationToken token) =>
        RunAsync(request, progress, stateOpened, diagnostic, token);
}

/// <summary>Adapts the desktop session to the existing catalog pipeline.</summary>
public sealed class AnalysisRunner(Func<HttpMessageHandler>? handler = null) : IAnalysisRunner
{
    /// <inheritdoc />
    public Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
        Action<string> diagnostic, CancellationToken token) =>
        RunWithFacesAsync(request, progress, stateOpened, diagnostic, _ => { }, token);

    /// <inheritdoc />
    public Task RunWithFacesAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
        Action<string> diagnostic, Action<IReadOnlyList<FaceDetectionOutcome>> publishFaces, CancellationToken token) =>
        Task.Run(() => ExecuteAsync(request, progress, stateOpened, diagnostic, publishFaces, token), token);

    /// <summary>Prepares the shared services and executes the captured processing mode.</summary>
    private async Task ExecuteAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
        Action<string> diagnostic, Action<IReadOnlyList<FaceDetectionOutcome>> publishFaces, CancellationToken token)
    {
        var session = new AnalysisSession(request, progress, diagnostic, publishFaces, token);
        using var detector = session.DetectsFaces
            ? new CachedFaceDetector<YuNetFaceDetector>(session.Cache, YuNetFaceDetector.Identity(), () => new(),
                request.Preferences.ForceFaceDetection, diagnostic) : null;
        using var lazyModel = new LazyCatalogDetector<YuNetFaceDetector>(() => new());
        var catalogDetector = await ConnectCatalogAsync(session, detector, lazyModel);
        var faces = (catalogDetector ?? detector) is { } selected ? new FaceDetectionService(selected) : null;
        if (request.FacesOnly)
        {
            await new FaceDetectionRun(session, faces!).RunAsync();
            return;
        }
        var report = request.Report ?? new ReferenceReport();
        report.Selected = request.Files.Count;
        var catalog = new CatalogReconciler(session, report);
        if (request.ResolveOnly) await new OfflineMetadataRun(session, report, catalog).RunAsync();
        else await AnalyzeAsync(session, report, catalog, faces, stateOpened);
    }

    /// <summary>Prepares the indexer of the captured catalog when the operation can use it.</summary>
    /// <returns>The catalog-aware detector that replaces the companion cache, or null to keep it.</returns>
    private static async Task<IFaceDetector?> ConnectCatalogAsync(AnalysisSession session, IFaceDetector? detector,
        LazyCatalogDetector<YuNetFaceDetector> model)
    {
        var (request, preferences) = (session.Request, session.Preferences);
        if (preferences.ActiveCatalogPath is not { } catalogPath || request.ResolveOnly && preferences.ActiveCatalog == null) return null;
        var catalog = preferences.ActiveCatalog ??
            CatalogConnectionViewModel.OpenForOperation(catalogPath, migrate: !preferences.DryRun);
        var root = ResolveRoot(catalog, request);
        bool append = preferences.Naming == "append";
        if (preferences.DryRun && request.FacesOnly)
            return preferences.ForceFaceDetection ? model :
                new PassiveThenInfer(new(YuNetFaceDetector.Identity()), new(catalog, 0), append, model);
        if (root is null) return null;
        if (!preferences.DryRun && !request.ResolveOnly)
            await new CatalogIndexer(catalog, root, append).RunAsync(request.Files, session.Token, session.Diagnostic);
        bool detect = session.DetectsFaces;
        session.Indexing = new CatalogIndexer(catalog, root, append,
            detect ? YuNetFaceDetector.Identity() : null, detect ? model : null, new FacePreviewExtractor());
        return detect && !preferences.DryRun
            ? session.Indexing.ForAnalysis(session.Diagnostic, preferences.ForceFaceDetection ? detector : null) : null;
    }

    /// <summary>Finds the storage root and identifies a lost catalog connection.</summary>
    private static StorageRoot? ResolveRoot(CatalogStore catalog, AnalysisRequest request)
    {
        var preferences = request.Preferences;
        try { return catalog.ResolveRoot(request.Directory, create: !preferences.DryRun && !request.ResolveOnly, preferences.ActiveStorageRoot); }
        catch (Exception ex) when (CatalogConnectionViewModel.IsConnectionError(ex))
        { throw new CatalogConnectionException(catalog.Path, ex, catalog); }
    }

    /// <summary>Runs the shared inference campaign with the captured preferences.</summary>
    private async Task AnalyzeAsync(AnalysisSession session, ReferenceReport report, CatalogReconciler catalog,
        FaceDetectionService? faces, Action<string> stateOpened)
    {
        var (request, preferences, indexing) = (session.Request, session.Preferences, session.Indexing);
        using var transport = new HttpClient(handler?.Invoke() ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = preferences.Validate(), Timeout = TimeSpan.FromSeconds(preferences.TimeoutSeconds)
        };
        ChatReferenceModel client = new OllamaClient(transport, preferences.Model, preferences.ContextWindow, request.History,
            preferences.EffectiveNames, preferences.GenerationLimit, preferences.Prompts, preferences.Think);
        var completion = await ReferenceRunner.RunAsync(request.Directory, request.Files, client, preferences.Model,
            transport.BaseAddress!, preferences.ContextWindow, preferences.Naming, preferences.StatePath,
            preferences.PipelineSettings(request.Instruction), request.Force, preferences.DryRun, session.Token,
            stateOpened, session.Progress, session.Diagnostic, report: report, reconcile: catalog.ReconcileAsync, enrichment: preferences.Enrichment,
            consolidation: client.Consolidation(preferences.AutoConsolidate || request.ConsolidateOnly,
                request.ConsolidateOnly, preferences.ConsolidationModel, preferences.ConsolidationThink),
            parallelFailures: ReportParallelFailures,
            checkProjection: indexing is null ? null : indexing.CheckSemanticProjection,
            prepareProjection: indexing is null ? null : indexing.PrepareSemanticProjectionAsync,
            detection: faces,
            detected: results => session.PublishFaces(results.Select(photo => new FaceDetectionOutcome(photo.Path, photo, null)).ToArray()),
            saveDetection: !session.SavesDetections ? null : async (photo, token) =>
            {
                await session.IndexDetectionAsync(photo, token);
                await session.SaveCompanionAsync(photo, token);
            });
        session.Progress.Report(new(AnalysisPhase.Complete, request.Files.Count, request.Files.Count, request.Files.Count,
            null, 100, Outcome: completion));
    }

    /// <summary>Reuses persistent results during simulation before falling back to independent inference.</summary>
    private sealed class PassiveThenInfer(FaceDetectionRestoreService reader, FaceCatalogContext catalog, bool append,
        IFaceDetector detector) : IFaceDetector
    {
        /// <inheritdoc />
        public async Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token) =>
            (await reader.RestoreAsync(path, SourceStamp.Read(path), catalog, append, token))?.Detection ??
            await detector.DetectAsync(path, token);
    }

    /// <summary>Keeps all worker failures alongside the terminal status.</summary>
    private static void ReportParallelFailures(AggregateException failures) =>
        FailureHistory.Shared.Report(failures, "Analyse parallèle");
}
