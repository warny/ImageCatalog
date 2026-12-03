using ImageCatalog.Faces;
using System.IO;
using System.Net.Http;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Ollama;
using ImageCatalog.Wpf.Features.Settings;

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
}

/// <summary>Adapts the desktop session to the existing catalog pipeline.</summary>
public sealed class AnalysisRunner(
    Func<CatalogPreferences, IImageFileFactory>? factoryProvider = null,
    Func<HttpClient, CatalogPreferences, IPhotoIntelligence>? intelligenceProvider = null) : IAnalysisRunner
{
    /// <inheritdoc />
    public Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
        Action<string> diagnostic, CancellationToken token) =>
        Task.Run(() => ExecuteAsync(request, progress, stateOpened, diagnostic, token), token);

    /// <summary>Acquires the checkpoint lock and executes the captured pipeline configuration.</summary>
    private async Task ExecuteAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
        Action<string> diagnostic, CancellationToken token)
    {
        var preferences = request.Preferences;
        using var detector = preferences.DetectFaces || request.FacesOnly ? new YuNetFaceDetector() : null;
        var faces = detector is null ? null : new FaceDetectionService(detector);
        if (request.FacesOnly)
        {
            progress.Report(new(AnalysisPhase.DetectFaces, request.Files.Count, 0, request.Files.Count, null, 0));
            var results = await faces!.DetectAsync(request.Files, token, (path, count) =>
                progress.Report(new(AnalysisPhase.DetectFaces, request.Files.Count, count, request.Files.Count, path,
                    int.Min(99, (int)(100L * count / request.Files.Count)))));
            var errors = results.Where(item => item.Error is not null).ToArray();
            foreach (var item in errors)
                diagnostic($"{item.Path} : {item.Error}");
            progress.Report(new(AnalysisPhase.Complete, results.Count, results.Count, results.Count, null, 100,
                Faces: results.Sum(item => item.Detection?.Faces.Count ?? 0), FaceErrors: errors.Length,
                FirstFaceError: errors.FirstOrDefault() is { } first ? $"{first.Path} : {first.Error}" : null));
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
            new OllamaClient(http, preferences.Model, preferences.ContextWindow);
        var pipeline = new CatalogPipeline(factory, ai, diagnostic, faces);
        var outcome = await session.ExecuteAsync(pipeline, request.Files, preferences.PipelineSettings(request.Instruction),
            preferences.DryRun, token, progress);
        progress.Report(new(AnalysisPhase.Complete, request.Files.Count, request.Files.Count, request.Files.Count,
            null, 100, Outcome: outcome));
    }

}
