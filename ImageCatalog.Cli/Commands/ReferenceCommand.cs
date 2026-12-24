using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Ollama;

namespace ImageCatalog.Cli;

/// <summary>Shares the campaign engine with WPF and keeps inspection, restoration and resolution offline.</summary>
internal sealed class ReferenceCommand(ReferenceOptions options, ReferenceReport report, CancellationToken token)
{
    private const int InvalidUsage = 2;
    private static readonly string[] Filters = [.. Enum.GetNames<ReferenceStatus>(), "CollectiveStale", "RevisionStale",
        "SelectionChanged", "Incomplete", "Unknown", "DocumentaryStale", "Unchecked", "Publish", "Inference"];

    /// <summary>Validates the exclusive action, runs it and always prints its report.</summary>
    public static async Task<int> RunAsync(ReferenceOptions options)
    {
        if (new[] { options.Analyze, options.Resolve, options.Check, options.Restore }.Count(action => action != null) != 1 ||
            options.Naming is not ("append" or "stem") || options.Check != null && options.Simulation) return InvalidUsage;
        using var scope = new CommandScope();
        var report = new ReferenceReport { Simulated = options.Simulation };
        try { return await new ReferenceCommand(options, report, scope.Token).ExecuteAsync(); }
        catch (OperationCanceledException) when (scope.IsCancelled) { report.Cancelled = true; return 130; }
        catch (Exception ex) { report.Errors++; Console.Error.WriteLine(ex.Message); return 1; }
        finally
        {
            Console.WriteLine(JsonSerializer.Serialize(new { options.Simulation, report }, new JsonSerializerOptions { IncludeFields = true }));
        }
    }

    /// <summary>Selects the files and dispatches the requested action.</summary>
    private async Task<int> ExecuteAsync()
    {
        if (!HasCompatibleActions() || !HasKnownModes()) return InvalidUsage;
        var mode = Enum.Parse<RestoreMode>(options.RestoreMode.Replace("-", ""), true);
        var policy = options.Policy(mode);
        string selected = Path.GetFullPath(options.Analyze ?? options.Resolve ?? options.Restore ?? options.Check!);
        bool folder = Directory.Exists(selected);
        if (!folder && HasFolderFilters()) return InvalidUsage;
        string directory = folder ? selected : Path.GetDirectoryName(selected)!;
        string[] files = folder ? ImageSelection.Enumerate(directory, token, options.Recursive, options.Extensions,
            options.ExcludeExtensions, options.Include, options.Exclude) : [selected];
        report.Selected = files.Length;

        if (options.Analyze != null)
        {
            if (options.SendNames && options.AliasesOnly) return InvalidUsage;
            await AnalyzeAsync(directory, files, policy);
        }
        else if (options.Check != null) return await CheckAsync(files, policy);
        else await ProcessOfflineAsync(files, mode);
        report.Completed = report.Errors == 0;
        return report.Errors == 0 ? 0 : 1;
    }

    /// <summary>Rejects options that belong to another action.</summary>
    private bool HasCompatibleActions() =>
        (!options.AdoptEdits || options.Analyze != null) && (!options.Documentary || options.Check != null) &&
        (options.Property == null || options.Restore != null) &&
        (options.Restore == null || options.RestoreMode != "preserve");

    /// <summary>Accepts only documented policy names and folder depths.</summary>
    private bool HasKnownModes() =>
        options.FolderDepth is >= 0 and <= 5 &&
        options.RestoreMode is "complete" or "repair-technical" or "reconstruct" or "preserve" &&
        options.KeywordsMode is "merge" or "complete" or "replace" or "preserve" &&
        new[] { options.MetadataMode, options.TitleMode, options.DescriptionMode }
            .All(value => value is null or "preserve" or "complete" or "replace" or "enrich");

    /// <summary>Detects selection filters that have no meaning for a single file.</summary>
    private bool HasFolderFilters() =>
        options.Recursive || options.Include != "*" || options.Exclude != "" ||
        options.Extensions != ImageSelection.SupportedExtensions || options.ExcludeExtensions != "";

    /// <summary>Runs the shared inference campaign.</summary>
    private async Task AnalyzeAsync(string directory, string[] files, EnrichmentOptions policy)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = AnalysisDefaults.ValidateEndpoint(options.Url, options.Naming, options.Timeout, options.Window),
            Timeout = TimeSpan.FromSeconds(options.Timeout)
        };
        var visual = options.CreateClient(http, options.Model, options.Window, options.Url, options.GenerationLimit);
        await ReferenceRunner.RunAsync(directory, files, visual, options.Model, http.BaseAddress, options.Window, options.Naming, options.State,
            new(options.Readers, options.Workers, options.Capacity, options.Batch, options.Instruction),
            options.Force, options.Simulation, token, report: report, enrichment: policy, consolidation: options.Consolidation(visual));
    }

    /// <summary>Prints the freshness of the selected analyses.</summary>
    private async Task<int> CheckAsync(string[] files, EnrichmentOptions policy)
    {
        if (options.Filter != null && !Filters.Contains(options.Filter, StringComparer.OrdinalIgnoreCase)) return InvalidUsage;
        foreach (var row in await CreateCache().InspectSeriesAsync(files, token, options.Documentary, policy))
        {
            if (options.Filter == null || Labels(row).Contains(options.Filter, StringComparer.OrdinalIgnoreCase))
                Console.WriteLine(JsonSerializer.Serialize(new { row.Path, row.Documentary, row.NeedsInference, status = row.Status.ToString(), row.History, row.ScopeCompatible, row.SelectionChanged, row.CollectiveStale, row.RevisionStale }));
            else report.Excluded++;
        }
        report.Completed = true;
        return 0;
    }

    /// <summary>Lists every filter name satisfied by an inspected photograph.</summary>
    private static IEnumerable<string> Labels(ReferenceAssessment row)
    {
        yield return row.Status.ToString();
        if (row.Documentary == "Stale") yield return "DocumentaryStale";
        if (row.Documentary is "Unchecked" or "Publish") yield return row.Documentary;
        if (row.NeedsInference) yield return "Inference";
        if (row.History != "Current") yield return row.History;
        if (row.SelectionChanged) yield return "SelectionChanged";
        if (row.CollectiveStale) yield return "CollectiveStale";
        if (row.RevisionStale) yield return "RevisionStale";
    }

    /// <summary>Restores or resolves each file while keeping individual failures separate.</summary>
    private async Task ProcessOfflineAsync(string[] files, RestoreMode mode)
    {
        var cache = CreateCache();
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (options.Restore != null) await RestoreAsync(cache, path, mode);
                else await ResolveAsync(cache, path);
            }
            catch (Exception ex) when (CommandScope.IsFileFailure(ex))
            {
                report.Errors++;
                Console.Error.WriteLine($"{path} — {ex.Message}");
            }
        }
    }

    /// <summary>Rebuilds the metadata of one companion from its original.</summary>
    private async Task RestoreAsync(XmpFaceCache cache, string path, RestoreMode mode)
    {
        var restored = await cache.RestoreAsync(path, mode, options.Simulation, token,
            options.Property?.Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet());
        Console.WriteLine(JsonSerializer.Serialize(restored));
        if (!restored.Result.Changed) report.Unchanged++;
        else if (restored.Outcome == "Créé") report.Created++;
        else report.Modified++;
    }

    /// <summary>Refreshes the names of one companion without inference.</summary>
    private async Task ResolveAsync(XmpFaceCache cache, string path)
    {
        var result = await cache.ProcessReferencesAsync(path, null, "", "", token, options.Simulation);
        if (result.Changed) report.Modified++;
        else report.Unchanged++;
    }

    /// <summary>Applies the selected companion naming.</summary>
    private XmpFaceCache CreateCache() => new(options.Naming == "append");
}
