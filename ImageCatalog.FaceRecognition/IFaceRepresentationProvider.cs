namespace ImageCatalog.FaceRecognition;

/// <summary>Produces a detached representation from one prepared RGB tensor without assigning an identity.</summary>
public interface IFaceRepresentationProvider : ILocalFaceProvider
{
    /// <summary>Evaluates the provider's fixed input contract and copies finite output values.</summary>
    Task<OperationResult<IReadOnlyList<float>>> RepresentAsync(float[] rgb, CancellationToken token = default);
}
