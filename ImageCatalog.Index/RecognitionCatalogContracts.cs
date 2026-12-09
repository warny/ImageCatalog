using ImageCatalog.FaceRecognition;

namespace ImageCatalog.Index;

/// <summary>Links a catalog-local identifier to a validated, versioned technical descriptor.</summary>
public sealed record RegisteredRecognitionProvider(Guid RecognitionProviderId, ProviderDescriptor Descriptor);

/// <summary>Identifies the occurrence and current photograph revision captured before work begins.</summary>
public sealed record RecognitionObservation(Guid CatalogId, Guid PhotographId, Guid DetectionId, Guid FaceOccurrenceId, long PhotographRevision);

/// <summary>Distinguishes durable technical results from absence and computed obsolescence.</summary>
public enum RecognitionProcessingState { Missing, Completed, RetryableFailure, Obsolete }

/// <summary>Allows only non-personal, bounded failure diagnostics to enter the catalog.</summary>
public enum RecognitionFailure { ResourceUnavailable = 1, OperationFailed, IncompatibleOutput }

/// <summary>Describes a recorded technical state without storing output data or stack traces.</summary>
public sealed record RecognitionProcessing(RecognitionProcessingState State, Guid? VersionId = null,
    long? UpdatedUtc = null, RecognitionFailure? Failure = null);

/// <summary>Reports the outcome of an optimistic, idempotent write.</summary>
public enum RecognitionWriteResult
{
    Saved,
    /// <summary>The requested state already exists for the current observation, regardless of the supplied version.</summary>
    Unchanged,
    Conflict,
    Obsolete
}
