using ImageCatalog.Core;
using ImageCatalog.Index;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Formats a recorded comparison without presenting historical evidence as current.</summary>
internal static class AmbiguityPresentation
{
    /// <summary>Describes the evaluation, its policy, its provider and the target.</summary>
    public static string Summarize(AmbiguityReview review)
    {
        string diagnostic = Diagnose(review);
        string comparison = review.Current ? "Écart" : "Écart historique entre les candidats d’origine";
        return $"{DescribeStatus(review)} · {review.EvaluatedUtc:u} · {string.Join(" · ", ListReasons(review.Causes))}\n" +
            (diagnostic.Length == 0 ? "" : diagnostic + "\n") +
            $"Politique v{review.PolicyVersion} · admission {review.Admission:F5} · marge requise {review.RequiredMargin:F5} · " +
            $"{comparison} {review.Margin?.ToString("F5") ?? "indisponible"}\nFournisseur {review.Provider} · génération {review.Generation}\n" +
            $"Cible {review.Target.RelativePath} · détection {review.Target.Confidence:P0} · {ValidationPresentation.Badge(review.Target)}";
    }

    /// <summary>Distinguishes homonyms and exposes the rank, redirect and rejection of a candidate.</summary>
    public static string Label(AmbiguousCandidate candidate)
    {
        string label = $"{candidate.Name ?? "Sans nom"} · {candidate.Person.ToString("N")[^6..]}";
        if (candidate.State == PersonState.Unknown) label += " · Inconnue";
        if (candidate.Rank is { } rank) label = $"Rang {rank} · " + label;
        if (candidate.ActiveId is { } redirect && redirect != candidate.Person) label += $" → {redirect:N}";
        if (candidate.Rejected) label += " · Rejetée";
        return label;
    }

    /// <summary>Names the role of a compared reference.</summary>
    public static string DescribeRole(CandidateReference reference) =>
        (reference.Anchor ? "Ancrage" : "Référence") + (reference.Best == true ? " · Meilleure" : "") +
        (reference.Current ? "" : " · Historique");

    /// <summary>Formats the recorded score, which older evaluations may lack.</summary>
    public static string DescribeScore(CandidateReference reference) =>
        reference.Cosine is { } value ? $"Cosinus {value:F5}" : "Score historique indisponible";

    /// <summary>States whether the evaluation is current, exhausted, under manual review or historical.</summary>
    private static string DescribeStatus(AmbiguityReview review)
    {
        if (review.Current) return "Dernière évaluation";
        bool exhausted = review.ManualReview && review.Target.CanAssociate &&
            !review.Candidates.Any(candidate => candidate.Person == candidate.ActiveId && !candidate.Rejected);
        if (exhausted) return "Aucune candidature admissible · visage libre";
        return review.ManualReview && review.CanResolve ? "Examen manuel · preuve historique" : "Évaluation historique";
    }

    /// <summary>Explains why the recorded proof is incomplete or no longer valid.</summary>
    private static string Diagnose(AmbiguityReview review)
    {
        if (review.CandidatesRemoved) return "Preuve historique incomplète · une ou plusieurs candidatures ont été supprimées.";
        if (review.Invalidated) return "Preuve historique invalidée par la perte d’une référence.";
        return review.Current ? "" : "Évaluation historique · validité automatique non établie.";
    }

    /// <summary>Lists the recorded causes of the ambiguity.</summary>
    private static List<string> ListReasons(AmbiguityCause causes)
    {
        List<string> reasons = [];
        if (causes.HasFlag(AmbiguityCause.Margin)) reasons.Add("Marge insuffisante");
        if (causes.HasFlag(AmbiguityCause.Tie)) reasons.Add("Égalité");
        if (causes.HasFlag(AmbiguityCause.Anchor)) reasons.Add("Ancrage insuffisant");
        if (causes.HasFlag(AmbiguityCause.Unavailable)) reasons.Add("Références indisponibles");
        if (reasons.Count == 0) reasons.Add("Motif historique indisponible");
        return reasons;
    }
}
