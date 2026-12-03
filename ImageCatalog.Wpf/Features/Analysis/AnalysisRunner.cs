using System.IO;
using System.Net.Http;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Ollama;
using ImageCatalog.Wpf.Features.Settings;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Captures a run's inputs before control is returned to the user.</summary>
public sealed record AnalysisRequest(string Directory, IReadOnlyList<string> Files, string Instruction,
    CatalogPreferences Preferences, bool Force);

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
        var url = preferences.Validate();
        IImageFileFactory factory = factoryProvider?.Invoke(preferences) ??
            new ImageFileFactory(new XmpSidecarWriter(preferences.Naming == "append"));
        var configuredState = Path.GetFullPath(preferences.StatePath, request.Directory);
        var statePath = request.Force ? NewStatePath(configuredState) : configuredState;
        if (request.Files.Concat(request.Files.Select(factory.SidecarPath)).Contains(statePath, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Le chemin de l’état doit être distinct des images et de leurs XMP.");
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        await using var runLock = new FileStream(statePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        stateOpened(statePath);
        var key = RunConfigurationKey.Create(request.Directory, preferences.Model, url, request.Instruction,
            preferences.ContextBatchChars, preferences.ContextWindow, preferences.Naming, ImageSelection.SupportedExtensions);
        using var store = new StateStore(statePath);
        var state = await store.LoadAsync(key, token);
        using var http = new HttpClient { BaseAddress = url, Timeout = TimeSpan.FromSeconds(preferences.TimeoutSeconds) };
        IPhotoIntelligence ai = intelligenceProvider?.Invoke(http, preferences) ??
            new OllamaClient(http, preferences.Model, preferences.ContextWindow);
        var pipeline = new CatalogPipeline(factory, ai, diagnostic);
        await pipeline.RunAsync(request.Files, preferences.PipelineSettings(request.Instruction), store, state,
            preferences.DryRun, token, progress);
    }

    /// <summary>Allocates a unique checkpoint path alongside the configured state.</summary>
    private static string NewStatePath(string path) => Path.Combine(Path.GetDirectoryName(path)!,
        $"{Path.GetFileNameWithoutExtension(path)}.reanalyse-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
}
