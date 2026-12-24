using System.Diagnostics;
using System.Text.Json;

namespace ImageCatalog.Core;

/// <summary>Inputs shared by the revisions of a series.</summary>
/// <param name="Observations">Serialized observations in the order of the files.</param>
/// <param name="Key">Dependency of an unreferenced revision.</param>
/// <param name="Text">Validated common context.</param>
internal sealed record SeriesContext(IReadOnlyList<string> Observations, string Key, string Text);

/// <summary>Restores or synthesizes the common context of a series.</summary>
internal sealed class SeriesContextStage(PipelineDependencies dependencies, RunSettings settings, PipelineCheckpoint checkpoint,
    PipelineProgress progress, ConfirmedContexts contexts)
{
    private readonly ReferenceCampaign? references = dependencies.References;
    private readonly RunState state = checkpoint.State;

    /// <summary>Produces the context consumed by every revision.</summary>
    /// <param name="files">Ordered photographs of the series.</param>
    /// <param name="timing">Stopwatch started after the individual analyses.</param>
    /// <param name="token">Token to cancel the operation.</param>
    public async Task<SeriesContext> RunAsync(IReadOnlyList<string> files, Stopwatch timing, CancellationToken token)
    {
        var observations = files.Select(Observation).ToList();
        if (references != null) references.Report.ObservationsMs = timing.Elapsed.TotalMilliseconds;
        timing.Restart();
        var key = InputKey(files, observations);
        if (references != null) RestorePublished(references, key);
        dependencies.Log?.Invoke("Synthèse du contexte de la série");
        var context = await ReadOrSummarizeAsync(key, observations, token);
        if (references != null) references.Report.SummaryMs = timing.Elapsed.TotalMilliseconds;
        // Include actual synthesis output so cached revisions are reused only for the same context.
        return new(observations, key + PipelineChecks.Hash(context), context);
    }

    /// <summary>Serializes one validated analysis with its authorized names.</summary>
    private string Observation(string path)
    {
        var photo = state.Photos[path];
        if (references != null) return references.Observation(path, photo);
        return contexts.Annotation(path) is { } names
            ? JsonSerializer.Serialize(new { observation = photo.Initial, confirmed_names = JsonSerializer.Deserialize<string[]>(names) })
            : JsonSerializer.Serialize(photo.Initial);
    }

    /// <summary>Hashes every dependency of the synthesis.</summary>
    private string InputKey(IReadOnlyList<string> files, IReadOnlyList<string> observations)
    {
        var key = PipelineChecks.Hash(string.Join("\n", observations));
        if (contexts.HasAnnotations)
            key += PipelineChecks.Hash(JsonSerializer.Serialize(files.Select(contexts.DependencyKey)));
        if (references == null) return key;
        if (references.SummaryKey.Length != 0) key = PipelineChecks.Hash(key + references.SummaryKey);
        return key + PipelineChecks.Hash(JsonSerializer.Serialize(new
        {
            profile = "IC-aliases/5-leaf-facts/1-documentary/1", references.Collective, settings.ContextBatchChars,
            scope = files.Select(f => new { Path = f, state.Photos[f].References })
        }));
    }

    /// <summary>Recovers a published summary and revalidates the one retained by the state.</summary>
    private void RestorePublished(ReferenceCampaign campaign, string key)
    {
        if (state.ContextInputKey != key && campaign.RestoreSummary(key, state) is { } restored)
        {
            state.Context = restored;
            state.ContextInputKey = key;
        }
        if (state.ContextInputKey != key || state.Context == null) return;
        state.Context = ReferenceSummary.Validate(state.Context, [], true);
        campaign.CheckLinks(state.Context);
    }

    /// <summary>Reuses the current context or checkpoints a new synthesis.</summary>
    private async Task<string> ReadOrSummarizeAsync(string key, IReadOnlyList<string> observations, CancellationToken token)
    {
        var cached = state.ContextInputKey == key ? state.Context : null;
        if (cached != null && references != null) references.Report.ReusedSummaries++;
        progress.Begin(AnalysisPhase.Summarize, 0, indeterminate: cached == null);
        if (cached != null) return cached;

        await checkpoint.BeginWorkAsync(token);
        if (state.SummaryInputKey != key)
        {
            state.SummaryInputKey = key;
            state.SummaryBatches.Clear();
        }
        if (references != null) state.LocalFacts = new();
        var context = references is { Collective: false }
            ? """{"context":"Observation locale uniquement"}"""
            : await new SeriesSummarizer(dependencies, settings, checkpoint).SummarizeAsync(observations, token);
        if (references != null) await references.BarrierAsync(token);
        state.ContextInputKey = key;
        state.Context = context;
        state.SummaryBatches.Clear();
        await checkpoint.SaveAsync(token);
        return context;
    }
}
