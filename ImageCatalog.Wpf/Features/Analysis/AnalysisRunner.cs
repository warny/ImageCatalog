using ImageCatalog.Faces;
using System.IO;
using System.Net.Http;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Ollama;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Features.FaceRegions;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Captures a run's inputs before control is returned to the user.</summary>
public sealed record AnalysisRequest(string Directory, IReadOnlyList<string> Files, string Instruction,
    CatalogPreferences Preferences, bool Force, bool FacesOnly = false, bool References = false, bool ResolveOnly = false, ReferenceReport? Report = null, ImageCatalog.Formats.Metadata.RestoreMode? Restoration = null, Conversation? History = null);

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
public sealed class AnalysisRunner(
    Func<CatalogPreferences, IImageFileFactory>? factoryProvider = null,
    Func<HttpClient, CatalogPreferences, IPhotoIntelligence>? intelligenceProvider = null) : IAnalysisRunner
{
    /// <inheritdoc />
    public Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
        Action<string> diagnostic, CancellationToken token) =>
        RunWithFacesAsync(request, progress, stateOpened, diagnostic, _ => { }, token);

    /// <inheritdoc />
    public Task RunWithFacesAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
        Action<string> diagnostic, Action<IReadOnlyList<FaceDetectionOutcome>> publishFaces, CancellationToken token) =>
        Task.Run(() => ExecuteAsync(request, progress, stateOpened, diagnostic, publishFaces, token), token);

    /// <summary>Acquires the checkpoint lock and executes the captured pipeline configuration.</summary>
    private async Task ExecuteAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
        Action<string> diagnostic, Action<IReadOnlyList<FaceDetectionOutcome>> publishFaces, CancellationToken token)
    {
        var preferences = request.Preferences;
        var cache = new XmpFaceCache(preferences.Naming == "append");
        if (request.References)
        {
            using var transport = request.ResolveOnly ? null : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = preferences.Validate(), Timeout = TimeSpan.FromSeconds(preferences.TimeoutSeconds)
            };
            var client = transport == null ? null : new OllamaClient(transport, preferences.Model, preferences.ContextWindow, request.History, preferences.EffectiveNames);
            var report = request.Report ?? new ReferenceReport();
            report.Selected = request.Files.Count;
            CatalogIndexer? refresh = null;
            bool configured = !preferences.DryRun && preferences.ActiveCatalogPath != null;
            if (configured && preferences.ActiveCatalog is { } connected)
            {
                try
                {
                    if (connected.ResolveRoot(request.Directory, false, preferences.ActiveStorageRoot) is { } location)
                        refresh = new CatalogIndexer(connected, location, preferences.Naming == "append");
                }
                catch (Exception ex) when (CatalogConnectionViewModel.IsConnectionError(ex)) { ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, "Connexion au catalogue"); diagnostic(ex.Message); }
            }

            /// <summary>Retries missed indexing after restart using the content digest already verified by the writer.</summary>
            async Task Reconcile(string path, SidecarWriteResult result, CancellationToken ct)
            {
                if (!configured || result.ContentHash == null) return;
                try
                {
                    if (refresh == null) throw new IOException("Catalogue ou racine indisponible.");
                    if (result.Changed || refresh.RequiresSynchronization(path, result.ContentHash))
                    {
                        await refresh.SynchronizeAsync(path, ct);
                        report.Indexed++;
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException
                    or InvalidOperationException or ImageMagick.MagickException)
                {
                    ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, "Réconciliation du catalogue", path);
                    report.CatalogErrors++;
                    diagnostic($"Compagnon validé, actualisation du catalogue en attente. {ex.Message}");
                }
            }
            if (client != null)
            {
                var completion = await ReferenceRunner.RunAsync(request.Directory, request.Files, client, preferences.Model,
                    transport!.BaseAddress!, preferences.ContextWindow, preferences.Naming, preferences.StatePath,
                    preferences.PipelineSettings(request.Instruction), request.Force, preferences.DryRun, token,
                    stateOpened, progress, diagnostic, report: report, reconcile: Reconcile, enrichment: preferences.Enrichment,
                    parallelFailures: ReportParallelFailures);
                progress.Report(new(AnalysisPhase.Complete, request.Files.Count, request.Files.Count, request.Files.Count,
                    null, 100, Outcome: completion));
                return;
            }
            int done = 0, errors = 0;
            string? first = null;
            foreach (var path in request.Files)
            {
                token.ThrowIfCancellationRequested();
                bool changed = false;
                try
                {
                    var restored = request.Restoration is { } mode ? await cache.RestoreAsync(path, mode, preferences.DryRun, token) : null;
                    var result = restored?.Result ?? await cache.ProcessReferencesAsync(path, client, preferences.Model, request.Instruction, token, preferences.DryRun);
                    if (restored != null) diagnostic($"{Path.GetFileName(path)} · {restored.Outcome} · {string.Join(", ", restored.Details)}");
                    request.History?.RecordResult(path, result, preferences.DryRun);
                    changed = result.Changed && !preferences.DryRun;
                    if (restored?.Outcome == "Créé") report.Created++;
                    else if (result.Changed) report.Modified++; else report.Unchanged++;
                    await Reconcile(path, result, token);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                    System.Xml.XmlException or System.Text.Json.JsonException or ImageMagick.MagickException or SqliteException)
                {
                    report.Errors++;
                    errors++;
                    ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, request.Restoration == null ? "Résolution des références" : "Reconstitution XMP", path);
                    first ??= ex.Message;
                    diagnostic(ex.Message);
                }
                done++;
                progress.Report(new(AnalysisPhase.Write, request.Files.Count, done, request.Files.Count, path,
                    100 * done / request.Files.Count, FileChanged: changed));
            }
            if (errors > 0) throw new InvalidDataException($"{errors} photographie(s) non traitée(s). {first}");
            return;
        }
        using var detector = preferences.DetectFaces || request.FacesOnly
            ? new CachedFaceDetector<YuNetFaceDetector>(cache, YuNetFaceDetector.Identity(), () => new(),
                preferences.ForceFaceDetection, diagnostic) : null;
        var faces = detector is null ? null : new FaceDetectionService(detector);
        CatalogIndexer? indexing = null;
        /// <summary>Notifies metadata consumers only when new companion bytes were published.</summary>
        async Task SaveFaceAsync(PhotoFaceDetection photo, CancellationToken ct)
        {
            if ((await cache.SaveAsync(photo, ct)).Changed)
            {
                progress.Report(new(AnalysisPhase.WriteFaceCache, request.Files.Count, 0, request.Files.Count,
                    photo.Path, 0, FileChanged: true));
                if (indexing is not null) await indexing.SynchronizeAsync(photo.Path, ct);
            }
        }

        using var lazyModel = new LazyCatalogDetector<YuNetFaceDetector>(() => new());
        if (preferences.ActiveCatalogPath is { } catalogPath)
        {
            var catalog = preferences.ActiveCatalog ??
                CatalogConnectionViewModel.OpenForOperation(catalogPath, migrate: !preferences.DryRun);
            StorageRoot? root;
            try { root = catalog.ResolveRoot(request.Directory, create: !preferences.DryRun, preferences.ActiveStorageRoot); }
            catch (Exception ex) when (CatalogConnectionViewModel.IsConnectionError(ex))
            { throw new CatalogConnectionException(catalog.Path, ex, catalog); }
            if (preferences.DryRun && request.FacesOnly)
                faces = new FaceDetectionService(preferences.ForceFaceDetection ? lazyModel :
                    new PassiveThenInfer(new(YuNetFaceDetector.Identity()), new(catalog, 0), preferences.Naming == "append", lazyModel));
            else if (root is not null)
            {
                if (!preferences.DryRun)
                    await new CatalogIndexer(catalog, root, preferences.Naming == "append")
                        .RunAsync(request.Files, token, diagnostic);
                bool detect = preferences.DetectFaces || request.FacesOnly;
                indexing = new CatalogIndexer(catalog, root, preferences.Naming == "append",
                    detect ? YuNetFaceDetector.Identity() : null, detect ? lazyModel : null, new FacePreviewExtractor());
                if (detect && !preferences.DryRun)
                    faces = new FaceDetectionService(indexing.ForAnalysis(diagnostic, preferences.ForceFaceDetection ? detector : null));
            }
        }

        if (request.FacesOnly)
        {
            progress.Report(new(AnalysisPhase.DetectFaces, request.Files.Count, 0, request.Files.Count, null, 0));
            var results = await faces!.DetectAsync(request.Files, token, (path, count) =>
                progress.Report(new(AnalysisPhase.DetectFaces, request.Files.Count, count, request.Files.Count, path,
                    int.Min(99, (int)(100L * count / request.Files.Count)))));
            var verified = results.Select(VerifyDetection).ToArray();
            token.ThrowIfCancellationRequested();
            int saveErrors = 0;
            string? firstSaveError = null;
            if (!preferences.DryRun && (indexing is not null || preferences.SaveFaceCache))
                for (int i = 0; i < verified.Length; i++)
                {
                    if (verified[i].Detection is not { } photo) continue;
                    string operation = "catalogue";
                    try
                    {
                        if (indexing is not null) await indexing.PersistAnalysisDetectionAsync(photo, token);
                        operation = "cache XMP";
                        if (preferences.SaveFaceCache) await SaveFaceAsync(photo, token);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException or SqliteException
                        or ImageMagick.MagickException)
                    {
                        saveErrors++;
                        ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, "Sauvegarde des visages", photo.Path, operation);
                        var message = $"{photo.Path} : sauvegarde ({operation}) : {ex.Message}";
                        if (operation == "catalogue")
                            verified[i] = new(photo.Path, null, message);
                        firstSaveError ??= message;
                        diagnostic(message);
                    }
                }
            token.ThrowIfCancellationRequested();
            verified = verified.Select(VerifyDetection).ToArray();
            publishFaces(verified);
            var errors = verified.Where(item => item.Error is not null).ToArray();
            foreach (var item in errors)
                diagnostic($"{item.Path} : {item.Error}");
            progress.Report(new(AnalysisPhase.Complete, results.Count, results.Count, results.Count, null, 100,
                Faces: verified.Sum(item => item.Detection?.Faces.Count ?? 0), FaceErrors: errors.Length,
                FirstFaceError: errors.FirstOrDefault() is { } first ? $"{first.Path} : {first.Error}" : null,
                FaceSaveErrors: saveErrors, FirstFaceSaveError: firstSaveError));
            return;
        }

        var url = preferences.Validate();
        IImageFileFactory factory = factoryProvider?.Invoke(preferences) ??
            new ImageFileFactory(new XmpSidecarWriter(preferences.Naming == "append"));
        var key = RunConfigurationKey.Create(request.Directory, preferences.Model, url, request.Instruction,
            preferences.ContextBatchChars, preferences.ContextWindow, preferences.Naming, ImageSelection.SupportedExtensions);
        var configuredState = StateSession.Resolve(preferences.StatePath, request.Directory, ImageSelection.ExtensionsForStateValidation);
        using var session = await StateSession.OpenActiveAsync(configuredState, key, request.Force, factory, request.Files,
            ImageSelection.ExtensionsForStateValidation, token);
        stateOpened(session.Path);
        using var http = new HttpClient { BaseAddress = url, Timeout = TimeSpan.FromSeconds(preferences.TimeoutSeconds) };
        IPhotoIntelligence ai = intelligenceProvider?.Invoke(http, preferences) ??
            new OllamaClient(http, preferences.Model, preferences.ContextWindow, request.History);
        var pipeline = new CatalogPipeline(factory, ai, diagnostic, faces,
            results => publishFaces(results.Select(photo => new FaceDetectionOutcome(photo.Path, photo, null)).ToArray()),
            preferences.SaveFaceCache || indexing is not null ? async (photo, ct) =>
            {
                if (indexing is not null) await indexing.PersistAnalysisDetectionAsync(photo, ct);
                if (preferences.SaveFaceCache) await SaveFaceAsync(photo, ct);
            } : null,
            indexing is null ? null : indexing.ConfirmedContext,
            indexing is null ? null : async (path, ct) => { await indexing.SynchronizeAsync(path, ct); },
            parallelFailures: ReportParallelFailures, classicResult: (path, result) => request.History?.RecordResult(path, result, false));
        var outcome = await session.ExecuteAsync(pipeline, request.Files, preferences.PipelineSettings(request.Instruction),
            preferences.DryRun, token, progress);
        progress.Report(new(AnalysisPhase.Complete, request.Files.Count, request.Files.Count, request.Files.Count,
            null, 100, Outcome: outcome));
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

    /// <summary>Rejects results invalidated between an individual detection and the end of the batch.</summary>
    private static FaceDetectionOutcome VerifyDetection(FaceDetectionOutcome item)
    {
        if (item.Detection is not { } photo) return item;
        try
        {
            return SourceStamp.Read(photo.Path) == photo.Stamp ? item :
                new(item.Path, null, "Image modifiée depuis la détection.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, "Vérification du visage", item.Path);
            return new(item.Path, null, ex.Message);
        }
    }
    /// <summary>Keeps all worker failures alongside the terminal status.</summary>
    private static void ReportParallelFailures(AggregateException failures) =>
        ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(failures, "Analyse parallèle");
}
