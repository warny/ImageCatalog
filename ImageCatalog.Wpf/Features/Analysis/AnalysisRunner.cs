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
        var key = RunConfigurationKey.Create(request.Directory, preferences.Model, url, request.Instruction,
            preferences.ContextBatchChars, preferences.ContextWindow, preferences.Naming, ImageSelection.SupportedExtensions);
        var configuredState = StateSession.Resolve(preferences.StatePath, request.Directory, ImageSelection.ExtensionsForStateValidation);
        using var session = await OpenActiveAsync(configuredState, key, request.Force, factory, request.Files, token);
        stateOpened(session.Path);
        using var http = new HttpClient { BaseAddress = url, Timeout = TimeSpan.FromSeconds(preferences.TimeoutSeconds) };
        IPhotoIntelligence ai = intelligenceProvider?.Invoke(http, preferences) ??
            new OllamaClient(http, preferences.Model, preferences.ContextWindow);
        var pipeline = new CatalogPipeline(factory, ai, diagnostic);
        await pipeline.RunAsync(request.Files, preferences.PipelineSettings(request.Instruction), session.Store, session.State,
            preferences.DryRun, token, progress);
    }

    /// <summary>Finds the latest active generation for this series and configuration and acquires its lease.</summary>
    private static async Task<StateSession> OpenActiveAsync(string configuredPath, string key, bool force,
        IImageFileFactory factory, IReadOnlyList<string> files, CancellationToken token)
    {
        var folder = Path.GetDirectoryName(configuredPath)!;
        var prefix = $"{Path.GetFileName(configuredPath)}.reanalyse-{key}-";
        var extensions = ImageSelection.ExtensionsForStateValidation;
        if (!force)
        {
            if (Directory.Exists(folder))
            {
                var candidates = Directory.EnumerateFiles(folder)
                    .Where(path => Path.GetFileName(path).StartsWith(prefix, StringComparison.Ordinal)
                        && path.EndsWith(".json", StringComparison.Ordinal))
                    .OrderDescending(StringComparer.Ordinal);
                foreach (var candidate in candidates)
                {
                    try { return await StateSession.OpenAsync(candidate, key, factory, files, extensions, token); }
                    catch (StateConfigurationMismatchException) { }
                }
            }

            try { return await StateSession.OpenAsync(configuredPath, key, factory, files, extensions, token); }
            catch (StateConfigurationMismatchException)
            {
                // A shared absolute preference may already belong to another series or configuration.
            }
        }

        var path = Path.Combine(folder, $"{prefix}{DateTime.UtcNow:yyyyMMddHHmmssfffffff}-{Guid.NewGuid():N}.json");
        var session = await StateSession.OpenAsync(path, key, factory, files, extensions, token);
        try
        {
            // Reserve the generation before starting the pipeline so even an early interruption can be resumed.
            await session.Store.SaveAsync(session.State, token);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }
}
