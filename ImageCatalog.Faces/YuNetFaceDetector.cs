using System.Diagnostics;
using System.Security.Cryptography;
using ImageCatalog.Core;
using ImageMagick;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ImageCatalog.Faces;

/// <summary>Runs the pinned YuNet network locally using ONNX Runtime's CPU backend.</summary>
public sealed class YuNetFaceDetector : IFaceDetector, IDisposable
{
    private const string Model = "face_detection_yunet_2023mar.onnx";
    private const string Digest = "8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4";
    private const int Edge = 640;
    private const float ConfidenceThreshold = 0.75f;
    private const float OverlapThreshold = 0.30f;
    private const int CandidateLimit = 5000;
    private static readonly int[] Strides = [8, 16, 32];
    private readonly InferenceSession session;
    private readonly int contentEdge;
    private readonly string detectorIdentity;
    private readonly Action<FaceDetectionTimings>? observe;

    /// <summary>Verifies the installed weights and opens one reusable, single-threaded CPU session.</summary>
    public YuNetFaceDetector(int contentEdge = 640, Action<FaceDetectionTimings>? observe = null)
    {
        this.contentEdge = contentEdge;
        detectorIdentity = Identity(contentEdge);
        this.observe = observe;
        var path = Path.Combine(AppContext.BaseDirectory, "Models", Model);
        byte[] bytes;
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length != 232589) throw new InvalidDataException($"Taille du modèle YuNet incorrecte : {path}");
            bytes = new byte[232589];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new InvalidDataException($"Le modèle YuNet a changé pendant sa lecture : {path}");
        }
        catch (FileNotFoundException ex) { throw new FileNotFoundException($"Modèle YuNet absent : {path}", path, ex); }
        catch (DirectoryNotFoundException ex) { throw new FileNotFoundException($"Modèle YuNet absent : {path}", path, ex); }
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Empreinte du modèle YuNet incorrecte : {path}");
        try
        {
            using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
            session = new InferenceSession(bytes, options);
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or BadImageFormatException)
        { throw new InvalidOperationException("Dépendance native ONNX Runtime indisponible.", ex); }
        catch (OnnxRuntimeException ex)
        { throw new InvalidDataException("Modèle YuNet incompatible avec ONNX Runtime.", ex); }
    }

    /// <summary>Returns the detector configuration without loading the model or native runtime.</summary>
    public static string Identity(int contentEdge = 640)
    {
        if (contentEdge is < 128 or > Edge) throw new ArgumentOutOfRangeException(nameof(contentEdge));
        return FormattableString.Invariant(
            $"yunet/{Model}@{Digest}/pre=2/post=2/input={Edge}/edge={contentEdge}/confidence={ConfidenceThreshold:R}/iou={OverlapThreshold:R}/top={CandidateLimit}");
    }

    /// <inheritdoc />
    public void Dispose() => session.Dispose();

    /// <inheritdoc />
    public async Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stamp = SourceStamp.Read(path);
        FaceImageTimings? timings = null;
        using var image = await FaceImages.OpenAsync(path, token, value => timings = value, reducedJpeg: true);
        long decoded = Stopwatch.GetTimestamp();
        image.Resize((uint)contentEdge, (uint)contentEdge);
        token.ThrowIfCancellationRequested();

        // YuNet expects raw BGR samples in planar NCHW order. Pad the right and bottom with zeros.
        int resizedWidth = checked((int)image.Width), resizedHeight = checked((int)image.Height);
        using var pixels = image.GetPixels();
        var bgr = pixels.ToByteArray(PixelMapping.BGR)!;
        const int plane = Edge * Edge;
        var values = new float[3 * plane];
        int sample = 0;
        for (int y = 0; y < resizedHeight; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0, index = y * Edge; x < resizedWidth; x++, index++)
            {
                values[index] = bgr[sample++];
                values[plane + index] = bgr[sample++];
                values[2 * plane + index] = bgr[sample++];
            }
        }

        var input = NamedOnnxValue.CreateFromTensor("input", new DenseTensor<float>(values, [1, 3, Edge, Edge]));
        long prepared = Stopwatch.GetTimestamp();
        long inferred;
        IReadOnlyList<DetectedFace> faces;
        try
        {
            using var output = session.Run([input]);
            inferred = Stopwatch.GetTimestamp();
            token.ThrowIfCancellationRequested();
            faces = Decode(output.ToDictionary(item => item.Name, item => item.AsTensor<float>()), (uint)resizedWidth, (uint)resizedHeight);
        }
        catch (OnnxRuntimeException ex) { throw new InvalidDataException("Échec de l’inférence YuNet.", ex); }
        token.ThrowIfCancellationRequested();
        if (SourceStamp.Read(path) != stamp) throw new IOException($"Image modifiée pendant la détection : {path}");
        observe?.Invoke(new(timings!, Stopwatch.GetElapsedTime(decoded, prepared),
            Stopwatch.GetElapsedTime(prepared, inferred), Stopwatch.GetElapsedTime(inferred)));
        return new(path, stamp, timings!.ReferenceWidth, timings.ReferenceHeight, detectorIdentity, faces)
        {
            Occurrences = Array.AsReadOnly(faces.Select(face => new FaceOccurrence(Guid.NewGuid().ToString("N"), face)).ToArray())
        };
    }

    /// <summary>Decodes the pinned stride heads and suppresses overlapping detections in stable score order.</summary>
    internal static IReadOnlyList<DetectedFace> Decode(IReadOnlyDictionary<string, Tensor<float>> output, uint width, uint height)
    {
        var candidates = new List<DetectedFace>();
        foreach (int stride in Strides)
        {
            int side = Edge / stride, cells = side * side;
            var cls = Head(output, $"cls_{stride}", cells, 1);
            var obj = Head(output, $"obj_{stride}", cells, 1);
            var boxes = Head(output, $"bbox_{stride}", cells, 4);
            var points = Head(output, $"kps_{stride}", cells, 10);
            for (int i = 0; i < cells; i++)
            {
                if (!float.IsFinite(cls[i]) || !float.IsFinite(obj[i])) continue;
                float score = float.Sqrt(float.Clamp(cls[i], 0, 1) * float.Clamp(obj[i], 0, 1));
                if (!float.IsFinite(score) || score < ConfidenceThreshold) continue;
                float cx = (i % side + boxes[i * 4]) * stride, cy = (i / side + boxes[i * 4 + 1]) * stride;
                float w = float.Exp(boxes[i * 4 + 2]) * stride, h = float.Exp(boxes[i * 4 + 3]) * stride;
                if (!float.IsFinite(cx) || !float.IsFinite(cy) || !float.IsFinite(w) || !float.IsFinite(h) ||
                    cx < 0 || cy < 0 || cx >= width || cy >= height) continue;
                float x = float.Clamp((cx - w / 2) / width, 0, 1), y = float.Clamp((cy - h / 2) / height, 0, 1);
                float right = float.Clamp((cx + w / 2) / width, 0, 1), bottom = float.Clamp((cy + h / 2) / height, 0, 1);
                if (right > x && bottom > y)
                    candidates.Add(new(new(x, y, right - x, bottom - y), score,
                        DecodeLandmarks(points.AsSpan(i * 10, 10), i % side, i / side, stride, width, height)));
            }
        }

        var faces = new List<DetectedFace>();
        foreach (var face in candidates.OrderByDescending(face => face.Confidence).Take(CandidateLimit))
            if (!faces.Any(other => IntersectionOverUnion(other.Rectangle, face.Rectangle) > OverlapThreshold)) faces.Add(face);
        return faces.AsReadOnly();
    }

    /// <summary>Decodes the five signed offsets in model order, omitting the set if a point is outside the image.</summary>
    private static FaceLandmarks? DecodeLandmarks(ReadOnlySpan<float> values, int column, int row, int stride,
        uint width, uint height)
    {
        Span<float> normalized = stackalloc float[10];
        for (int i = 0; i < 10; i += 2)
        {
            float x = (column + values[i]) * stride / width;
            float y = (row + values[i + 1]) * stride / height;
            if (!float.IsFinite(x) || !float.IsFinite(y) || x is < 0 or > 1 || y is < 0 or > 1) return null;
            normalized[i] = x;
            normalized[i + 1] = y;
        }
        return new(new(normalized[0], normalized[1]), new(normalized[2], normalized[3]),
            new(normalized[4], normalized[5]), new(normalized[6], normalized[7]), new(normalized[8], normalized[9]));
    }

    /// <summary>Validates an output head against the pinned model dimensions and element type.</summary>
    private static float[] Head(IReadOnlyDictionary<string, Tensor<float>> output, string name, int cells, int channels)
    {
        if (!output.TryGetValue(name, out var tensor) || tensor is null ||
            !tensor.Dimensions.SequenceEqual((int[])[1, cells, channels]))
            throw new InvalidDataException($"Sortie YuNet incompatible : {name}");
        return tensor.ToArray();
    }

    /// <summary>Measures overlap between two normalized rectangles.</summary>
    private static float IntersectionOverUnion(FaceRectangle a, FaceRectangle b)
    {
        float area = float.Max(0, float.Min(a.X + a.Width, b.X + b.Width) - float.Max(a.X, b.X)) *
            float.Max(0, float.Min(a.Y + a.Height, b.Y + b.Height) - float.Max(a.Y, b.Y));
        return area / (a.Width * a.Height + b.Width * b.Height - area);
    }
}


/// <summary>Records per-image costs without retaining a decoded image or a tensor.</summary>
public sealed record FaceDetectionTimings(FaceImageTimings Image, TimeSpan Prepare, TimeSpan Inference, TimeSpan Postprocess);
