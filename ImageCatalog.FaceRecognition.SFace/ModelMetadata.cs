using Microsoft.ML.OnnxRuntime;

namespace ImageCatalog.FaceRecognition.SFace;

/// <summary>Describes a model input or output using managed metadata detached from the session.</summary>
public sealed class ModelPort
{
    /// <summary>Copies scalar and shape metadata before leaving the native session reservation.</summary>
    internal ModelPort(string name, NodeMetadata source)
    {
        Name = name;
        Kind = source.OnnxValueType.ToString();
        if (!source.IsTensor) return;
        ElementType = source.ElementDataType.ToString();
        Dimensions = Array.AsReadOnly(source.Dimensions.ToArray());
        Symbols = Array.AsReadOnly(source.SymbolicDimensions.ToArray());
    }

    public string Name { get; }
    public string Kind { get; }
    public string? ElementType { get; }
    public IReadOnlyList<int>? Dimensions { get; }
    public IReadOnlyList<string>? Symbols { get; }
}

/// <summary>Contains the immutable signatures of an opened model.</summary>
public sealed class ModelMetadata
{
    /// <summary>Snapshots each port into a managed read-only collection.</summary>
    internal ModelMetadata(InferenceSession session)
    {
        Inputs = Array.AsReadOnly(session.InputMetadata.Select(pair => new ModelPort(pair.Key, pair.Value)).ToArray());
        Outputs = Array.AsReadOnly(session.OutputMetadata.Select(pair => new ModelPort(pair.Key, pair.Value)).ToArray());
    }

    /// <summary>Checks the pinned graph contract for one fixed-size image and one fixed-size output.</summary>
    public bool IsSFaceCompatible =>
        Inputs is [{ Name: "data", Kind: "ONNX_TYPE_TENSOR", ElementType: "Float", Dimensions: [1, 3, 112, 112] }] &&
        Outputs is [{ Name: "fc1", Kind: "ONNX_TYPE_TENSOR", ElementType: "Float", Dimensions: [1, 128] }];

    public IReadOnlyList<ModelPort> Inputs { get; }
    public IReadOnlyList<ModelPort> Outputs { get; }
}
