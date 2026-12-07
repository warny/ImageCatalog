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
public sealed record PhotoFaceDetection
{
    private IReadOnlyList<FaceOccurrence> occurrences = Array.Empty<FaceOccurrence>();

    /// <summary>Creates a result from the authoritative occurrence list.</summary>
    public PhotoFaceDetection(string path, SourceStamp stamp, uint width, uint height, string detector,
        IReadOnlyList<FaceOccurrence> occurrences)
    {
        (Path, Stamp, Width, Height, Detector) = (path, stamp, width, height, detector);
        Occurrences = occurrences;
    }

    /// <summary>Assigns new occurrence identities at the detection boundary.</summary>
    public static PhotoFaceDetection FromInference(string path, SourceStamp stamp, uint width, uint height,
        string detector, IReadOnlyList<DetectedFace> faces) =>
        new(path, stamp, width, height, detector,
            faces.Select(face => new FaceOccurrence(Guid.NewGuid().ToString("N"), face)).ToArray())
        { InferenceVersion = Guid.CreateVersion7() };

    public string Path { get; init; }
    public SourceStamp Stamp { get; init; }
    public uint Width { get; init; }
    public uint Height { get; init; }
    public string Detector { get; init; }
    public FaceDetectionOrigin Origin { get; init; }
    public bool XmpDependent { get; init; }
    public Guid? InferenceVersion { get; init; }
    public IReadOnlyList<FaceOccurrence> Occurrences
    {
        get => occurrences;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            var snapshot = value.ToArray();
            if (snapshot.Any(item => item is null) ||
                snapshot.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != snapshot.Length)
                throw new ArgumentException("Occurrences nulles ou identifiants dupliqués.", nameof(value));
            occurrences = Array.AsReadOnly(snapshot);
            Faces = Array.AsReadOnly(snapshot.Select(item => item.Face).ToArray());
        }
    }

    /// <summary>Read-only geometry projection for existing rendering and diagnostic consumers.</summary>
    public IReadOnlyList<DetectedFace> Faces { get; private init; } = Array.Empty<DetectedFace>();
}

/// <summary>Indicates whether the result depends on the current companion XMP.</summary>
public enum FaceDetectionOrigin { Inference, Xmp, Catalog }

/// <summary>Associates an opaque persistent identifier with one anonymous detection.</summary>
public sealed record FaceOccurrence
{
    /// <summary>Validates an opaque identity, including identifiers written by legacy caches.</summary>
    public FaceOccurrence(string id, DetectedFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        if (id is not { Length: > 0 and <= 128 } || id.Any(ch =>
            !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '+' or '.' or '_')))
            throw new ArgumentException("Identifiant de visage invalide.", nameof(id));
        (Id, Face) = (id, face);
    }

    public string Id { get; }
    public DetectedFace Face { get; }
}

/// <summary>Identifies a photo independently of its mutable path.</summary>
public sealed record CatalogPhotograph([property: System.Text.Json.Serialization.JsonPropertyName("Id")] Guid PhotographId, string Path);

/// <summary>Identifies a person independently of their mutable, potentially shared name.</summary>
public sealed record CatalogPerson([property: System.Text.Json.Serialization.JsonPropertyName("Id")] Guid PersonId, string DisplayName);

/// <summary>A confirmed photo annotation, optionally attached to a particular persistent occurrence.</summary>
public sealed record ConfirmedPersonAssociation([property: System.Text.Json.Serialization.JsonPropertyName("Id")] Guid PersonAssociationId,
    Guid PhotographId, Guid PersonId,
    [property: System.Text.Json.Serialization.JsonPropertyName("OccurrenceId")] string? FaceOccurrenceId)
{
    /// <summary>Indicates whether the confirmation applies to the current indexed content.</summary>
    public PersonAssociationExpectation? Expectation { get; init; }
    public bool AppliesToCurrentContent { get; init; } = true;
}

/// <summary>Reads confirmed annotations for a photo independently of the persistence technology.</summary>
public interface IPersonAssociationReader
{
    /// <summary>Returns manually confirmed associations for a photograph.</summary>
    Task<IReadOnlyList<ConfirmedPersonAssociation>> ReadAsync(Guid photographId, CancellationToken token);
}

/// <summary>Applies explicit user edits to reversible person associations.</summary>
public interface IPersonAssociationEditor
{
    /// <summary>Records a user-confirmed association without using appearance.</summary>
    Task ConfirmAsync(ConfirmedPersonAssociation association, CancellationToken token);

    /// <summary>Moves exactly the named associations between people for a manual merge or split.</summary>
    Task ReassignAsync(Guid from, Guid to, IReadOnlyList<Guid> associationIds, CancellationToken token);
}

/// <summary>An encoded portrait paired with its persistent occurrence identifier.</summary>
public sealed record FacePortrait(string OccurrenceId, byte[] Png);

/// <summary>Extracts multiple portraits using a single decoded original.</summary>
public interface IFacePortraitBatchExtractor
{
    /// <summary>Produces one bounded portrait per supplied occurrence in order.</summary>
    Task<IReadOnlyList<FacePortrait>> ExtractBatchAsync(PhotoFaceDetection photo, IReadOnlyList<FaceOccurrence> occurrences,
        CancellationToken token);
}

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
