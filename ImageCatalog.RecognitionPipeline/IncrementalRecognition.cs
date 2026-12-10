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
    public async Task<RecognitionRun> RunAsync(CancellationToken token = default)
    {
        var summary = new RecognitionRun { ProviderStatus = await provider.InitializeAsync(token).ConfigureAwait(false) };
        if (summary.ProviderStatus != ProviderStatus.Ready) return summary;
        var id = catalog.RegisterRecognitionProvider(provider.Descriptor, token).RecognitionProviderId;
        long cursor = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var page = catalog.ListRecognitionPhotographs(cursor, 100, out cursor);
            if (page.Count == 0) return summary;
            foreach (Guid photograph in page)
            {
                token.ThrowIfCancellationRequested();
                await ProcessAsync(catalog.ReadRecognitionPhoto(id, photograph), summary, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Processes a materialized SQLite observation and publishes only after rechecking the file stamp.</summary>
    private async Task ProcessAsync(RecognitionPhoto photo, RecognitionRun summary, CancellationToken token)
    {
        summary.Examined++;
        if (photo.Status != RecognitionPhotoStatus.Ready)
        {
            summary.Skipped++;
            if (photo.Status == RecognitionPhotoStatus.NoDetection) summary.NoDetection++;
            if (photo.Status == RecognitionPhotoStatus.PendingContinuity) summary.PendingContinuity++;
            if (photo.Status == RecognitionPhotoStatus.TooManyOccurrences) summary.TooManyOccurrences++;
            return;
        }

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
        try
        {
            if (work.Any(face => face.Landmarks is not null))
                raster = await load(photo, token).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            summary.DecodeErrors++;
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            summary.ReadErrors++;
            return;
        }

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
        foreach (var result in prepared)
        {
            switch (outcomes[result.FaceOccurrenceId])
            {
                case RecognitionWriteResult.Saved:
                    if (result.Failure is null) summary.Persisted++;
                    else summary.FailuresPersisted++;
                    break;
                case RecognitionWriteResult.AlreadyFresh: summary.AlreadyFresh++; break;
                case RecognitionWriteResult.Unchanged: summary.Unchanged++; break;
                case RecognitionWriteResult.Purged: summary.Purged++; summary.Refused++; break;
                default: summary.Refused++; break;
            }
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
