using System.Diagnostics;
using ImageCatalog.Core;
using ImageCatalog.FaceRecognition;
using ImageCatalog.Faces;
using ImageCatalog.Index;

namespace ImageCatalog.Wpf.Features.PhotoCatalog;

/// <summary>Identifies the destructive-free selection shown before starting a recognition campaign.</summary>
public enum RecognitionScope { Folder, RecursiveFolder, Catalog }

/// <summary>Names the stages requested by the user.</summary>
internal enum CatalogTreatment { Detect, Represent, Group, Complete, Review, Consolidate, SyncPeople }

/// <summary>Reports a stage and optionally a measured completed/total ratio.</summary>
public sealed record CampaignProgress(string Text, int Done = 0, int? Total = null)
{
    public bool IsIndeterminate => Total is null;
    public int Maximum => Math.Max(1, Total ?? 1);
}

/// <summary>Captures one operation independently of later UI selection and queued progress.</summary>
internal sealed class CampaignRun(CatalogStore store, string treatment, string scope, string? folder = null)
{
    private readonly DateTimeOffset start = DateTimeOffset.Now;
    private readonly long clock = Stopwatch.GetTimestamp();
    private readonly long writes = store.WriteCount;
    internal string? Provider { get; set; }
    internal PersonGroupingPolicy? Policy { get; set; }
    internal PersonAnalysis? Analysis { get; set; }
    internal PersonGroupingReport? Grouping { get; set; }
    internal bool Simulation { get; set; }
    internal string? Outcome { get; set; }
    internal CatalogStore Store => store;
    internal long Writes => store.WriteCount - writes;

    /// <summary>Records a non-exceptional terminal condition at the stage that detected it.</summary>
    internal string End(string outcome, string message)
    {
        Outcome = outcome;
        return message;
    }

    /// <summary>Formats the captured context without vectors or original pixels.</summary>
    internal string Describe(string message, bool running = false)
    {
        var count = Writes;
        string state = running ? "En cours" : Outcome ?? (count == 0 ? "Terminé sans écriture" : "Terminé");
        List<string> lines = [$"{treatment} · {state}", $"Catalogue {store.CatalogId} · {store.Path}",
            $"Périmètre · {scope} {folder}", $"Début {start:yyyy-MM-dd HH:mm:ss zzz}"];
        if (!running)
        {
            lines.Add($"Fin {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} · durée {Stopwatch.GetElapsedTime(clock).TotalSeconds:F2} s");
            lines.Add($"Transactions validées sur cette instance pendant la tentative · {count}");
        }
        if (Provider is not null) lines.Add($"Fournisseur · {Provider}");
        if (Policy is { } policy)
            lines.Add($"Admission {policy.AdmissionThreshold}, référence {policy.ReliableReferenceThreshold}, marge {policy.MinimumCandidateMargin}, création sans référence {policy.AllowNewPeopleWithoutReferences}");
        lines.Add(message);
        return string.Join(Environment.NewLine, lines);
    }
}

/// <summary>Runs the existing engines in order against one catalog and one captured selection.</summary>
internal static class CatalogRecognitionWorkflow
{
    /// <summary>Owns and preflights the provider, retaining partial results if a later phase fails.</summary>
    internal static async Task<string> RunAsync(CatalogStore store, CatalogTreatment treatment, PersonGroupingPolicy policy,
        IReadOnlyList<RecognitionScopePhoto> selection, IFaceRepresentationProvider? provider,
        Func<Task<(CatalogIndexResult Result, IReadOnlyList<Guid> Added)>> index,
        IProgress<CampaignProgress> progress, CancellationToken token, CampaignRun? run = null)
    {
        run ??= new(store, treatment.ToString(), "Sélection");
        await using var ownedProvider = provider;
        if (provider is not null)
        {
            progress.Report(new("Validation du modèle SFace"));
            var status = await provider.InitializeAsync(token).ConfigureAwait(false);
            if (status != ProviderStatus.Ready) return run.End("Échec du fournisseur", ProviderMessage(status));
        }

        return await new RecognitionCampaign(store, treatment, policy, selection, progress, run, token)
            .RunAsync(provider, index).ConfigureAwait(false);
    }

    /// <summary>Processes the frozen paths with existing detection and storage-root rules.</summary>
    internal static async Task<(CatalogIndexResult Result, IReadOnlyList<Guid> Added)> IndexAsync(
        CatalogStore store, IReadOnlyList<RecognitionScopePhoto> selection, string[] discovery, StorageRoot? indexRoot,
        bool append, IProgress<CampaignProgress> progress, CancellationToken token, bool complete = false)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        using var model = new LazyCatalogDetector<YuNetFaceDetector>(() => new());
        IEnumerable<(StorageRoot Root, string[] Paths)> batches = indexRoot is not null
            ? [(indexRoot, selection.Select(photo => photo.Path).Concat(discovery).Distinct(comparer).ToArray())]
            : selection.GroupBy(photo => photo.Root).Select(group => (group.Key, group.Select(photo => photo.Path).ToArray()));
        var work = batches.ToArray();
        int total = work.Sum(batch => batch.Paths.Length);
        int done = 0;
        var indexed = new HashSet<Guid>();
        var result = new CatalogIndexResult(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        string label = (complete ? "Étape 1/3 · " : "") + "Indexation et détection";
        foreach (var batch in work)
        {
            token.ThrowIfCancellationRequested();
            var indexer = new CatalogIndexer(store, batch.Root, append, YuNetFaceDetector.Identity(), model, new FacePreviewExtractor());
            var next = await indexer.RunAsync(batch.Paths, token, message => Trace.TraceWarning(message),
                (count, _) => progress.Report(new(label, done + count, total)), indexed: id => indexed.Add(id)).ConfigureAwait(false);
            done += batch.Paths.Length;
            result = new(result.Created + next.Created, result.Updated + next.Updated, result.Reused + next.Reused,
                result.Errors + next.Errors, result.XmpReads + next.XmpReads, result.DirectoryScans + next.DirectoryScans,
                result.Inferences + next.Inferences, result.Portraits + next.Portraits, result.PortraitBytes + next.PortraitBytes,
                result.HeaderOpens + next.HeaderOpens);
        }
        return (result, indexed.ToArray());
    }

    /// <summary>Maps technical model states to actionable UI messages.</summary>
    internal static string ProviderMessage(ProviderStatus status) => status switch
    {
        ProviderStatus.NotConfigured => "Configurez le modèle SFace dans les paramètres.",
        ProviderStatus.Missing => "Fichier du modèle SFace introuvable.",
        ProviderStatus.WrongHash => "Empreinte du modèle SFace incorrecte.",
        ProviderStatus.IncompatibleModel or ProviderStatus.IncompatibleSignature => "Le modèle SFace est incompatible.",
        ProviderStatus.NativeUnavailable => "Le runtime natif ONNX est indisponible.",
        _ => $"Modèle SFace indisponible ({status})."
    };
}
