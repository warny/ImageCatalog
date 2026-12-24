using System.Diagnostics;
using System.Text.Json;

namespace ImageCatalog.Core;

/// <summary>Verifies the series, then writes its companions sequentially.</summary>
internal sealed class PublicationStage(PipelineDependencies dependencies, PipelineCheckpoint checkpoint,
    PipelineProgress progress, ConfirmedContexts contexts)
{
    /// <summary>Number of evenly spaced intervals separated by a collective check during the writes.</summary>
    private const int BarrierIntervals = 4;

    private readonly ReferenceCampaign? references = dependencies.References;
    private readonly RunState state = checkpoint.State;

    /// <summary>Fails before any write if a source changed during inference.</summary>
    public async Task VerifyAsync(IReadOnlyList<string> files, bool dryRun, CancellationToken token)
    {
        progress.Begin(AnalysisPhase.Verify, files.Count);
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            PipelineChecks.VerifySource(path, state.Photos[path].Stamp);
            if (references != null)
            {
                await references.VerifyAsync(path, token);
                if (dryRun) await references.PublishAsync(path, state.Photos[path], state, true, token);
            }
            if (!dryRun) contexts.Verify(path);
            progress.Advance(AnalysisPhase.Verify, path);
        }
    }

    /// <summary>Publishes every companion, then rechecks the whole series.</summary>
    public async Task WriteAsync(IReadOnlyList<string> files, CancellationToken token)
    {
        var timing = Stopwatch.StartNew();
        progress.Begin(AnalysisPhase.Write, files.Count);
        for (var index = 0; index < files.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            if (references != null && IsBarrier(references.Report, index, files.Count)) await references.BarrierAsync(token);
            await PublishAsync(files[index], token);
        }
        if (references != null) references.Report.PublicationMs = timing.Elapsed.TotalMilliseconds;
        await VerifyFinalAsync(files, token);
    }

    /// <summary>Spaces the collective checks and skips them while the campaign has produced nothing.</summary>
    private static bool IsBarrier(ReferenceReport report, int index, int count) =>
        index > 0 && index % ((count + BarrierIntervals - 1) / BarrierIntervals) == 0 &&
        report.Analyzed + report.Summaries + report.Revised + report.Created + report.Modified > 0;

    /// <summary>Reuses a compliant companion or publishes the revision.</summary>
    private async Task PublishAsync(string path, CancellationToken token)
    {
        var photo = state.Photos[path];
        var sidecar = Path.GetFullPath(dependencies.Factory.SidecarPath(path));
        var revisionHash = PipelineChecks.Hash(JsonSerializer.Serialize(photo.Revised));
        VerifyDependencies(path, photo);
        if (await IsPublishedAsync(photo, sidecar, revisionHash, token))
        {
            PipelineChecks.VerifySource(path, photo.Stamp);
            progress.CountReusedWrite();
            progress.Advance(AnalysisPhase.Write, path);
            return;
        }

        await checkpoint.BeginWorkAsync(token);
        dependencies.Log?.Invoke($"XMP : {sidecar}");
        VerifyDependencies(path, photo);
        var result = references != null
            ? await references.PublishAsync(path, photo, state, false, token)
            : await dependencies.Factory.Open(path).EnsureMetadataAsync(photo.Revised!, photo.Initial.ExifData, token);
        if (!result.Changed) progress.CountReusedWrite();
        progress.Advance(AnalysisPhase.Write, path, fileChanged: result.Changed);
        PipelineChecks.VerifySource(path, photo.Stamp);
        if (result.ContentHash is { } contentHash && !IsUntouchedReplay(photo, result))
        {
            state.Photos[path] = photo with { Sidecar = new(sidecar, revisionHash, contentHash) };
            await checkpoint.SaveAsync(token);
        }
        await NotifyAsync(path, result, token);
    }

    /// <summary>Checks the source and the confirmed names around a publication.</summary>
    private void VerifyDependencies(string path, CachedPhoto photo)
    {
        PipelineChecks.VerifySource(path, photo.Stamp);
        contexts.Verify(path);
    }

    /// <summary>Tests the checkpoint of an unreferenced companion against its current bytes.</summary>
    private async Task<bool> IsPublishedAsync(CachedPhoto photo, string sidecar, string revisionHash, CancellationToken token) =>
        references == null && photo.Sidecar is { } saved && saved.Path == sidecar && saved.RevisionHash == revisionHash &&
        await PipelineChecks.MatchesSidecarAsync(sidecar, saved.ContentHash, token);

    /// <summary>Recognizes a campaign without inference whose companion was already compliant.</summary>
    private bool IsUntouchedReplay(CachedPhoto photo, SidecarWriteResult result) =>
        references is { Report: { Analyzed: 0, Revised: 0, Summaries: 0 } } && !result.Changed && photo.Sidecar == null;

    /// <summary>Informs the caller and refreshes the dependencies of a changed companion.</summary>
    private async Task NotifyAsync(string path, SidecarWriteResult result, CancellationToken token)
    {
        if (dependencies.SidecarPublished is { } published && (references == null || result.Changed))
            await published(path, token);
        if (references != null && result.Changed) await references.VerifyAsync(path, token);
    }

    /// <summary>Rechecks earlier sources after later sidecars have been published.</summary>
    private async Task VerifyFinalAsync(IReadOnlyList<string> files, CancellationToken token)
    {
        progress.Begin(AnalysisPhase.VerifyFinal, files.Count);
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            VerifyDependencies(path, state.Photos[path]);
            if (references != null) await references.VerifyAsync(path, token);
            progress.Advance(AnalysisPhase.VerifyFinal, path);
        }
    }
}
