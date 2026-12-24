using ImageCatalog.Core;
using ImageCatalog.FaceRecognition;
using ImageCatalog.Index;
using ImageCatalog.RecognitionPipeline;

namespace ImageCatalog.Wpf.Features.PhotoCatalog;

/// <summary>Runs the stages of one treatment in order and accumulates their readable results.</summary>
internal sealed class RecognitionCampaign(CatalogStore store, CatalogTreatment treatment, PersonGroupingPolicy policy,
    IReadOnlyList<RecognitionScopePhoto> selection, IProgress<CampaignProgress> progress, CampaignRun run, CancellationToken token)
{
    private readonly List<string> summary = [];
    private Guid[] ids = selection.Select(photo => photo.PhotographId).ToArray();

    /// <summary>Stops at the first stage that prevents the following ones.</summary>
    internal async Task<string> RunAsync(IFaceRepresentationProvider? provider,
        Func<Task<(CatalogIndexResult Result, IReadOnlyList<Guid> Added)>> index)
    {
        if (treatment is CatalogTreatment.Detect or CatalogTreatment.Complete &&
            await DetectAsync(index).ConfigureAwait(false) is { } undetected) return undetected;
        if (provider is not null && await RepresentAsync(provider).ConfigureAwait(false) is { } unrepresented) return unrepresented;
        if (ids.Length == 0 && run.Outcome is null) run.Outcome = "Périmètre vide";
        return treatment switch
        {
            CatalogTreatment.Review or CatalogTreatment.Consolidate => Analyze(),
            CatalogTreatment.Group or CatalogTreatment.Complete => Group(),
            _ => string.Join(" | ", summary)
        };
    }

    /// <summary>Numbers a stage only within the complete treatment.</summary>
    private string Prefix(int stage) => treatment == CatalogTreatment.Complete ? $"Étape {stage}/3 · " : "";

    /// <summary>Indexes the selection and extends it with the photographs added.</summary>
    /// <returns>The final message of an interrupted campaign, or null to continue.</returns>
    private async Task<string?> DetectAsync(Func<Task<(CatalogIndexResult Result, IReadOnlyList<Guid> Added)>> index)
    {
        token.ThrowIfCancellationRequested();
        progress.Report(new(Prefix(1) + "Indexation et détection"));
        token.ThrowIfCancellationRequested();
        var (report, added) = await index().ConfigureAwait(false);
        ids = ids.Concat(added).Distinct().ToArray();
        summary.Add($"Détection · {report.Created} ajoutées, {report.Updated} actualisées, {report.Reused} réutilisées, {report.Errors} erreurs");
        if (report.Errors == 0) return null;
        run.Outcome = "Terminé avec erreurs";
        return report.Created + report.Updated + report.Reused == 0
            ? run.End("Interrompu", string.Join(" | ", summary) + " · traitement interrompu.") : null;
    }

    /// <summary>Calculates the missing representations.</summary>
    /// <returns>The final message of an interrupted campaign, or null to continue.</returns>
    private async Task<string?> RepresentAsync(IFaceRepresentationProvider provider)
    {
        token.ThrowIfCancellationRequested();
        string label = Prefix(2) + "Reconnaissance";
        progress.Report(new(label, 0, ids.Length));
        var stats = new ForwardProgress<RecognitionProgress>(value => progress.Report(new(
            $"{label} · {value.ToProcess} à traiter, {value.Reused} réutilisées, {value.Calculated} calculées, {value.Persisted} persistées, {value.Errors} erreurs",
            value.Examined, value.Total)));
        var result = await new IncrementalRecognition(store, provider).RunAsync(ids, stats, token).ConfigureAwait(false);
        if (result.ProviderStatus != ProviderStatus.Ready)
            return run.End("Interrompu", string.Join(" | ", summary.Append(CatalogRecognitionWorkflow.ProviderMessage(result.ProviderStatus))));
        if (result.ReadErrors + result.DecodeErrors + result.PreparationErrors + result.InferenceErrors +
            result.IncompatibleOutputs + result.SourceChanged + result.TooManyOccurrences > 0) run.Outcome = "Terminé avec erreurs";
        summary.Add($"Reconnaissance · {result.Examined} examinées, {result.Reused} réutilisées, {result.Calculated} calculées, {result.Persisted} persistées, " +
            $"{result.NoDetection} sans détection, {result.PendingContinuity} continuités à vérifier, {result.ReadErrors} erreurs de lecture, " +
            $"{result.DecodeErrors} de décodage, {result.PreparationErrors} de préparation, {result.InferenceErrors} d’inférence, " +
            $"{result.IncompatibleOutputs} sorties incompatibles, {result.ProviderErrors} erreurs fournisseur, {result.SourceChanged} sources modifiées, {result.Refused} refus de publication");
        return result.Refused != 0 || result.ProviderErrors != 0
            ? run.End("Interrompu", string.Join(" | ", summary) + " · reconnaissance partielle, traitement interrompu.") : null;
    }

    /// <summary>Reviews the automatic links or searches for consolidations.</summary>
    private string Analyze()
    {
        token.ThrowIfCancellationRequested();
        var stats = new ForwardProgress<PersonGroupingProgress>(value => progress.Report(new(value.Phase, value.Examined, value.Total)));
        var analysis = treatment == CatalogTreatment.Review
            ? store.ReevaluatePeople(policy, ids.ToHashSet(), stats, token)
            : store.FindConsolidations(policy, ids.ToHashSet(), stats, token);
        token.ThrowIfCancellationRequested();
        if (analysis.Interrupted) run.Outcome = "Interrompu par un conflit";
        run.Analysis = analysis;
        string text = $"{analysis.Examined} éléments examinés · {analysis.Comparisons} comparaisons · " +
            $"{analysis.Promoted} liens consolidés sur place · {analysis.Flagged} à réexaminer · {analysis.Suggestions.Count} suggestions";
        if (treatment == CatalogTreatment.Consolidate)
            return text + $" · créations initialement incomplètes : {analysis.IncompletePending} en attente, {analysis.IncompleteCompared} comparables, {analysis.IncompleteMatches} avec rapprochement";
        return text + $" · {analysis.Propagated} invalidations propagées dont {analysis.OutsideScope} hors périmètre · {analysis.Abandoned} promotions abandonnées" +
            (analysis.MayNeedAnotherReview ? " · Un nouveau réexamen peut être utile." : "");
    }

    /// <summary>Groups the faces of the scope into people.</summary>
    private string Group()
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
        return string.Join(Environment.NewLine, [GroupingPresentation.Conclude(result, ids.Length), .. summary,
            .. GroupingPresentation.Describe(result, policy, ids.Length)]);
    }

    /// <summary>Transforms engine progress on the worker before throttled UI dispatch.</summary>
    private sealed class ForwardProgress<T>(Action<T> report) : IProgress<T>
    {
        /// <inheritdoc />
        public void Report(T value) => report(value);
    }
}
