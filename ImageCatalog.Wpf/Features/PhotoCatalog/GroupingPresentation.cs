using ImageCatalog.Core;
using ImageCatalog.Index;

namespace ImageCatalog.Wpf.Features.PhotoCatalog;

/// <summary>Formats a grouping report without private identities.</summary>
internal static class GroupingPresentation
{
    /// <summary>Gives the first applicable conclusion of a grouping.</summary>
    /// <param name="result">The report of the engine.</param>
    /// <param name="photographs">The number of photographs in the scope.</param>
    public static string Conclude(PersonGroupingReport result, int photographs)
    {
        if (photographs == 0) return "Périmètre vide · vérifier le dossier et la racine";
        if (result.CurrentOccurrences == 0) return "Aucune occurrence courante éligible";
        if (result.UsableRepresentations == 0) return "Aucune représentation exploitable";
        if (result.Conflicts > 0 || result.Invalidated > 0) return "Publication interrompue ou invalidée";
        if (result.Deferred > 0) return "Décisions différées par précaution";
        if (result.Created + result.Associated > 0) return "Nouveaux rattachements";
        if (result.Ambiguous > 0) return "Candidatures à examiner";
        return result.Review + result.Unavailable + result.HumanConflicts > 0
            ? "Aucun nouveau rattachement · vérifications nécessaires"
            : "Périmètre à jour · aucun nouveau visage à regrouper";
    }

    /// <summary>Details the scope, the references, the decisions and the policy, one line each.</summary>
    /// <param name="result">The report of the engine.</param>
    /// <param name="policy">The policy applied.</param>
    /// <param name="photographs">The number of photographs in the scope.</param>
    public static string[] Describe(PersonGroupingReport result, PersonGroupingPolicy policy, int photographs) =>
    [
        $"Périmètre · {photographs} photographies, {result.CurrentOccurrences} occurrences courantes éligibles, " +
            $"{result.UsableRepresentations} représentations exploitables, {result.Unavailable} sans représentation, " +
            $"{result.Protected} liens humains protégés, {result.Unchanged} inchangés, {result.Review} à réexaminer",
        $"Catalogue · {result.AdmissibleReferences} références admissibles au départ, {result.PeopleWithoutReferences} propriétaires de visages sans ancrage " +
            $"({result.PeopleWithoutCurrentOccurrences} sans occurrence courante non ignorée, {result.PeopleWithoutValidEmbeddings} sans représentation, " +
            $"{result.PeopleWithoutAdmissibleAnchors} sans ancrage)",
        $"{result.Comparisons} comparaisons · {result.IncompleteCreations} créations avec comparaison incomplète",
        $"Catalogue · {result.AnchoredPeople} identités avec ancrage, références humaines {result.HumanReferences}, " +
            $"fondatrices {result.FounderReferences}, solides utilisables {result.SolidReferences}, " +
            $"{result.InvalidatedProofs} preuves de liens invalidées, {result.HumanConflicts} contradictions humaines",
        $"Regroupement · {result.Created} personnes, {result.Associated} associations, {result.Fragile} fragiles, " +
            $"{result.Ambiguous} ambiguïtés, {result.Deferred} décisions différées, {result.Blockers.Count} identités bloquantes, " +
            $"{result.Conflicts} conflits de publication, {result.Invalidated} décisions interrompues par invalidation, {result.Transactions} transactions",
        $"Fournisseur · {policy.ProviderIdentity} · admission {policy.AdmissionThreshold}, référence {policy.ReliableReferenceThreshold}, " +
            $"marge {policy.MinimumCandidateMargin}, création sans référence {policy.AllowNewPeopleWithoutReferences}"
    ];
}
