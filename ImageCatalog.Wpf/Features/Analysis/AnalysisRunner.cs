using ImageCatalog.Faces;
using System.IO;
using System.Net.Http;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Ollama;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Features.PhotoCatalog;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Captures a run's inputs before control is returned to the user.</summary>
public sealed record AnalysisRequest(string Directory, IReadOnlyList<string> Files, string Instruction,
    CatalogPreferences Preferences, bool Force, bool FacesOnly = false);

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

        if (request.FacesOnly)
        {
            progress.Report(new(AnalysisPhase.DetectFaces, request.Files.Count, 0, request.Files.Count, null, 0));
            var results = await faces!.DetectAsync(request.Files, token, (path, count) =>
                progress.Report(new(AnalysisPhase.DetectFaces, request.Files.Count, count, request.Files.Count, path,
                    int.Min(99, (int)(100L * count / request.Files.Count)))));
            var verified = results.Select(VerifyDetection).ToArray();
            token.ThrowIfCancellationRequested();
            publishFaces(verified);
            int saveErrors = 0;
            string? firstSaveError = null;
            if (preferences.SaveFaceCache && !preferences.DryRun)
                for (int i = 0; i < verified.Length; i++)
                {
                    if (verified[i].Detection is not { } photo) continue;
                    try { await SaveFaceAsync(photo, token); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException)
                    {
                        saveErrors++;
                        var message = $"{photo.Path} : sauvegarde du cache XMP : {ex.Message}";
                        firstSaveError ??= message;
                        diagnostic(message);
                    }
                }
            token.ThrowIfCancellationRequested();
            var errors = verified.Where(item => item.Error is not null).ToArray();
            foreach (var item in errors)
                diagnostic($"{item.Path} : {item.Error}");
            progress.Report(new(AnalysisPhase.Complete, results.Count, results.Count, results.Count, null, 100,
                Faces: verified.Sum(item => item.Detection?.Faces.Count ?? 0), FaceErrors: errors.Length,
                FirstFaceError: errors.FirstOrDefault() is { } first ? $"{first.Path} : {first.Error}" : null,
                FaceSaveErrors: saveErrors, FirstFaceSaveError: firstSaveError));
            return;
        }

        using var lazyModel = new LazyCatalogDetector<YuNetFaceDetector>(() => new());
        if (preferences.ActiveCatalogPath is { } catalogPath)
        {
            var catalog = CatalogConnectionViewModel.OpenForOperation(catalogPath, migrate: !preferences.DryRun);
            var root = catalog.ResolveRoot(request.Directory, create: !preferences.DryRun, preferences.ActiveStorageRoot);
            if (root is not null)
            {
                if (!preferences.DryRun)
                    await new CatalogIndexer(catalog, root, preferences.Naming == "append")
                        .RunAsync(request.Files, token, diagnostic);
                indexing = new CatalogIndexer(catalog, root, preferences.Naming == "append",
                    preferences.DetectFaces ? YuNetFaceDetector.Identity() : null,
                    preferences.DetectFaces ? lazyModel : null, new FacePreviewExtractor());
                if (preferences.DetectFaces && !preferences.DryRun)
                    faces = new FaceDetectionService(indexing.ForAnalysis(diagnostic, preferences.ForceFaceDetection ? detector : null));
            }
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
            new OllamaClient(http, preferences.Model, preferences.ContextWindow);
        var pipeline = new CatalogPipeline(factory, ai, diagnostic, faces,
            results => publishFaces(results.Select(photo => new FaceDetectionOutcome(photo.Path, photo, null)).ToArray()),
            preferences.SaveFaceCache || indexing is not null ? async (photo, ct) =>
            {
                if (indexing is not null) await indexing.PersistAnalysisDetectionAsync(photo, ct);
                if (preferences.SaveFaceCache) await SaveFaceAsync(photo, ct);
            } : null,
            indexing is null ? null : indexing.ConfirmedContext,
            indexing is null ? null : async (path, ct) => { await indexing.SynchronizeAsync(path, ct); });
        var outcome = await session.ExecuteAsync(pipeline, request.Files, preferences.PipelineSettings(request.Instruction),
            preferences.DryRun, token, progress);
        progress.Report(new(AnalysisPhase.Complete, request.Files.Count, request.Files.Count, request.Files.Count,
            null, 100, Outcome: outcome));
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
            return new(item.Path, null, ex.Message);
        }
    }
}
