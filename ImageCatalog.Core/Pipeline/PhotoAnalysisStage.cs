using System.Threading.Channels;

namespace ImageCatalog.Core;

/// <summary>Reads photographs and analyzes them individually through a bounded preview queue.</summary>
internal sealed class PhotoAnalysisStage(PipelineDependencies dependencies, RunSettings settings, PipelineCheckpoint checkpoint,
    PipelineProgress progress, ConfirmedContexts contexts, IReadOnlyDictionary<string, SourceStamp>? detectedSources)
{
    /// <summary>One decoded photograph waiting for inference.</summary>
    private sealed record PreparedPhoto(string Path, SourceStamp Stamp, byte[] Preview, ExifData Exif, ReferencePreview? Frame);

    private readonly Channel<PreparedPhoto> queue = Channel.CreateBounded<PreparedPhoto>(settings.QueueCapacity);
    private readonly ReferenceCampaign? references = dependencies.References;

    /// <summary>Completes when every photograph has been read and analyzed.</summary>
    /// <param name="files">Ordered photographs of the series.</param>
    /// <param name="cancellation">Shared source cancelled as soon as one worker fails.</param>
    public async Task RunAsync(IReadOnlyList<string> files, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        progress.Begin(AnalysisPhase.Analyze, files.Count);
        var producer = Task.Run(() => ReadAllAsync(files, cancellation), token);
        var consumers = Enumerable.Range(0, settings.AiWorkers)
            .Select(_ => Task.Run(() => AnalyzeAllAsync(cancellation), token)).ToArray();
        var workers = Task.WhenAll(consumers.Append(producer));
        try { await workers; }
        catch
        {
            // Await propagates only one failure. Preserve its type and stack for existing callers.
            if (workers.Exception is { InnerExceptions.Count: > 1 } failures)
                dependencies.ParallelFailures?.Invoke(failures);
            throw;
        }
    }

    /// <summary>Feeds the queue and transmits any reading failure to its consumers.</summary>
    private async Task ReadAllAsync(IReadOnlyList<string> files, CancellationTokenSource cancellation)
    {
        try
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = settings.Readers, CancellationToken = cancellation.Token };
            await Parallel.ForEachAsync(files, options, async (path, token) => await ReadAsync(path, token));
            queue.Writer.TryComplete();
        }
        catch (Exception ex)
        {
            queue.Writer.TryComplete(ex);
            cancellation.Cancel();
            throw;
        }
    }

    /// <summary>Skips a reusable photograph or queues its decoded preview.</summary>
    private async Task ReadAsync(string path, CancellationToken token)
    {
        var stamp = SourceStamp.Read(path);
        contexts.VerifyStamp(path, stamp);
        if (detectedSources is not null && stamp != detectedSources[path])
            throw new IOException($"Image modifiée depuis la détection : {path}");
        if (IsReusable(await checkpoint.FindAsync(path, token), path, stamp))
        {
            if (references != null) Interlocked.Increment(ref references.Report.ReusedInitial);
            progress.Advance(AnalysisPhase.Analyze, path);
            return;
        }
        if (references is { Consolidation.Only: true })
            throw new InvalidDataException($"Observation indisponible pour la consolidation de {path}.");
        await checkpoint.BeginWorkAsync(token);
        dependencies.Log?.Invoke($"Lecture : {path}");
        var prepared = references != null
            ? await PrepareReferencedAsync(references, path, stamp, token)
            : await PrepareAsync(path, stamp, token);
        await queue.Writer.WriteAsync(prepared, token);
    }

    /// <summary>Checks the source, the confirmed names and the representation of a cached analysis.</summary>
    private bool IsReusable(CachedPhoto? cached, string path, SourceStamp stamp) =>
        cached is not null && cached.Stamp == stamp && cached.ConfirmedContextKey == contexts.DependencyKey(path) &&
        (references == null ? cached.References == null && cached.Initial?.ExifData is not null : cached.References != null) &&
        PipelineChecks.IsUsable(cached.Initial);

    /// <summary>Decodes the full-field preview of a referenced campaign.</summary>
    private static async Task<PreparedPhoto> PrepareReferencedAsync(ReferenceCampaign campaign, string path, SourceStamp stamp, CancellationToken token)
    {
        var frame = await campaign.PreviewAsync(path, token);
        PipelineChecks.VerifySource(path, stamp);
        return new(path, stamp, frame.Bytes, new(), frame);
    }

    /// <summary>Reads EXIF metadata, then decodes the preview of an unreferenced photograph.</summary>
    private async Task<PreparedPhoto> PrepareAsync(string path, SourceStamp stamp, CancellationToken token)
    {
        var image = dependencies.Factory.Open(path);
        var exif = await ReadExifAsync(image, path, token);
        dependencies.Log?.Invoke($"  EXIF : Date={exif.DateTimeOriginal}, Focale={exif.FocalLength}, Aperture={exif.Aperture}, ISO={exif.IsoSpeed}");
        var bytes = await image.OpenPreviewAsync(token);
        if (SourceStamp.Read(path) != stamp) throw new IOException($"Image modifiée pendant la lecture : {path}");
        return new(path, stamp, bytes, exif, null);
    }

    /// <summary>Treats an unreadable EXIF block as absent metadata.</summary>
    private async Task<ExifData> ReadExifAsync(IImageFile image, string path, CancellationToken token)
    {
        try { return await image.ReadExifAsync(token); }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            dependencies.Log?.Invoke($"EXIF illisible : {path} ({ex.Message})");
            return new ExifData();
        }
    }

    /// <summary>Consumes the queue and stops the other workers on failure.</summary>
    private async Task AnalyzeAllAsync(CancellationTokenSource cancellation)
    {
        try
        {
            await foreach (var item in queue.Reader.ReadAllAsync(cancellation.Token))
                await AnalyzeAsync(item, cancellation.Token);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[{ex.GetType().Name}] {ex.Source} : {ex.Message}");
            cancellation.Cancel();
            throw;
        }
    }

    /// <summary>Analyzes one preview and checkpoints its validated result.</summary>
    private async Task AnalyzeAsync(PreparedPhoto item, CancellationToken token)
    {
        dependencies.Log?.Invoke($"Analyse : {item.Path}");
        ConversationScope.Current.Value = new(item.Path);
        var result = references != null
            ? await references.AnalyzeAsync(item.Path, item.Frame!, settings.Instruction, token)
            : await AnalyzeUnreferencedAsync(item, token);
        await checkpoint.SavePhotoAsync(item.Path, result, token);
        progress.Advance(AnalysisPhase.Analyze, item.Path);
    }

    /// <summary>Queries the unreferenced model and keeps the EXIF data with its result.</summary>
    private async Task<CachedPhoto> AnalyzeUnreferencedAsync(PreparedPhoto item, CancellationToken token)
    {
        var text = await dependencies.Fixture!.AnalyzeAsync(item.Preview, settings.Instruction + contexts.Annotation(item.Path), token);
        PipelineChecks.RequireValid(text);
        text.ExifData = item.Exif;
        return new(item.Stamp, text, null, string.Empty, ConfirmedContextKey: contexts.DependencyKey(item.Path));
    }
}
