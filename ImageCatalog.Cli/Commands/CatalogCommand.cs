using System.Text.Json;
using System.Text.Json.Serialization;
using ImageCatalog.FaceRecognition;
using ImageCatalog.FaceRecognition.SFace;
using ImageCatalog.Index;
using ImageCatalog.RecognitionPipeline;

namespace ImageCatalog.Cli;

/// <summary>Executes the operations that need only the catalog, before resolving source or Ollama settings.</summary>
internal static class CatalogCommand
{
    /// <summary>Runs the requested catalog operation.</summary>
    /// <returns>The exit code, or null when the options describe an analysis of photographs.</returns>
    public static async Task<int?> TryRunAsync(Options options, CancellationToken token)
    {
        if (options.GroupAction != null && options.GroupPeoplePolicy == null)
            throw new ArgumentException("--group-action requires --group-people.");
        if (options.GroupPeoplePolicy is { } policy) return GroupPeople(options, policy, token);
        if (options.SimilarOccurrence is { } occurrence) return FindSimilar(options, occurrence, token);
        if (options.RecognitionModel is { } model) return await RecognizeAsync(options, model, token);
        return Administer(options);
    }

    /// <summary>Groups people, or runs one of the explicit review passes.</summary>
    private static int GroupPeople(Options options, string policyFile, CancellationToken token)
    {
        var policy = PersonGroupingPolicy.Load(policyFile);
        var store = CatalogStore.Open(options.Catalog!);
        if (options.GroupAction is null or "group")
        {
            var result = store.GroupPeople(policy, token);
            Console.WriteLine(JsonSerializer.Serialize(result));
            return result.Cancelled ? 130 : result.Conflicts == 0 ? 0 : 1;
        }
        var analysis = options.GroupAction switch
        {
            "review" => store.ReevaluatePeople(policy, token: token),
            "consolidate" => store.FindConsolidations(policy, token: token),
            _ => throw new ArgumentException("--group-action: group, review or consolidate.")
        };
        Console.WriteLine(JsonSerializer.Serialize(analysis));
        return analysis.Interrupted ? 1 : 0;
    }

    /// <summary>Prints the technical neighbors of one occurrence.</summary>
    private static int FindSimilar(Options options, string occurrence, CancellationToken token)
    {
        if (!Guid.TryParse(occurrence, out Guid target))
            throw new ArgumentException("UUID d’occurrence invalide.");
        var store = CatalogStore.Open(options.Catalog!, integrityCheck: false, migrate: false);
        var snapshot = store.ReadFaceSimilaritySnapshot(options.SimilarityProvider!, token);
        var source = snapshot.FindOccurrence(target);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            snapshot.CatalogId, snapshot.ProviderId, Provider = snapshot.Provider.Identity,
            Dimensions = snapshot.Provider.RepresentationDimensions, snapshot.PurgeGeneration,
            snapshot.Count, snapshot.InvalidRepresentations, Target = source,
            Candidates = snapshot.Search(target, options.SimilarityTop, options.SimilarityMinimum, token)
        }));
        return source is null ? 2 : 0;
    }

    /// <summary>Computes the missing representations with the local model.</summary>
    private static async Task<int> RecognizeAsync(Options options, string model, CancellationToken token)
    {
        var catalog = CatalogStore.Open(options.Catalog!);
        await using var provider = new SFaceProvider(model);
        var result = await new IncrementalRecognition(catalog, provider).RunAsync(token);
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } }));
        int failures = result.ReadErrors + result.DecodeErrors + result.PreparationErrors + result.InferenceErrors +
            result.IncompatibleOutputs + result.ProviderErrors + result.SourceChanged + result.Refused + result.TooManyOccurrences;
        return result.ProviderStatus == ProviderStatus.Ready && failures == 0 ? 0 : 1;
    }

    /// <summary>Runs one administration or search command.</summary>
    private static int? Administer(Options options)
    {
        bool[] commands = [options.CreateCatalog, options.Search is not null, options.BackupCatalog is not null,
            options.RestoreCatalog is not null, options.RebuildCatalogSearch, options.EstimateDetectionCleanup, options.PruneDetections];
        int count = commands.Count(enabled => enabled);
        if (count == 0) return null;
        if (count != 1 || options.Catalog is null || HasSourceOptions(options))
            throw new ArgumentException("Choisir une seule commande d’administration ou de recherche avec --catalog.");
        var catalog = options.CreateCatalog ? CatalogStore.Create(options.Catalog) :
            options.RestoreCatalog is { } backup ? CatalogStore.Restore(backup, options.Catalog) :
            CatalogStore.Open(options.Catalog);
        Console.WriteLine(Execute(options, catalog));
        return 0;
    }

    /// <summary>Detects settings that only apply to photographs.</summary>
    private static bool HasSourceOptions(Options options) =>
        options.IndexOnly || options.FacesOnly || options.DetectFaces || options.SaveFaceCache || options.DryRun ||
        options.ImportFaceCache || options.RefreshIndex || options.StorageRoot is not null || !string.IsNullOrEmpty(options.Directory);

    /// <summary>Applies the command to an open catalog and returns its JSON result.</summary>
    private static string Execute(Options options, CatalogStore catalog)
    {
        if (options.Search is { } text) return JsonSerializer.Serialize(catalog.Search(new(Text: text)));
        if (options.PruneDetections) return JsonSerializer.Serialize(catalog.PruneDetections());
        if (options.EstimateDetectionCleanup) return JsonSerializer.Serialize(catalog.EstimateDetectionCleanup());
        if (options.BackupCatalog is { } destination) catalog.BackupTo(destination);
        if (options.RebuildCatalogSearch) catalog.RebuildSearch();
        return JsonSerializer.Serialize(new { catalog.CatalogId, catalog.Path, CatalogStore.SchemaVersion });
    }
}
