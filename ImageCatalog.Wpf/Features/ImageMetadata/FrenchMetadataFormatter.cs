using System.Globalization;
using ImageCatalog.Formats.Metadata;

namespace ImageCatalog.Wpf.Features.ImageMetadata;

/// <summary>Describes a display field and its optional provenance tooltip.</summary>
public sealed record MetadataLine(string Label, string Value, string? Provenance = null);

/// <summary>Groups nonempty fields for both consultation views.</summary>
public sealed record MetadataGroup(string Title, IReadOnlyList<MetadataLine> Lines);

/// <summary>Formats known photographic metadata using French labels and culture.</summary>
public static class FrenchMetadataFormatter
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly (string Title, (string Key, string Label)[] Fields)[] Groups =
    [
        ("Identification", [("Title", "Titre"), ("Description", "Description"), ("Keywords", "Mots-clés"), ("Caption", "Légende"),
            ("People", "Personnes dans l’image"), ("NamedRegions", "Régions faciales nommées")]),
        ("Prise de vue", [("DateTimeOriginal", "Date de prise de vue"), ("Make", "Fabricant"), ("Model", "Appareil photo"),
            ("LensModel", "Objectif"), ("LensSerialNumber", "Numéro de série de l’objectif"), ("FocalLength", "Distance focale"),
            ("Aperture", "Ouverture"), ("ExposureTime", "Vitesse d’obturation"), ("Iso", "Sensibilité ISO"), ("Sequence", "Séquence")]),
        ("Image", [("Format", "Format"), ("Dimensions", "Dimensions"), ("DeclaredWidth", "Largeur déclarée"),
            ("DeclaredHeight", "Hauteur déclarée"), ("Bytes", "Taille du fichier"), ("Orientation", "Orientation")]),
        ("Localisation", [("GPSLatitude", "Latitude"), ("GPSLongitude", "Longitude"), ("GPSAltitude", "Altitude"),
            ("Location", "Lieu"), ("City", "Ville"), ("State", "Région"), ("Country", "Pays")]),
        ("Autres informations", [("Author", "Auteur"), ("Copyright", "Droits d’auteur"), ("Software", "Logiciel"), ("Rating", "Note"),
            ("MetadataDate", "Modification des métadonnées"), ("ModifyDate", "Date de modification"), ("UsageTerms", "Conditions d’utilisation")])
    ];

    /// <summary>Builds only populated groups, preserving original editorial text.</summary>
    public static IReadOnlyList<MetadataGroup> Format(ConsultedMetadata data)
    {
        var fields = data.Fields.ToDictionary(field => field.Key);
        List<MetadataGroup> groups = [];
        foreach (var (title, definitions) in Groups)
        {
            var lines = definitions.Where(definition => fields.ContainsKey(definition.Key))
                .SelectMany(definition => Lines(definition.Label, fields[definition.Key])).ToArray();
            if (lines.Length > 0) groups.Add(new(title, lines));
        }
        return groups;
    }

    /// <summary>Formats a value and renders provenance and conflicting declarations in its tooltip.</summary>
    private static IEnumerable<MetadataLine> Lines(string label, MetadataField field)
    {
        var source = field.Source switch
        {
            MetadataSource.EmbeddedExif => "EXIF intégré",
            MetadataSource.SidecarXmp => "XMP compagnon",
            _ => "Propriétés techniques du fichier"
        };
        var displayedLabel = field.Language is { } variant ? $"{label} ({variant.Language})" : label;
        yield return new(displayedLabel, Display(field.Key, field.Value),
            field.XmpAlternative is { } alternative ? $"{source} · Valeur XMP différente : {Display(field.Key, alternative)}" : source);
        if (field.Language?.DefaultValue is { } defaultValue &&
            !string.Equals(defaultValue, field.Value, StringComparison.Ordinal))
            yield return new($"{label} (x-default)", defaultValue,
                "XMP compagnon · Variante par défaut mise à jour par ImageCatalog lors d’une analyse");
    }

    /// <summary>Localizes measurements, dates and enumerations without translating metadata text.</summary>
    private static string Display(string key, string value)
    {
        if (key is "DateTimeOriginal" or "MetadataDate" or "ModifyDate")
        {
            if (DateTime.TryParseExact(value, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var exif)) return exif.ToString("dd/MM/yyyy 'à' HH:mm:ss", French);
            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return date.ToString("dd/MM/yyyy 'à' HH:mm:ss", French);
        }
        if (key == "Dimensions" && value.Split('x') is [var width, var height] &&
            long.TryParse(width, out var w) && long.TryParse(height, out var h))
            return $"{w.ToString("N0", French)} × {h.ToString("N0", French)} px";
        if (key is "Keywords" or "Author") return value.Replace("\n", ", ");
        if (key == "Format") return value.ToUpperInvariant();
        if (!ImageMetadataReader.TryNumber(value, out var number)) return value;
        var localized = number.ToString("0.######", French);
        return key switch
        {
            "FocalLength" => $"{localized} mm",
            "Aperture" => $"f/{localized}",
            "ExposureTime" => value.Contains('/') ? $"{value.Trim()} s" : $"{localized} s",
            "Iso" => $"ISO {localized}",
            "Bytes" => FormatSize(number),
            "GPSLatitude" or "GPSLongitude" => $"{localized}°",
            "GPSAltitude" => $"{localized} m",
            "DeclaredWidth" or "DeclaredHeight" => $"{localized} px",
            "Orientation" => OrientationLabel((int)decimal.Clamp(number, 0, 9), localized),
            _ => value
        };
    }

    /// <summary>Formats raw file size with a binary unit.</summary>
    private static string FormatSize(decimal value) => value >= 1048576 ? $"{(value / 1048576).ToString("0.#", French)} Mio" :
        value >= 1024 ? $"{(value / 1024).ToString("0.#", French)} Kio" : $"{value.ToString("N0", French)} octets";

    /// <summary>Translates all standard EXIF orientation codes.</summary>
    private static string OrientationLabel(int code, string fallback) => code switch
    {
        1 => "Normale", 2 => "Miroir horizontal", 3 => "Rotation de 180°", 4 => "Miroir vertical",
        5 => "Transposée", 6 => "Rotation de 90°", 7 => "Transversale", 8 => "Rotation de 270°", _ => fallback
    };
}
