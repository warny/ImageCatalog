using ImageCatalog.Core;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Defines display decisions shared by the validation controls.</summary>
internal static class ValidationPresentation
{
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
        if (!face.IsCurrent) parts.Add("Historique");
        if (face.VerificationPending) parts.Add("Continuité à vérifier");
        if (face.IsIgnored) parts.Add("Ignoré");
        if (face.HasHumanConflict) parts.Add("Conflit humain");
        if (face.IsHumanConfirmed) parts.Add("Validation humaine");
        else if (face.AutomaticStatus != AutomaticFaceStatus.None)
            parts.Add(face.AutomaticStatus switch
            {
                AutomaticFaceStatus.Fragile => "Auto fragile",
                AutomaticFaceStatus.Solid => "Lien solide",
                AutomaticFaceStatus.Founder => "Fondateur",
                AutomaticFaceStatus.Ambiguous or AutomaticFaceStatus.HistoricalAmbiguity => "Ambiguïté",
                _ => "À réexaminer"
            });
        return string.Join(" · ", parts);
    }
}
