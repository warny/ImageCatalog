namespace ImageCatalog.Core;

/// <summary>A normalized rectangle on the complete oriented image, with origin at the upper left.</summary>
public sealed record FaceRectangle
{
    /// <summary>Validates finite coordinates and positive area within the image.</summary>
    public FaceRectangle(float x, float y, float width, float height)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(width) || !float.IsFinite(height) ||
            x < 0 || y < 0 || width <= 0 || height <= 0 || width > 1 - x || height > 1 - y)
            throw new ArgumentOutOfRangeException(nameof(width), "Rectangle de visage invalide.");
        (X, Y, Width, Height) = (x, y, width, height);
    }

    public float X { get; }
    public float Y { get; }
    public float Width { get; }
    public float Height { get; }
}

/// <summary>A finite normalized point on the complete oriented image.</summary>
public sealed record FacePoint
{
    /// <summary>Validates that the point is finite and inside the image.</summary>
    public FacePoint(float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || x is < 0 or > 1 || y is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(x), "Point caractéristique hors de l’image.");
        (X, Y) = (x, y);
    }

    public float X { get; }
    public float Y { get; }
}

/// <summary>Five geometric landmarks in anatomical right/left order, as seen from the subject.</summary>
public sealed record FaceLandmarks(FacePoint RightEye, FacePoint LeftEye, FacePoint Nose,
    FacePoint RightMouthCorner, FacePoint LeftMouthCorner);

/// <summary>A face location and detector confidence.</summary>
public sealed record DetectedFace
{
    /// <summary>Checks that the confidence is a finite score in the unit interval.</summary>
    public DetectedFace(FaceRectangle rectangle, float confidence, FaceLandmarks? landmarks = null)
    {
        ArgumentNullException.ThrowIfNull(rectangle);
        if (!float.IsFinite(confidence) || confidence is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(confidence));
        (Rectangle, Confidence, Landmarks) = (rectangle, confidence, landmarks);
    }

    public FaceRectangle Rectangle { get; }
    public float Confidence { get; }
    public FaceLandmarks? Landmarks { get; }
}

/// <summary>One successful detection, including an empty face list when applicable.</summary>
public sealed record PhotoFaceDetection(string Path, SourceStamp Stamp, uint Width, uint Height,
    string Detector, IReadOnlyList<DetectedFace> Faces);

/// <summary>The outcome of processing one source.</summary>
public sealed record FaceDetectionOutcome(string Path, PhotoFaceDetection? Detection, string? Error);

/// <summary>Detects face locations in original photographs.</summary>
public interface IFaceDetector
{
    /// <summary>Returns a successful detection or throws on failure or cancellation.</summary>
    Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token);
}

/// <summary>Extracts a bounded portrait for a particular version of an original.</summary>
public interface IFacePreviewExtractor
{
    /// <summary>Returns an encoded preview for a detected face.</summary>
    Task<byte[]> ExtractAsync(PhotoFaceDetection photo, DetectedFace face, CancellationToken token);
}

/// <summary>Processes the supplied selection with bounded concurrency while preserving input order.</summary>
public sealed class FaceDetectionService(IFaceDetector detector, int workers = 2)
{
    /// <summary>Processes all selected sources and reports each completed attempt.</summary>
    public async Task<IReadOnlyList<FaceDetectionOutcome>> DetectAsync(IReadOnlyList<string> files,
        CancellationToken token, Action<string, int>? completed = null)
    {
        if (workers is < 1 or > 2) throw new ArgumentOutOfRangeException(nameof(workers));
        var results = new FaceDetectionOutcome[files.Count];
        var gate = new object();
        int count = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Count),
            new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = workers }, async (index, ct) =>
            {
                var path = files[index];
                try { results[index] = new(path, await detector.DetectAsync(path, ct), null); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    results[index] = new(path, null, ex.Message);
                }
                ct.ThrowIfCancellationRequested();
                lock (gate) completed?.Invoke(path, ++count);
            });
        return Array.AsReadOnly(results);
    }
}
