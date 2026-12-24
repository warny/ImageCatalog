using System.Text.Json;

namespace ImageCatalog.Core;

/// <summary>Reduces the observations of a series to one context through bounded batches.</summary>
internal sealed class SeriesSummarizer(PipelineDependencies dependencies, RunSettings settings, PipelineCheckpoint checkpoint)
{
    private const int MaximumDepth = 16;
    private const int MaximumSavedBatches = 1024;
    private readonly ReferenceCampaign? references = dependencies.References;

    /// <summary>Summarizes each generation until a single context remains.</summary>
    /// <param name="observations">Serialized observations of the series.</param>
    /// <param name="token">Token to cancel the operation.</param>
    /// <returns>A single consolidated context string.</returns>
    /// <exception cref="InvalidDataException">When observations exceed context limits or summaries do not shrink.</exception>
    public async Task<string> SummarizeAsync(IReadOnlyList<string> observations, CancellationToken token)
    {
        var items = observations;
        // Each generation must shrink both count and text.
        for (var depth = 0; depth < MaximumDepth; depth++)
        {
            var batches = Split(items);
            var summaries = new List<string>();
            foreach (var batch in batches)
            {
                token.ThrowIfCancellationRequested();
                summaries.Add(await ReduceAsync(batch, depth, summaries.Count, batches.Count == 1, token));
            }
            if (summaries.Count == 1) return summaries[0];
            if (summaries.Count >= items.Count && summaries.Sum(x => x.Length) >= items.Sum(x => x.Length))
                throw new InvalidDataException("La synthèse ne réduit pas les textes ; augmenter --context-batch-chars.");
            items = summaries;
        }
        throw new InvalidDataException("Trop de niveaux de synthèse.");
    }

    /// <summary>Groups consecutive items within the configured character limit.</summary>
    private List<List<string>> Split(IReadOnlyList<string> items)
    {
        var batches = new List<List<string>>();
        var batch = new List<string>();
        var size = 0;
        foreach (var item in items)
        {
            if (item.Length > settings.ContextBatchChars)
                throw new InvalidDataException("Une observation dépasse --context-batch-chars. Augmenter cette limite.");
            if (size + item.Length > settings.ContextBatchChars && batch.Count > 0)
            {
                batches.Add(batch);
                batch = [];
                size = 0;
            }
            batch.Add(item);
            size += item.Length;
        }
        if (batch.Count > 0) batches.Add(batch);
        return batches;
    }

    /// <summary>Restores or produces the summary of one batch, then applies the campaign rules.</summary>
    private async Task<string> ReduceAsync(List<string> batch, int depth, int index, bool isFinal, CancellationToken token)
    {
        var key = PipelineChecks.Hash(JsonSerializer.Serialize(batch));
        if (!checkpoint.State.SummaryBatches.TryGetValue(key, out var summary))
        {
            summary = await InferAsync(batch, depth, index, token);
            if (!isFinal) await SaveBatchAsync(key, summary, token);
        }
        else if (references != null) references.Report.ReusedSummaries++;
        if (references == null) return summary;
        summary = ReferenceSummary.Validate(summary, batch, false);
        references.CheckLinks(summary);
        if (depth == 0) ReferenceSummary.Collect(summary, checkpoint.State.LocalFacts!);
        return isFinal ? ReferenceSummary.Validate(summary, batch, true) : summary;
    }

    /// <summary>Queries the model for one batch and validates a referenced response.</summary>
    private async Task<string> InferAsync(List<string> batch, int depth, int index, CancellationToken token)
    {
        if (references != null) references.Report.Summaries++;
        ConversationScope.Current.Value = new($"Lot {depth + 1}.{index + 1} · {batch.Count} éléments");
        if (references == null) return await dependencies.Fixture!.SummarizeAsync(batch, settings.Instruction, token);
        var response = await references.Model.SummarizeReferencesAsync(batch, settings.Instruction, false, token);
        var summary = ReferenceSummary.Validate(response, batch, false);
        references.CheckLinks(summary);
        if (depth == 0)
            foreach (var item in batch) await references.VerifyAsync(references.ObservationPaths[item], token);
        return summary;
    }

    /// <summary>Checkpoints a bounded number of intermediate summaries.</summary>
    private async Task SaveBatchAsync(string key, string summary, CancellationToken token)
    {
        var saved = checkpoint.State.SummaryBatches;
        if (summary.Length > settings.ContextBatchChars || saved.Count >= MaximumSavedBatches) return;
        saved[key] = summary;
        await checkpoint.SaveAsync(token);
    }
}
