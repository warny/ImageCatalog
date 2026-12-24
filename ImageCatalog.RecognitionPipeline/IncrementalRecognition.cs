using ImageCatalog.Core;
using ImageCatalog.FaceRecognition;
using ImageCatalog.Index;

namespace ImageCatalog.RecognitionPipeline;

/// <summary>Reports technical outcomes without paths, identities or representation values.</summary>
public sealed class RecognitionRun
{
    public ProviderStatus ProviderStatus { get; internal set; }
    public int Examined { get; internal set; }
    public int ToProcess { get; internal set; }
    public int Skipped { get; internal set; }
    public int NoDetection { get; internal set; }
    public int PendingContinuity { get; internal set; }
    public int TooManyOccurrences { get; internal set; }
    public int UnverifiedFreshPhotos { get; internal set; }
    public int VerifiedOriginals { get; internal set; }
    public int ReusedWithVerifiedStamp { get; internal set; }
    public int AlreadyFresh { get; internal set; }
    public int Reused { get; internal set; }
    public int Calculated { get; internal set; }
    public int Persisted { get; internal set; }
    public int FailuresPersisted { get; internal set; }
    public int Unchanged { get; internal set; }
    public int Refused { get; internal set; }
    public int Purged { get; internal set; }
    public int SourceChanged { get; internal set; }
    public int ReadErrors { get; internal set; }
    public int DecodeErrors { get; internal set; }
    public int PreparationErrors { get; internal set; }
    public int InferenceErrors { get; internal set; }
    public int IncompatibleOutputs { get; internal set; }
    public int ProviderErrors { get; internal set; }
}

/// <summary>Immutable progress as observed after one photograph.</summary>
public sealed record RecognitionProgress(int Examined, int? Total, int ToProcess, int Reused, int Calculated,
    int Persisted, int Errors);

/// <summary>Processes at most one decoded original at a time and publishes each photograph independently.</summary>
public sealed class IncrementalRecognition
{
    private readonly CatalogStore catalog;
    private readonly IFaceRepresentationProvider provider;
    private readonly Func<RecognitionPhoto, CancellationToken, Task<AlignedFaceImage>> load;

    /// <summary>Creates a pipeline for the caller-owned provider and a validated catalog.</summary>
    public IncrementalRecognition(CatalogStore catalog, IFaceRepresentationProvider provider)
        : this(catalog, provider, AlignedFaceImage.OpenAsync) { }

    /// <summary>Allows deterministic tests to count and gate temporary raster acquisition.</summary>
    internal IncrementalRecognition(CatalogStore catalog, IFaceRepresentationProvider provider,
        Func<RecognitionPhoto, CancellationToken, Task<AlignedFaceImage>> load) =>
        (this.catalog, this.provider, this.load) = (catalog, provider, load);

    /// <summary>Runs a bounded traversal and reports unavailable detections without triggering detection.</summary>
    public Task<RecognitionRun> RunAsync(CancellationToken token = default) => RunAsync(null, null, token);

    /// <summary>Runs a captured ordered selection, or the normal paged catalog traversal if no scope is supplied.</summary>
    public async Task<RecognitionRun> RunAsync(IReadOnlyList<Guid>? photographs, IProgress<RecognitionProgress>? progress,
        CancellationToken token = default)
    {
        var summary = new RecognitionRun { ProviderStatus = await provider.InitializeAsync(token).ConfigureAwait(false) };
        if (summary.ProviderStatus != ProviderStatus.Ready) return summary;
        var id = catalog.RegisterRecognitionProvider(provider.Descriptor, token).RecognitionProviderId;
        if (photographs is not null)
        {
            foreach (var photograph in photographs) await Process(photograph).ConfigureAwait(false);
            return summary;
        }
        long cursor = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var page = catalog.ListRecognitionPhotographs(cursor, 100, out cursor);
            if (page.Count == 0) return summary;
            foreach (Guid photograph in page) await Process(photograph).ConfigureAwait(false);
        }

        // Publishers and callbacks observe only completed photograph boundaries.
        async Task Process(Guid photograph)
        {
            token.ThrowIfCancellationRequested();
            await ProcessAsync(catalog.ReadRecognitionPhoto(id, photograph), summary, token).ConfigureAwait(false);
            progress?.Report(new(summary.Examined, photographs?.Count, summary.ToProcess, summary.Reused,
                summary.Calculated, summary.Persisted, summary.ReadErrors + summary.DecodeErrors + summary.PreparationErrors +
                summary.InferenceErrors + summary.ProviderErrors + summary.IncompatibleOutputs + summary.Refused));
        }
    }

    /// <summary>Processes a materialized SQLite observation and publishes only after rechecking the file stamp.</summary>
    private async Task ProcessAsync(RecognitionPhoto photo, RecognitionRun summary, CancellationToken token)
    {
        summary.Examined++;
        if (SkipUnavailable(photo, summary)) return;
        var work = photo.Faces.Where(face => face.Processing is not { State: RecognitionProcessingState.Completed, HasRepresentation: true }).ToArray();
        int reused = photo.Faces.Count - work.Length;
        summary.Reused += reused;
        if (work.Length == 0)
        {
            summary.Skipped++;
            if (reused != 0) summary.UnverifiedFreshPhotos++;
            return;
        }
        summary.ToProcess++;
        if (!MatchesOriginal(photo, summary)) return;
        AlignedFaceImage? raster = null;
        if (work.Any(face => face.Landmarks is not null) &&
            (raster = await TryLoadAsync(photo, summary, token).ConfigureAwait(false)) is null) return;

        var prepared = new List<RecognitionPrepared>();
        foreach (var face in work)
        {
            token.ThrowIfCancellationRequested();
            var result = await ProcessFaceAsync(face, raster, summary, token).ConfigureAwait(false);
            if (result is not null) prepared.Add(result);
        }

        if (!MatchesOriginal(photo, summary)) return;
        summary.VerifiedOriginals++;
        summary.ReusedWithVerifiedStamp += reused;
        token.ThrowIfCancellationRequested();
        var outcomes = catalog.PublishRecognitionPhoto(photo, prepared, token);
        foreach (var result in prepared) Count(summary, outcomes[result.FaceOccurrenceId], failed: result.Failure is not null);
    }

    /// <summary>Counts a photograph that has no usable current detection.</summary>
    private static bool SkipUnavailable(RecognitionPhoto photo, RecognitionRun summary)
    {
        if (photo.Status == RecognitionPhotoStatus.Ready) return false;
        summary.Skipped++;
        if (photo.Status == RecognitionPhotoStatus.NoDetection) summary.NoDetection++;
        if (photo.Status == RecognitionPhotoStatus.PendingContinuity) summary.PendingContinuity++;
        if (photo.Status == RecognitionPhotoStatus.TooManyOccurrences) summary.TooManyOccurrences++;
        return true;
    }

    /// <summary>Decodes the original and distinguishes invalid content from an unreadable file.</summary>
    private async Task<AlignedFaceImage?> TryLoadAsync(RecognitionPhoto photo, RecognitionRun summary, CancellationToken token)
    {
        try { return await load(photo, token).ConfigureAwait(false); }
        catch (InvalidDataException) { summary.DecodeErrors++; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { summary.ReadErrors++; }
        return null;
    }

    /// <summary>Counts the effective write of one face.</summary>
    private static void Count(RecognitionRun summary, RecognitionWriteResult outcome, bool failed)
    {
        switch (outcome)
        {
            case RecognitionWriteResult.Saved when failed: summary.FailuresPersisted++; break;
            case RecognitionWriteResult.Saved: summary.Persisted++; break;
            case RecognitionWriteResult.AlreadyFresh: summary.AlreadyFresh++; break;
            case RecognitionWriteResult.Unchanged: summary.Unchanged++; break;
            case RecognitionWriteResult.Purged: summary.Purged++; summary.Refused++; break;
            default: summary.Refused++; break;
        }
    }

    /// <summary>Checks the current observed file stamp without holding a SQLite transaction.</summary>
    private static bool MatchesOriginal(RecognitionPhoto photo, RecognitionRun summary)
    {
        try
        {
            if (SourceStamp.Read(photo.Path!) == photo.Stamp) return true;
            summary.SourceChanged++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { summary.ReadErrors++; }
        return false;
    }

    /// <summary>Separates preparation, inference and provider availability without persisting unexpected exceptions.</summary>
    private async Task<RecognitionPrepared?> ProcessFaceAsync(RecognitionFace face, AlignedFaceImage? raster,
        RecognitionRun summary, CancellationToken token)
    {
        Guid id = face.Observation.FaceOccurrenceId;
        float[] input;
        try
        {
            if (face.Landmarks is not { } points) throw new InvalidDataException("Cinq points caractéristiques requis.");
            input = raster!.Prepare(points);
        }
        catch (InvalidDataException)
        {
            summary.PreparationErrors++;
            return new(id, null, RecognitionFailure.OperationFailed);
        }

        token.ThrowIfCancellationRequested();
        var result = await provider.RepresentAsync(input, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        switch (result.Status)
        {
            case OperationStatus.Success:
                if (result.Value is { } values && provider.Descriptor.IsValidRepresentation(values))
                {
                    summary.Calculated++;
                    return new(id, values);
                }
                goto case OperationStatus.IncompatibleOutput;
            case OperationStatus.IncompatibleOutput:
                summary.IncompatibleOutputs++;
                return new(id, null, RecognitionFailure.IncompatibleOutput);
            case OperationStatus.Unavailable or OperationStatus.NotInitialized or OperationStatus.Closed:
                summary.ProviderErrors++;
                return null;
            default:
                summary.InferenceErrors++;
                return new(id, null, RecognitionFailure.OperationFailed);
        }
    }
}
