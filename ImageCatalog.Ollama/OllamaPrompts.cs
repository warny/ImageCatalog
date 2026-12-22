namespace ImageCatalog.Ollama;

/// <summary>Editable introductions preceding the fixed response and identity contracts.</summary>
public sealed record OllamaPrompts
{
    public const string SceneRules = """
        Décris la scène visible : sujets, actions, décor et détails distinctifs. Le contexte sert uniquement à préciser ce qui est visible, par exemple un lieu ou une activité corroborés. Ne le récite pas.
        Exclus du titre, de la description, des mots-clés et de la synthèse la date et l’heure de prise de vue, la marque et le modèle de l’appareil, l’objectif, les réglages EXIF, les noms de fichiers et les chemins.
        """;

    public const string Caption = SceneRules + "\nRédige en français une légende naturelle. Exploite le contexte établi par l’utilisateur. Les indices documentaires peuvent être incertains.";
    public const string Summary = SceneRules + "\nRéponds en français. Produis uniquement des observations. N’invente ni lieu, ni date, ni identité. ";

    public string Analysis { get; init; } = Caption;
    public string Synthesis { get; init; } = Summary;
    public string Revision { get; init; } = Caption;

    /// <summary>Rejects missing introductions before sending requests.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Analysis) || string.IsNullOrWhiteSpace(Synthesis) || string.IsNullOrWhiteSpace(Revision))
            throw new ArgumentException("Chaque prompt doit contenir une consigne. Utilisez Réinitialiser pour restaurer sa valeur.");
    }
}
