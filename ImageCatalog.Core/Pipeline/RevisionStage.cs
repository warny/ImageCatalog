using System.Text.Json;

namespace ImageCatalog.Core;

/// <summary>Revises each photograph separately with the validated context of its series.</summary>
internal sealed class RevisionStage(PipelineDependencies dependencies, RunSettings settings, PipelineCheckpoint checkpoint,
    PipelineProgress progress)
{
    /// <summary>Context and cache dependency consumed by one photograph.</summary>
    private sealed record RevisionInput(string Context, string Key);

    private readonly ReferenceCampaign? references = dependencies.References;
    private readonly RunState state = checkpoint.State;

    /// <summary>Publishes the initial observations when consolidation is disabled.</summary>
    public async Task KeepInitialAsync(IReadOnlyList<string> files, CancellationToken token)
    {
        foreach (var path in files)
        {
            var photo = state.Photos[path];
            if (photo.Revised == null)
                await checkpoint.SavePhotoAsync(path, photo with { Revised = photo.Initial, ContextKey = "", Sidecar = null }, token);
        }
    }

    /// <summary>Revises the series with the configured inference parallelism.</summary>
    public async Task RunAsync(IReadOnlyList<string> files, SeriesContext context, CancellationToken token)
    {
        // Capture every input before the parallel stage starts mutating the shared state.
        var inputs = files.Select((path, index) => (path, input: Input(path, context, index)))
            .ToDictionary(item => item.path, item => item.input);
        progress.Begin(AnalysisPhase.Revise, files.Count);
        var options = new ParallelOptions { MaxDegreeOfParallelism = settings.AiWorkers, CancellationToken = token };
        await Parallel.ForEachAsync(files, options, async (path, itemToken) => await ReviseAsync(path, inputs[path], itemToken, token));
    }

    /// <summary>Restricts a referenced revision to its own facts, while the fixture receives the whole context.</summary>
    private RevisionInput Input(string path, SeriesContext context, int index)
    {
        if (references == null) return new(context.Text, context.Key);
        var observation = context.Observations[index];
        var text = references.Local(path, state, observation);
        return new(text, PipelineChecks.Hash(observation + references.RevisionKey) +
            PipelineChecks.Hash(JsonSerializer.Serialize(state.Photos[path].References)) + PipelineChecks.Hash(text));
    }

    /// <summary>Reuses a compatible revision or checkpoints a new one.</summary>
    /// <param name="path">Photograph to revise.</param>
    /// <param name="input">Context and cache dependency of this photograph.</param>
    /// <param name="token">Token cancelled when another revision fails.</param>
    /// <param name="saveToken">Run token, which lets a validated result be saved after such a failure.</param>
    private async Task ReviseAsync(string path, RevisionInput input, CancellationToken token, CancellationToken saveToken)
    {
        var photo = (await checkpoint.FindAsync(path, token))!;
        if (photo.ContextKey == input.Key && PipelineChecks.IsUsable(photo.Revised))
        {
            if (references != null) Interlocked.Increment(ref references.Report.ReusedRevisions);
            progress.Advance(AnalysisPhase.Revise, path);
            return;
        }
        await checkpoint.BeginWorkAsync(token);
        dependencies.Log?.Invoke($"Révision : {path}");
        ConversationScope.Current.Value = new(path);
        var revised = await InferAsync(path, photo, input.Context, token);
        await checkpoint.SavePhotoAsync(path, photo with { Revised = revised, ContextKey = input.Key, Sidecar = null }, saveToken);
        progress.Advance(AnalysisPhase.Revise, path);
    }

    /// <summary>Queries the model selected by the campaign.</summary>
    private async Task<PhotoText> InferAsync(string path, CachedPhoto photo, string context, CancellationToken token)
    {
        if (references != null) return await references.ReviseAsync(path, photo, context, settings.Instruction, token);
        var revised = await dependencies.Fixture!.ReviseAsync(photo.Initial, context, settings.Instruction, token);
        PipelineChecks.RequireValid(revised);
        return revised;
    }
}
