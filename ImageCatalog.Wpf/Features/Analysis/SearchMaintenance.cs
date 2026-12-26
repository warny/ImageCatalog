using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using System.IO;
using System.Net.Http;
using ImageCatalog.Ollama;
using ImageCatalog.Wpf.Features.PromptEditor;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Runs explicit file checks under the workspace's cancellable catalog operation.</summary>
internal static class SearchMaintenance
{
    /// <summary>Checks each directory independently and never invokes an inference provider.</summary>
    internal static async Task<string> ExecuteAsync(CatalogStore store, SearchCampaign campaign,
        IProgress<CampaignProgress> progress, CancellationToken token)
    {
        bool append = campaign.Settings.Naming == "append";
        var targets = campaign.Targets.ToDictionary(t => t.Path);
        int done = 0;
        foreach (var paths in campaign.Groups())
        {
            token.ThrowIfCancellationRequested();
            var folder = Path.GetDirectoryName(paths[0])!;
            progress.Report(new(folder, done, targets.Count));
            if (campaign.Operation == SearchOperation.Index)
            {
                var root = store.ResolveRoot(folder, false) ?? throw new IOException("Racine inconnue.");
                var result = await new CatalogIndexer(store, root, append).RunAsync(paths, token,
                    progress: (count, _) => progress.Report(new(folder, done + count, targets.Count)), refreshMetadata: true);
                if (result.Errors > 0) throw new IOException($"{folder} · {result.Errors} erreurs d’indexation.");
                done += paths.Length;
                continue;
            }
            var options = campaign.Settings;
            using var http = new HttpClient { BaseAddress = options.Validate() };
            var model = new OllamaClient(http, options.Model, options.ContextWindow, null, options.EffectiveNames,
                options.GenerationLimit, options.Prompts, options.Think);
            var configuration = ReferenceRunner.ObservationConfiguration(model, options.Model, http.BaseAddress,
                options.ContextWindow, options.PipelineSettings(PromptEditorViewModel.Read(folder)));
            var storage = store.ResolveRoot(folder, false) ?? throw new IOException("Racine inconnue.");
            var index = new CatalogIndexer(store, storage, append);
            var assessments = await new XmpFaceCache(append).InspectSeriesAsync(paths, token, true,
                options.Enrichment, configuration, index.AssessProjection);
            foreach (var row in assessments)
            {
                token.ThrowIfCancellationRequested();
                store.RecordInspection(targets[row.Path], row, options.AutoConsolidate);
                progress.Report(new(folder, ++done, targets.Count));
            }
        }
        return $"{done} photographie(s) traitée(s).";
    }
}
