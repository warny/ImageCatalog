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
        OverridableInitializers = Array.AsReadOnly(session.OverridableInitializerMetadata.Keys.ToArray());
        Outputs = Array.AsReadOnly(session.OutputMetadata.Select(pair => new ModelPort(pair.Key, pair.Value)).ToArray());
    }

    private const string InputName = "data";
    private const string OutputName = "fc1";
    private const string TensorKind = "ONNX_TYPE_TENSOR";
    private const string ElementType = "Float";
    private static readonly IReadOnlyList<int> InputShape = Array.AsReadOnly<int>([1, 3, 112, 112]);
    private static readonly IReadOnlyList<int> OutputShape = Array.AsReadOnly<int>([1, 128]);

    internal static object ExpectedSignature => new
    {
        Input = new { Name = InputName, Kind = TensorKind, ElementType, Dimensions = InputShape },
        Output = new { Name = OutputName, Kind = TensorKind, ElementType, Dimensions = OutputShape }
    };

    /// <summary>Checks the pinned graph contract for one fixed-size image and one fixed-size output.</summary>
    public bool IsSFaceCompatible => ValidateSignature().Count == 0;

    /// <summary>Reports which part of the fixed tensor contract was not satisfied.</summary>
    internal IReadOnlyList<string> ValidateSignature()
    {
        List<string> errors = [];
        Check(Inputs, "Input", InputName, InputShape, errors);
        Check(Outputs, "Output", OutputName, OutputShape, errors);
        return errors.AsReadOnly();
    }

    /// <summary>Compares count, name, tensor type and static dimensions for one port direction.</summary>
    private static void Check(IReadOnlyList<ModelPort> ports, string role, string name, IReadOnlyList<int> dimensions, List<string> errors)
    {
        if (ports.Count != 1) errors.Add(role + "Count");
        var port = ports.SingleOrDefault(port => port.Name == name);
        if (port is null)
        {
            errors.Add(role + "Name");
            return;
        }
        if (port is not { Kind: TensorKind, ElementType: ElementType }) errors.Add(role + "Type");
        if (port.Dimensions?.SequenceEqual(dimensions) != true) errors.Add(role + "Dimensions");
    }

    public IReadOnlyList<ModelPort> Inputs { get; }
    public IReadOnlyList<ModelPort> Outputs { get; }
    public IReadOnlyList<string> OverridableInitializers { get; }
}
