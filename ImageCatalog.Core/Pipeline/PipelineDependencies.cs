namespace ImageCatalog.Core;

/// <summary>Groups the services and callbacks shared by every pipeline stage.</summary>
/// <param name="Factory">Opens images and resolves their companions.</param>
/// <param name="Fixture">Unreferenced model used when no campaign is supplied.</param>
/// <param name="Log">Receives human-readable diagnostics.</param>
/// <param name="FaceDetection">Optional detection executed before the semantic stages.</param>
/// <param name="FacesDetected">Receives the complete validated detection batch.</param>
/// <param name="SaveFace">Persists one detection outside simulation.</param>
/// <param name="ConfirmedContext">Reads the confirmed catalog names of a photograph.</param>
/// <param name="SidecarPublished">Notifies the caller of a published companion.</param>
/// <param name="References">Referenced campaign, which replaces the fixture when present.</param>
/// <param name="ParallelFailures">Receives every branch of a multiple failure.</param>
internal sealed record PipelineDependencies(IImageFileFactory Factory, ICheckpointFixture? Fixture, Action<string>? Log,
    FaceDetectionService? FaceDetection, Action<IReadOnlyList<PhotoFaceDetection>>? FacesDetected,
    Func<PhotoFaceDetection, CancellationToken, Task>? SaveFace,
    Func<string, ConfirmedPhotographContext?>? ConfirmedContext,
    Func<string, CancellationToken, Task>? SidecarPublished, ReferenceCampaign? References,
    Action<AggregateException>? ParallelFailures);
