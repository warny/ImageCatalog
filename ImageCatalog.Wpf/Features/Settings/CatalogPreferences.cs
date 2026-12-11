using System.IO;
using ImageCatalog.Core;
using ImageCatalog.Index;

namespace ImageCatalog.Wpf.Features.Settings;

/// <summary>Stores an immutable snapshot of the user's analysis preferences.</summary>
public sealed record CatalogPreferences(
    string Url = AnalysisDefaults.Url,
    string Model = AnalysisDefaults.Model,
    int Readers = AnalysisDefaults.Readers,
    int AiWorkers = AnalysisDefaults.AiWorkers,
    int QueueCapacity = AnalysisDefaults.QueueCapacity,
    int ContextWindow = AnalysisDefaults.ContextWindow,
    int ContextBatchChars = AnalysisDefaults.ContextBatchChars,
    int TimeoutSeconds = AnalysisDefaults.TimeoutSeconds,
    string Naming = AnalysisDefaults.Naming,
    string StatePath = AnalysisDefaults.State,
    bool DryRun = false, bool DetectFaces = false, bool SaveFaceCache = false, bool ForceFaceDetection = false, string? ActiveCatalogPath = null, string? ActiveStorageRoot = null, bool ShowFaceRegions = true)
{
    public RecognitionPreferences Recognition { get; init; } = new();

    /// <summary>Holds the validated store captured at command invocation, independently of saved preferences.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public CatalogStore? ActiveCatalog { get; init; }

    /// <summary>Builds the core pipeline settings with the supplied instruction snapshot.</summary>
    public RunSettings PipelineSettings(string instruction) => new(Readers, AiWorkers, QueueCapacity, ContextBatchChars, instruction);

    /// <summary>Validates preferences before they can be stored or used.</summary>
    public Uri Validate()
    {
        Recognition.Policy("validation").Validate();
        if (string.IsNullOrWhiteSpace(Model)) throw new ArgumentException("Saisissez le nom du modèle Ollama.");
        if (string.IsNullOrWhiteSpace(StatePath) || string.IsNullOrEmpty(Path.GetFileName(StatePath)))
            throw new ArgumentException("Saisissez le chemin d’un fichier d’état.");
        _ = Path.GetFullPath(StatePath);
        AnalysisDefaults.ValidateWorkers(PipelineSettings(""));
        return AnalysisDefaults.ValidateEndpoint(Url, Naming, TimeoutSeconds, ContextWindow);
    }
}


/// <summary>Stores local model configuration and the editable fields of the shared grouping policy.</summary>
public sealed record RecognitionPreferences(string? ModelPath = null,
    double AdmissionThreshold = PersonGroupingPolicy.DefaultAdmission,
    double ReliableReferenceThreshold = PersonGroupingPolicy.DefaultReliableReference,
    double MinimumCandidateMargin = PersonGroupingPolicy.DefaultMargin,
    bool AllowNewPeopleWithoutReferences = false)
{
    /// <summary>Builds the exact policy used by the catalog engine.</summary>
    public PersonGroupingPolicy Policy(string identity) =>
        new(identity, AdmissionThreshold, ReliableReferenceThreshold, MinimumCandidateMargin, AllowNewPeopleWithoutReferences);
}
