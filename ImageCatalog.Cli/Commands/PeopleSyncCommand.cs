using System.Text.Json;
using ImageCatalog.Index;

namespace ImageCatalog.Cli;

/// <summary>Exports catalog identities to the companions without any model.</summary>
internal static class PeopleSyncCommand
{
    /// <summary>Runs the export with an explicit scope and optional private diagnostics.</summary>
    public static async Task<int> RunAsync(PeopleSyncOptions options)
    {
        using var scope = new CommandScope();
        try { return await SynchronizeAsync(options, scope.Token); }
        catch (OperationCanceledException) when (scope.IsCancelled) { return 130; }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }

    /// <summary>Requires either the whole catalog or one directory, with a known companion naming.</summary>
    private static bool IsValid(PeopleSyncOptions options) =>
        options.Sync && options.Naming is "stem" or "append" && options.All != (options.Directory != null) &&
        !(options.All && options.Recursive) && (options.Directory == null || !string.IsNullOrWhiteSpace(options.Directory));

    /// <summary>Captures the scope, synchronizes it and prints the report.</summary>
    private static async Task<int> SynchronizeAsync(PeopleSyncOptions options, CancellationToken token)
    {
        if (!IsValid(options))
            throw new ArgumentException("Choisir --all-catalog ou --directory DOSSIER [--recursive] et stem ou append.");
        var catalog = CatalogStore.Open(options.Catalog, migrate: false);
        var selection = catalog.CaptureRecognitionScope(options.Directory, options.Recursive, token: token);
        var policy = new PeopleExport(!options.ExcludeHuman, options.Policy == null ? null : PersonGroupingPolicy.Load(options.Policy),
            options.Identifiers, options.Simulation, options.Naming == "append", PublicIds: options.PublicIds);
        var report = await catalog.SyncPeopleAsync(selection, policy, token: token);
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { IncludeFields = true }));
        if (options.Private) Console.Error.WriteLine(JsonSerializer.Serialize(report.Details));
        return report.ExitCode;
    }
}
