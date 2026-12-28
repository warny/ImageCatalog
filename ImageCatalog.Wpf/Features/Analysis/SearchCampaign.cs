using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.PromptEditor;
using ImageCatalog.Wpf.Features.Settings;
using System.IO;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Names explicit commands on a frozen set of catalog identities.</summary>
public enum SearchOperation { Analyze, Force, Consolidate, Resolve, Inspect, Index, Detect, Sync, Recognize }

/// <summary>Freezes the user-approved inputs while leaving checkpoint ownership to the existing runner.</summary>
public sealed record SearchCampaign(SearchTarget[] Targets, SearchOperation Operation, CatalogPreferences Settings, string? CommonPrompt)
{
    /// <summary>Separates unrelated directories unless a shared series was explicitly requested.</summary>
    internal string[][] Groups() => Targets.Select(t => t.Path).Order(StringComparer.Ordinal)
        .GroupBy(path => CommonPrompt == null ? Path.GetDirectoryName(path) : "", StringComparer.OrdinalIgnoreCase)
        .Select(group => group.ToArray()).ToArray();
}

public sealed partial class AnalysisViewModel
{
    private CancellationTokenSource? batch;

    /// <summary>Owns the entire job, including prompt reads between two pipeline executions.</summary>
    internal Task RunSelectionAsync(SearchCampaign selection)
    {
        if (IsRunning || CanStartCatalogOperation?.Invoke() == false || selection.Targets.Length == 0)
            throw new InvalidOperationException("Sélection vide ou traitement en cours.");
        return running = ExecuteSelectionAsync(selection);
    }

    /// <summary>Reuses the standard pipeline and stops after cancellation or partial publication.</summary>
    private async Task ExecuteSelectionAsync(SearchCampaign selection)
    {
        using var lifetime = new CancellationTokenSource();
        batch = lifetime;
        NotifyRun();
        try
        {
            var groups = selection.Groups();
            var options = selection.Settings;
            if (selection.CommonPrompt != null)
                options = options with { StatePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ImageCatalog", "series", $"{options.ActiveCatalog!.CatalogId:N}.json") };
            for (int i = 0; i < groups.Length; i++)
            {
                var files = groups[i];
                var folder = Path.GetDirectoryName(files[0])!;
                bool resolve = selection.Operation == SearchOperation.Resolve;
                var prompt = selection.CommonPrompt ?? (resolve ? "" :
                    await Task.Run(() => PromptEditorViewModel.Read(folder), lifetime.Token));
                lifetime.Token.ThrowIfCancellationRequested();
                await RunAsync(new(folder, files, prompt, options, selection.Operation == SearchOperation.Force,
                    ResolveOnly: resolve, ConsolidateOnly: selection.Operation == SearchOperation.Consolidate),
                    group: $"{i + 1}/{groups.Length}");
                if (State != ExecutionState.Success) break;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            State = ExecutionState.Cancelled;
            Message = "Sélection annulée.";
        }
        finally
        {
            batch = null;
            cancelling = false;
            NotifyRun();
        }
    }
}
