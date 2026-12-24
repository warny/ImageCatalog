using CommandLine;
using ImageCatalog.Formats;
using ImageCatalog.Core;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Ollama;
namespace ImageCatalog.Cli;

/// <summary>
/// Command-line options for the image catalog application.
/// Manages input/output paths, model configuration, and processing parameters.
/// </summary>
public sealed class Options : SemanticOptions
{
    [Option("catalog", HelpText = "Local ImageCatalog (.imc; legacy .sqlite, .sqlite3 and .db are supported).")]
    public string? Catalog { get; set; }

    [Option("group-action", HelpText = "With --group-people: group (default), review or consolidate.")]
    public string? GroupAction { get; set; }
    [Option("group-people", HelpText = "Run local grouping with this persisted JSON policy.")]
    public string? GroupPeoplePolicy { get; set; }

    [Option("similar-occurrence", HelpText = "Find technical neighbors of this occurrence UUID in a read-only catalog.")]
    public string? SimilarOccurrence { get; set; }
    [Option("similarity-provider", HelpText = "Exact technical provider identity for a similarity query.")]
    public string? SimilarityProvider { get; set; }
    [Option("similarity-top", Default = 10)]
    public int SimilarityTop { get; set; }
    [Option("similarity-minimum")]
    public double? SimilarityMinimum { get; set; }

    [Option("recognize-faces", HelpText = "Process existing catalog detections with the explicitly supplied local SFace model.")]
    public string? RecognitionModel { get; set; }
    [Option("storage-root", HelpText = "Permanent ancestor for the selected indexing directory.")]
    public string? StorageRoot { get; set; }
    [Option("create-catalog", HelpText = "Create a new catalog (defaults to .imc when no extension is given).")]
    public bool CreateCatalog { get; set; }
    [Option("index-only", HelpText = "Index selected originals and their XMP without Ollama.")]
    public bool IndexOnly { get; set; }
    [Option("search", HelpText = "Search the catalog for literal text terms.")]
    public string? Search { get; set; }
    [Option("backup-catalog", HelpText = "Back up to a new file (default extension: .imc).")]
    public string? BackupCatalog { get; set; }
    [Option("restore-catalog", HelpText = "Restore this backup to a new --catalog file (default extension: .imc).")]
    public string? RestoreCatalog { get; set; }
    [Option("rebuild-catalog-search", HelpText = "Rebuild the derived FTS5 index.")]
    public bool RebuildCatalogSearch { get; set; }
    [Option("estimate-detection-cleanup", HelpText = "Count historical detections eligible for cleanup.")]
    public bool EstimateDetectionCleanup { get; set; }
    [Option("prune-detections", HelpText = "Delete unreferenced and inactive historical detections.")]
    public bool PruneDetections { get; set; }
    [Option("import-face-cache", HelpText = "Import XMP face caches in index-only mode without inference.")]
    public bool ImportFaceCache { get; set; }
    [Option("refresh-index", HelpText = "Reread XMP in index-only mode even if timestamps and sizes match.")]
    public bool RefreshIndex { get; set; }

    /// <summary>Enables local face detection before semantic analysis.</summary>
    [Option("detect-faces", HelpText = "Detect faces locally before semantic analysis.")]
    public bool DetectFaces { get; set; }

    /// <summary>Runs standalone face detection and emits JSON on standard output.</summary>
    [Option("faces-only", HelpText = "Detect faces only and emit JSON results.")]
    public bool FacesOnly { get; set; }

    /// <summary>Persists successful anonymous detections in XMP.</summary>
    [Option("save-face-cache", HelpText = "Save detected face regions and the cache to XMP.")]
    public bool SaveFaceCache { get; set; }

    /// <summary>Bypasses previously cached detections without invalidating semantic checkpoints.</summary>
    [Option("force-face-detection", HelpText = "Run face inference even if a compatible XMP cache exists.")]
    public bool ForceFaceDetection { get; set; }

    /// <summary>Exports reduced SVG overlays to an explicit directory in standalone mode.</summary>
    [Option("face-diagnostics", HelpText = "Export reduced SVG face overlays into the specified directory (faces-only).")]
    public string? FaceDiagnostics { get; set; }

    /// <summary>
    /// Directory containing images to process. Scanning is not recursive by default.
    /// </summary>
    [Option('d', "directory", HelpText = "Directory of images (non-recursive by default).")]
    public string Directory { get; set; } = "";

    /// <summary>
    /// AI model name to use for analysis. Default is qwen3.5:4b.
    /// </summary>
    [Option("model", Default = AnalysisDefaults.Model)]
    public string Model { get; set; } = AnalysisDefaults.Model;

    /// <summary>
    /// Ollama API server URL. Default is http://localhost:11434/.
    /// </summary>
    [Option("ollama-url", Default = AnalysisDefaults.Url)]
    public string Url { get; set; } = AnalysisDefaults.Url;

    /// <summary>
    /// Custom instruction provided by the user to guide AI analysis.
    /// </summary>
    [Option('i', "instruction", Default = "")]
    public string Instruction { get; set; } = "";

    /// <summary>
    /// Number of parallel workers for reading image files from disk.
    /// </summary>
    [Option("readers", Default = AnalysisDefaults.Readers)]
    public int Readers { get; set; }

    /// <summary>
    /// Number of parallel AI analysis workers.
    /// </summary>
    [Option("ai-workers", Default = AnalysisDefaults.AiWorkers)]
    public int AiWorkers { get; set; }

    /// <summary>
    /// Maximum queue capacity for the image reading pipeline.
    /// </summary>
    [Option("queue-capacity", Default = AnalysisDefaults.QueueCapacity)]
    public int QueueCapacity { get; set; }

    /// <summary>
    /// Character limit for individual image observations before batching.
    /// </summary>
    [Option("context-batch-chars", Default = AnalysisDefaults.ContextBatchChars)]
    public int ContextBatchChars { get; set; }

    /// <summary>
    /// Maximum generated tokens per Ollama response, or -1 for no explicit output limit.
    /// </summary>
    [Option("num-predict", Default = AnalysisDefaults.GenerationLimit, HelpText = "Limite de réponse Ollama en tokens (-1 pour désactiver ce plafond).")]
    public int GenerationLimit { get; set; }

    /// <summary>AI context window size in tokens.</summary>
    [Option("context-window", Default = AnalysisDefaults.ContextWindow)]
    public int ContextWindow { get; set; }

    /// <summary>
    /// API request timeout in seconds.
    /// </summary>
    [Option("timeout-seconds", Default = AnalysisDefaults.TimeoutSeconds)]
    public int Timeout { get; set; }

    /// <summary>
    /// Path to the state file for persisting analysis results between runs.
    /// </summary>
    [Option("state", Default = AnalysisDefaults.State)]
    public string State { get; set; } = AnalysisDefaults.State;

    /// <summary>
    /// Comma-separated list of image extensions to include (e.g., jpg;jpeg;png).
    /// </summary>
    [Option("include-extensions", Default = ImageSelection.SupportedExtensions)]
    public string IncludeExtensions { get; set; } = ImageSelection.SupportedExtensions;

    /// <summary>
    /// Comma-separated list of image extensions to exclude.
    /// </summary>
    [Option("exclude-extensions", Default = "")]
    public string ExcludeExtensions { get; set; } = "";

    /// <summary>
    /// File pattern (glob) for including files. Default is *.
    /// </summary>
    [Option("include-pattern", Default = "*")]
    public string IncludePattern { get; set; } = "*";

    /// <summary>
    /// Regex pattern for excluding files based on name.
    /// </summary>
    [Option("exclude-pattern", Default = "", HelpText = "Regex exclusion pattern on filename.")]
    public string ExcludePattern { get; set; } = "";

    /// <summary>
    /// If true, recursively scan the directory for matching files.
    /// </summary>
    [Option("recursive")]
    public bool Recursive { get; set; }

    /// <summary>
    /// If true, perform analysis but do not write XMP sidecar files.
    /// </summary>
    [Option("dry-run", HelpText = "Analyze and save state without writing XMP files.")]
    public bool DryRun { get; set; }

    /// <summary>Starts a separate generation while preserving the previous checkpoint.</summary>
    [Option("force", HelpText = "Start a new generation and retire previous compatible checkpoints.")]
    public bool Force { get; set; }

    /// <summary>
    /// Sidecar naming convention: "stem" (photo.xmp) or "append" (photo.jpg.xmp).
    /// </summary>
    [Option("sidecar-naming", Default = AnalysisDefaults.Naming, HelpText = "stem : photo.xmp ; append : photo.jpg.xmp.")]
    public string Naming { get; set; } = AnalysisDefaults.Naming;
}

/// <summary>Defines the exclusive option set for a standalone catalog recognition pass.</summary>
internal sealed class RecognitionOptions
{
    [Option("catalog", Required = true, HelpText = "Local ImageCatalog database.")]
    public string Catalog { get; set; } = "";

    [Option("recognize-faces", Required = true, HelpText = "Explicit path to the local SFace model.")]
    public string Model { get; set; } = "";
}


/// <summary>Limits the read-only similarity operation to its own command-line options.</summary>
internal sealed class SimilarityOptions
{
    [Option("catalog", Required = true)] public string Catalog { get; set; } = "";
    [Option("similar-occurrence", Required = true)] public string Occurrence { get; set; } = "";
    [Option("similarity-provider", Required = true)] public string Provider { get; set; } = "";
    [Option("similarity-top", Default = 10)] public int Top { get; set; }
    [Option("similarity-minimum")] public double? Minimum { get; set; }
}


/// <summary>Restricts the grouping command to its own configuration and catalog.</summary>
internal sealed class GroupingOptions
{
    [Option("catalog", Required = true)] public string Catalog { get; set; } = "";
    [Option("group-action", HelpText = "With --group-people: group (default), review or consolidate.")]
    public string? GroupAction { get; set; }
    [Option("group-people", Required = true)] public string Policy { get; set; } = "";
}

/// <summary>Strict standalone grammar prevents invoking inference or unrelated writes during export.</summary>
internal sealed class PeopleSyncOptions
{
    [Option("sync-people-xmp", Required = true)] public bool Sync { get; set; }
    [Option("catalog", Required = true)] public string Catalog { get; set; } = "";
    [Option('d', "directory")] public string? Directory { get; set; }
    [Option("recursive")] public bool Recursive { get; set; }
    [Option("all-catalog")] public bool All { get; set; }
    [Option("dry-run")] public bool Simulation { get; set; }
    [Option("exclude-human")] public bool ExcludeHuman { get; set; }
    [Option("include-solid", HelpText = "Grouping policy JSON file.")] public string? Policy { get; set; }
    [Option("include-ids")] public bool Identifiers { get; set; }
    [Option("public-person-ids")] public bool PublicIds { get; set; }
    [Option("sidecar-naming", Default = "stem")] public string Naming { get; set; } = "stem";
    [Option("private-conflicts")] public bool Private { get; set; }
}

/// <summary>Explicit file and directory operations with independent offline modes.</summary>
public sealed class ReferenceOptions : SemanticOptions
{
    [Option("restore-xmp", HelpText = "Reconstituer les métadonnées d’un fichier ou dossier sans Ollama.")]
    public string? Restore { get; set; }
    [Option("restore-mode", Default = "complete", HelpText = "complete, repair-technical ou reconstruct.")]
    public string RestoreMode { get; set; } = "complete";
    [Option("property", HelpText = "Propriété ciblée sous forme {URI}nom. Séparer plusieurs propriétés par un point-virgule.")]
    public string? Property { get; set; }
    [Option("documentary", HelpText = "Vérifier aussi les dépendances documentaires des analyses.")]
    public bool Documentary { get; set; }
    [Option("analyze-references")] public string? Analyze { get; set; }
    [Option("resolve-people-references")] public string? Resolve { get; set; }
    [Option("instruction")] public string Instruction { get; set; } = "";
    [Option("model")] public string Model { get; set; } = AnalysisDefaults.Model;
    [Option("ollama-url")] public string Url { get; set; } = AnalysisDefaults.Url;
    [Option("naming")] public string Naming { get; set; } = "stem";
    [Option("dry-run")] public bool Simulation { get; set; }
    [Option("check-analysis-freshness")] public string? Check { get; set; }
    [Option("filter")] public string? Filter { get; set; }
    [Option("force")] public bool Force { get; set; }
    [Option("recursive")] public bool Recursive { get; set; }
    [Option("state")] public string State { get; set; } = AnalysisDefaults.State;
    [Option("readers")] public int Readers { get; set; } = AnalysisDefaults.Readers;
    [Option("ai-workers")] public int Workers { get; set; } = AnalysisDefaults.AiWorkers;
    [Option("queue-capacity")] public int Capacity { get; set; } = AnalysisDefaults.QueueCapacity;
    [Option("num-predict", Default = AnalysisDefaults.GenerationLimit, HelpText = "Limite de réponse Ollama en tokens (-1 pour désactiver ce plafond).")]
    public int GenerationLimit { get; set; }

    [Option("context-window")] public int Window { get; set; } = AnalysisDefaults.ContextWindow;
    [Option("context-batch-chars")] public int Batch { get; set; } = AnalysisDefaults.ContextBatchChars;
    [Option("timeout")] public int Timeout { get; set; } = AnalysisDefaults.TimeoutSeconds;
    [Option("include-extensions")] public string Extensions { get; set; } = ImageSelection.SupportedExtensions;
    [Option("exclude-extensions")] public string ExcludeExtensions { get; set; } = "";
    [Option("include-pattern")] public string Include { get; set; } = "*";
    [Option("exclude-pattern")] public string Exclude { get; set; } = "";
}

/// <summary>Shares the disclosure and editorial policy of both CLI spellings.</summary>
public abstract class SemanticOptions
{
    [Option("think", Default = "false", HelpText = "Réflexion Ollama : false, true, default ou niveau déclaré par le modèle.")]
    public string Think { get; set; } = "false";

    [Option("show-thinking", HelpText = "Afficher la réflexion sur la sortie d’erreur uniquement.")]
    public bool ShowThinking { get; set; }

    [Option("send-reference-names", HelpText = "Transmettre les noms de la projection au serveur Ollama configuré, même distant.")]
    public bool SendNames { get; set; }
    [Option("aliases-only", HelpText = "Utiliser uniquement les alias, même en boucle locale.")]
    public bool AliasesOnly { get; set; }
    [Option("metadata-mode", Default = "enrich", HelpText = "preserve, complete, enrich ou replace.")]
    public string MetadataMode { get; set; } = "enrich";
    [Option("title-mode")] public string? TitleMode { get; set; }
    [Option("description-mode")] public string? DescriptionMode { get; set; }
    [Option("keywords-mode", Default = "merge", HelpText = "preserve, complete, merge ou replace.")]
    public string KeywordsMode { get; set; } = "merge";
    [Option("folder-depth", Default = 0)] public int FolderDepth { get; set; }
    [Option("no-filename")] public bool NoFile { get; set; }
    [Option("adopt-edits", HelpText = "Adopter les corrections éditoriales vérifiables avant analyse.")]
    public bool AdoptEdits { get; set; }
    [Option("no-consolidation", HelpText = "Publier les observations sans synthèse ni révision.")]
    public bool NoConsolidation { get; set; }
    [Option("consolidate-only", HelpText = "Consolider les observations XMP compatibles sans nouvelle analyse visuelle.")]
    public bool ConsolidateOnly { get; set; }
    [Option("consolidation-model", HelpText = "Modèle Ollama pour la synthèse et la révision.")]
    public string? ConsolidationModel { get; set; }
    [Option("consolidation-think", HelpText = "Réflexion Ollama pour la synthèse et la révision.")]
    public string? ConsolidationThink { get; set; }
    [Option("no-collective")] public bool NoCollective { get; set; }

    /// <summary>Allows only named policies, never numeric enum values.</summary>
    public EnrichmentOptions Policy(RestoreMode technical = RestoreMode.Complete)
    {
        if (NoConsolidation && ConsolidateOnly || SendNames && AliasesOnly || FolderDepth is < 0 or > 5 ||
            KeywordsMode is not ("merge" or "complete" or "replace" or "preserve") ||
            new[] { MetadataMode, TitleMode, DescriptionMode }.Any(v => v is not (null or "preserve" or "complete" or "replace" or "enrich")))
            throw new ArgumentException("Options d’analyse incompatibles ou invalides.");
        return new(Enum.Parse<EditorialMode>(TitleMode ?? MetadataMode, true),
            Enum.Parse<EditorialMode>(DescriptionMode ?? MetadataMode, true), Enum.Parse<EditorialMode>(KeywordsMode, true),
            technical, FileName: !NoFile, FolderDepth: FolderDepth, Collective: !NoCollective, AdoptEdits: AdoptEdits);
    }

    /// <summary>Creates the visual client with the disclosure and thinking choices of the command line.</summary>
    internal ChatReferenceModel CreateClient(HttpClient http, string model, int contextWindow, string url, int generationLimit) =>
        new OllamaClient(http, model, contextWindow, sendNames: SendNames || !AliasesOnly && AnalysisDefaults.LocalNames(url),
            generationLimit: generationLimit, think: Think, thinkingDiagnostic: ShowThinking ? Console.Error.WriteLine : null);

    /// <summary>Derives the text-only stages from the visual client.</summary>
    internal ConsolidationOptions Consolidation(ChatReferenceModel visual) =>
        visual.Consolidation(!NoConsolidation, ConsolidateOnly, ConsolidationModel, ConsolidationThink, Console.Error.WriteLine);
}
