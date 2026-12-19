using System.Diagnostics;
using ImageCatalog.Core;
using ImageCatalog.FaceRecognition;
using ImageCatalog.Faces;
using ImageCatalog.Index;
using ImageCatalog.RecognitionPipeline;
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

        string Prefix(int stage) => treatment == CatalogTreatment.Complete ? $"Étape {stage}/3 · " : "";
        List<string> summary = [];
        Guid[] ids = selection.Select(photo => photo.PhotographId).ToArray();
        if (treatment is CatalogTreatment.Detect or CatalogTreatment.Complete)
        {
            token.ThrowIfCancellationRequested();
            progress.Report(new(Prefix(1) + "Indexation et détection"));
            token.ThrowIfCancellationRequested();
            var (report, added) = await index().ConfigureAwait(false);
            ids = ids.Concat(added).Distinct().ToArray();
            summary.Add($"Détection · {report.Created} ajoutées, {report.Updated} actualisées, {report.Reused} réutilisées, {report.Errors} erreurs");
            if (report.Errors != 0) run.Outcome = "Terminé avec erreurs";
            if (report.Errors != 0 && report.Created + report.Updated + report.Reused == 0)
                return run.End("Interrompu", string.Join(" | ", summary) + " · traitement interrompu.");
        }
        if (provider is not null)
        {
            token.ThrowIfCancellationRequested();
            string label = Prefix(2) + "Reconnaissance";
            progress.Report(new(label, 0, ids.Length));
            var stats = new ForwardProgress<RecognitionProgress>(value => progress.Report(new(
                $"{label} · {value.ToProcess} à traiter, {value.Reused} réutilisées, {value.Calculated} calculées, {value.Persisted} persistées, {value.Errors} erreurs",
                value.Examined, value.Total)));
            var result = await new IncrementalRecognition(store, provider).RunAsync(ids, stats, token).ConfigureAwait(false);
            if (result.ProviderStatus != ProviderStatus.Ready)
                return run.End("Interrompu", string.Join(" | ", summary.Append(ProviderMessage(result.ProviderStatus))));
            if (result.ReadErrors + result.DecodeErrors + result.PreparationErrors + result.InferenceErrors +
                result.IncompatibleOutputs + result.SourceChanged + result.TooManyOccurrences > 0) run.Outcome = "Terminé avec erreurs";
            summary.Add($"Reconnaissance · {result.Examined} examinées, {result.Reused} réutilisées, {result.Calculated} calculées, {result.Persisted} persistées, " +
                $"{result.NoDetection} sans détection, {result.PendingContinuity} continuités à vérifier, {result.ReadErrors} erreurs de lecture, " +
                $"{result.DecodeErrors} de décodage, {result.PreparationErrors} de préparation, {result.InferenceErrors} d’inférence, " +
                $"{result.IncompatibleOutputs} sorties incompatibles, {result.ProviderErrors} erreurs fournisseur, {result.SourceChanged} sources modifiées, {result.Refused} refus de publication");
            if (result.Refused != 0 || result.ProviderErrors != 0)
                return run.End("Interrompu", string.Join(" | ", summary) + " · reconnaissance partielle, traitement interrompu.");
        }
        if (ids.Length == 0 && run.Outcome is null) run.Outcome = "Périmètre vide";
        if (treatment is CatalogTreatment.Review or CatalogTreatment.Consolidate)
        {
            token.ThrowIfCancellationRequested();
            var stats = new ForwardProgress<PersonGroupingProgress>(p => progress.Report(new(p.Phase, p.Examined, p.Total)));
            var analysis = treatment == CatalogTreatment.Review
                ? store.ReevaluatePeople(policy, ids.ToHashSet(), stats, token)
                : store.FindConsolidations(policy, ids.ToHashSet(), stats, token);
            token.ThrowIfCancellationRequested();
            if (analysis.Interrupted) run.Outcome = "Interrompu par un conflit";
            run.Analysis = analysis;
            return $"{analysis.Examined} éléments examinés · {analysis.Comparisons} comparaisons · " +
                $"{analysis.Promoted} liens consolidés sur place · {analysis.Flagged} à réexaminer · {analysis.Suggestions.Count} suggestions" +
                (treatment == CatalogTreatment.Review ?
                    $" · {analysis.Propagated} invalidations propagées dont {analysis.OutsideScope} hors périmètre · {analysis.Abandoned} promotions abandonnées" +
                    (analysis.MayNeedAnotherReview ? " · Un nouveau réexamen peut être utile." : "") : "") +
                (treatment == CatalogTreatment.Consolidate ?
                    $" · créations initialement incomplètes : {analysis.IncompletePending} en attente, {analysis.IncompleteCompared} comparables, {analysis.IncompleteMatches} avec rapprochement" : "");
        }
        if (treatment is CatalogTreatment.Group or CatalogTreatment.Complete)
        {
            token.ThrowIfCancellationRequested();
            string label = Prefix(3) + "Regroupement";
            var stats = new ForwardProgress<PersonGroupingProgress>(value => progress.Report(new(
                $"{label} · {value.Phase} : {value.Created} créations, {value.Associated} associations, {value.Fragile} fragiles, {value.Ambiguous} ambiguïtés, {value.Deferred} reports",
                value.Examined, value.Total)));
            var result = store.GroupPeople(policy, ids.ToHashSet(), stats, token);
            token.ThrowIfCancellationRequested();
            if (result.Conflicts + result.Invalidated > 0) run.Outcome = "Interrompu par un conflit";
            run.Grouping = result;
            string outcome = ids.Length == 0 ? "Périmètre vide · vérifier le dossier et la racine" :
                result.CurrentOccurrences == 0 ? "Aucune occurrence courante éligible" :
                result.UsableRepresentations == 0 ? "Aucune représentation exploitable" :
                result.Conflicts > 0 || result.Invalidated > 0 ? "Publication interrompue ou invalidée" :
                result.Deferred > 0 ? "Décisions différées par précaution" :
                result.Created + result.Associated > 0 ? "Nouveaux rattachements" :
                result.Ambiguous > 0 ? "Candidatures à examiner" :
                result.Review + result.Unavailable + result.HumanConflicts > 0 ? "Aucun nouveau rattachement · vérifications nécessaires" :
                "Périmètre à jour · aucun nouveau visage à regrouper";
            summary.Insert(0, outcome);
            summary.Add($"Périmètre · {ids.Length} photographies, {result.CurrentOccurrences} occurrences courantes éligibles, " +
                $"{result.UsableRepresentations} représentations exploitables, {result.Unavailable} sans représentation, " +
                $"{result.Protected} liens humains protégés, {result.Unchanged} inchangés, {result.Review} à réexaminer");
            summary.Add($"Catalogue · {result.AdmissibleReferences} références admissibles au départ, {result.PeopleWithoutReferences} propriétaires de visages sans ancrage " +
                $"({result.PeopleWithoutCurrentOccurrences} sans occurrence courante non ignorée, {result.PeopleWithoutValidEmbeddings} sans représentation, " +
                $"{result.PeopleWithoutAdmissibleAnchors} sans ancrage)");
            summary.Add($"{result.Comparisons} comparaisons · {result.IncompleteCreations} créations avec comparaison incomplète");
            summary.Add($"Catalogue · {result.AnchoredPeople} identités avec ancrage, références humaines {result.HumanReferences}, " +
                $"fondatrices {result.FounderReferences}, solides utilisables {result.SolidReferences}, " +
                $"{result.InvalidatedProofs} preuves de liens invalidées, {result.HumanConflicts} contradictions humaines");
            summary.Add($"Regroupement · {result.Created} personnes, {result.Associated} associations, {result.Fragile} fragiles, " +
                $"{result.Ambiguous} ambiguïtés, {result.Deferred} décisions différées, {result.Blockers.Count} identités bloquantes, " +
                $"{result.Conflicts} conflits de publication, {result.Invalidated} décisions interrompues par invalidation, {result.Transactions} transactions");
            summary.Add($"Fournisseur · {policy.ProviderIdentity} · admission {policy.AdmissionThreshold}, référence {policy.ReliableReferenceThreshold}, " +
                $"marge {policy.MinimumCandidateMargin}, création sans référence {policy.AllowNewPeopleWithoutReferences}");
            return string.Join(Environment.NewLine, summary);
        }
        return string.Join(" | ", summary);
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

    /// <summary>Transforms engine progress on the worker before throttled UI dispatch.</summary>
    private sealed class ForwardProgress<T>(Action<T> report) : IProgress<T>
    {
        /// <inheritdoc />
        public void Report(T value) => report(value);
    }
}
