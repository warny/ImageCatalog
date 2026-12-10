using ImageCatalog.FaceRecognition;
using ImageCatalog.Core;

namespace ImageCatalog.Index;

/// <summary>Links a catalog-local identifier to a validated, versioned technical descriptor.</summary>
public sealed record RegisteredRecognitionProvider(Guid RecognitionProviderId, ProviderDescriptor Descriptor);

/// <summary>Identifies the occurrence and current photograph revision captured before work begins.</summary>
public sealed record RecognitionObservation(Guid CatalogId, Guid PhotographId, Guid DetectionId, Guid FaceOccurrenceId, long PhotographRevision)
{
    internal long ContentVersion { get; init; }
    internal int Orientation { get; init; }
    internal IReadOnlyDictionary<Guid, long> Generations { get; init; } =
        new Dictionary<Guid, long>();
}

/// <summary>Distinguishes durable technical results from absence and computed obsolescence.</summary>
public enum RecognitionProcessingState { Missing, Completed, RetryableFailure, Obsolete }

/// <summary>Allows only non-personal, bounded failure diagnostics to enter the catalog.</summary>
public enum RecognitionFailure { ResourceUnavailable = 1, OperationFailed, IncompatibleOutput }

/// <summary>Describes a recorded technical state without storing output data or stack traces.</summary>
public sealed record RecognitionProcessing(RecognitionProcessingState State, Guid? VersionId = null,
    long? UpdatedUtc = null, RecognitionFailure? Failure = null)
{
    public bool HasRepresentation { get; init; }
}

/// <summary>Reports the outcome of an optimistic, idempotent write.</summary>
public enum RecognitionWriteResult
{
    Saved,
    /// <summary>The requested state already exists for the current observation, regardless of the supplied version.</summary>
    Unchanged,
    Conflict,
    Obsolete,
    Purged,
    /// <summary>A different request is unnecessary because the current valid representation is preserved.</summary>
    AlreadyFresh
}


/// <summary>Describes why a catalog photograph can or cannot enter the recognition pipeline.</summary>
public enum RecognitionPhotoStatus { Ready, Missing, Unavailable, PendingContinuity, NoDetection, TooManyOccurrences }

/// <summary>Captures a face and its state within the same snapshot as its photograph.</summary>
public sealed record RecognitionFace(RecognitionObservation Observation, RecognitionProcessing Processing, FaceLandmarks? Landmarks);

/// <summary>Contains one detached read snapshot for the registered provider and photograph.</summary>
public sealed record RecognitionPhoto(RecognitionPhotoStatus Status, Guid PhotographId)
{
    public string? Path { get; internal init; }
    public SourceStamp? Stamp { get; internal init; }
    public uint Width { get; internal init; }
    public uint Height { get; internal init; }
    public IReadOnlyList<RecognitionFace> Faces { get; internal init; } = [];
    internal RecognitionObservation? Observation { get; init; }
    internal Guid ProviderId { get; init; }
    internal int? RepresentationDimensions { get; init; }
}

/// <summary>Pairs a prepared finite vector or bounded failure with its occurrence identity.</summary>
public sealed record RecognitionPrepared(Guid FaceOccurrenceId, IReadOnlyList<float>? Values, RecognitionFailure? Failure = null);
