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
    public ImageCatalog.Ollama.OllamaPrompts Prompts { get; init; } = new();
    public string Think { get; init; } = "false";
    public bool AutoConsolidate { get; init; } = true;
    public string ConsolidationModel { get; init; } = "";
    public string ConsolidationThink { get; init; } = "";
    public bool ShowThinking { get; init; }
    public int GenerationLimit { get; init; } = AnalysisDefaults.GenerationLimit;
    public bool? SendReferenceNames { get; init; }
    public string? AuthorizedNamesUrl { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool EffectiveNames => SendReferenceNames switch
    {
        null => AnalysisDefaults.LocalNames(Url),
        false => false,
        true => AuthorizedNamesUrl == null || AuthorizedNamesUrl == Url
    };
    public ImageCatalog.Formats.EnrichmentOptions Enrichment { get; init; } = new();
    public PeopleGalleryPreferences PeopleGallery { get; init; } = new();
    public RecognitionPreferences Recognition { get; init; } = new();

    /// <summary>Holds the validated store captured at command invocation, independently of saved preferences.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public CatalogStore? ActiveCatalog { get; init; }

    /// <summary>Builds the core pipeline settings with the supplied instruction snapshot.</summary>
    public RunSettings PipelineSettings(string instruction) => new(Readers, AiWorkers, QueueCapacity, ContextBatchChars, instruction);

    /// <summary>Validates preferences before they can be stored or used.</summary>
    public Uri Validate()
    {
        ArgumentNullException.ThrowIfNull(Prompts);
        Prompts.Validate();
        ImageCatalog.Ollama.Thinking.Validate(Think);
        if (!string.IsNullOrEmpty(ConsolidationThink)) ImageCatalog.Ollama.Thinking.Validate(ConsolidationThink);
        AnalysisDefaults.ValidateGenerationLimit(GenerationLimit);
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


/// <summary>Persists the gallery presentation independently of recognition and analysis settings.</summary>
public sealed record PeopleGalleryPreferences(FaceValidationMode Mode = FaceValidationMode.Expanded,
    int TileSize = 128, double CropFactor = FaceValidationCrop.DefaultFactor,
    OccurrenceSort Sort = OccurrenceSort.Catalog)
{
    /// <summary>Replaces invalid persisted values with the default or the nearest supported bound.</summary>
    public PeopleGalleryPreferences Normalize() => this with
    {
        Mode = Enum.IsDefined(Mode) ? Mode : FaceValidationMode.Expanded,
        TileSize = int.Clamp(TileSize, 64, 256),
        CropFactor = double.IsFinite(CropFactor)
            ? double.Clamp(CropFactor, FaceValidationCrop.MinimumFactor, FaceValidationCrop.MaximumFactor)
            : FaceValidationCrop.DefaultFactor,
        Sort = Enum.IsDefined(Sort) ? Sort : OccurrenceSort.Catalog
    };
}
