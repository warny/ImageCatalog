using ImageCatalog.Core;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Defines display decisions shared by the validation controls.</summary>
internal static class ValidationPresentation
{
    /// <summary>Interpolates only within the recorded decision policy. A cosine is not a probability.</summary>
    internal static string PortraitBackground(CatalogOccurrenceSummary face)
    {
        const string neutral = "#F0F3F8", red = "#FFABAB", green = "#A6E5B0";
        if (face.PersonId is null) return neutral;
        if (face.IsHumanConfirmed || face.IsHumanAssociation) return "#FFFFFF";
        if (face.AutomaticStatus == AutomaticFaceStatus.NeedsReview) return red;
        if (face.AutomaticStatus is not (AutomaticFaceStatus.Fragile or AutomaticFaceStatus.Solid) ||
            face.AssociationSimilarity is not double score || face.AnchorSimilarity is not double anchor ||
            face.Admission is not double low || face.Reliable is not double high ||
            !Valid(score) || !Valid(anchor) || !Valid(low) || !Valid(high) || high < low) return neutral;
        if (face.AutomaticStatus == AutomaticFaceStatus.Solid) return green;
        if (high == low) return neutral;
        double t = double.Clamp((double.Min(score, anchor) - low) / (high - low), 0, 1);
        // Keep the upper endpoint yellow-green so a fragile link never looks solid.
        double weight = t < .5 ? 2 * t : 2 * t - 1;
        int Channel(int start, int end) => (int)double.Round(start + weight * (end - start));
        return t < .5 ? $"#FF{Channel(171,231):X2}{Channel(171,144):X2}"
            : $"#{Channel(255,209):X2}{Channel(231,230):X2}{Channel(144,160):X2}";
    }

    /// <summary>Rejects missing, non-finite and out-of-domain cosine data.</summary>
    private static bool Valid(double value) => value is >= -1 and <= 1;

    /// <summary>A root relocation has no individual path. Windows also folds UNC path case.</summary>
    internal static bool Affects(string? changed, string? candidate) => changed is null ||
        string.Equals(changed, candidate, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Compares short face edges before interpolation, allowing for rounding and the value of context.</summary>
    internal static bool PreferPortrait(FaceRectangle face, int width, int height, int cropEdge, int size, int portraitEdge)
    {
        double detail = double.Min(face.Width * width, face.Height * height);
        return (cropEdge < size || detail < 16) && int.Min(size, portraitEdge) > 1.25 * detail;
    }

    /// <summary>Combines applicability and association evidence without inventing a confidence score.</summary>
    internal static string Badge(CatalogOccurrenceSummary face)
    {
        List<string> parts = [];
        if (face.UnknownOwner) parts.Add("Personne inconnue");
        if (face.CandidateRejected) parts.Add("Candidature rejetée");
        if (face.CandidateResolved) parts.Add("Déjà associé");
        if (!face.IsCurrent) parts.Add("Historique");
        if (face.VerificationPending) parts.Add("Continuité à vérifier");
        if (face.IsIgnored) parts.Add("Ignoré");
        if (face.HasHumanConflict) parts.Add("Conflit humain");
        if (face.IncompleteCreation && face.IsHumanConfirmed) parts.Add("Création initialement incomplète · validée");
        if (face.IsHumanConfirmed) parts.Add(face.IsCurrent && !face.IsIgnored && !face.VerificationPending && !face.HasHumanConflict
            ? "Validation humaine · ancrage si représentation valide" : "Validation humaine");
        else if (face.IsHumanAssociation) parts.Add("Lien manuel");
        else if (face.AutomaticStatus != AutomaticFaceStatus.None)
            parts.Add(face.AutomaticStatus switch
            {
                AutomaticFaceStatus.Fragile => "Auto fragile",
                AutomaticFaceStatus.Solid => "Lien solide · référence conditionnelle",
                AutomaticFaceStatus.Founder => face.IncompleteCreation ? "Fondateur · comparaison incomplète" : "Fondateur",
                AutomaticFaceStatus.Ambiguous => "Ambiguïté",
                AutomaticFaceStatus.HistoricalAmbiguity => "Ambiguïté historique",
                AutomaticFaceStatus.ReferencesUnavailable => "Références indisponibles",
                _ => "À réexaminer"
            });
        if (face.AutomaticStatus is AutomaticFaceStatus.Solid or AutomaticFaceStatus.Fragile &&
            PortraitBackground(face) == "#F0F3F8") parts.Add("Échelle indisponible");
        return string.Join(" · ", parts);
    }
}
