using System.Globalization;

namespace ImageCatalog.Formats.Metadata;

/// <summary>Validates source-local GPS components before any EXIF/XMP consolidation.</summary>
internal static class GpsMetadata
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly string[] Keys = ["GPSLatitude", "GPSLatitudeRef", "GPSLongitude", "GPSLongitudeRef",
        "GPSAltitude", "GPSAltitudeRef"];

    /// <summary>Converts coordinates and altitude to signed scalars and removes unpaired references.</summary>
    public static IReadOnlyDictionary<string, string> Normalize(IReadOnlyDictionary<string, string> source)
    {
        if (!Keys.Any(source.ContainsKey)) return source;
        var fields = new Dictionary<string, string>(source);
        foreach (var key in Keys) fields.Remove(key);
        AddCoordinate("GPSLatitude", 90, 'N', 'S');
        AddCoordinate("GPSLongitude", 180, 'E', 'W');
        string? altitudeRef = Reference(source.GetValueOrDefault("GPSAltitudeRef"));
        if (TryScalar(source.GetValueOrDefault("GPSAltitude"), out var altitude) &&
            (altitudeRef is null or "1" || altitudeRef == "0" && altitude >= 0))
            fields["GPSAltitude"] = (altitudeRef == "1" ? -decimal.Abs(altitude) : altitude).ToString(Invariant);
        return fields;

        /// <summary>Copies a validated axis while interpreting only its own source's hemisphere.</summary>
        void AddCoordinate(string key, int limit, char positive, char negative)
        {
            if (TryCoordinate(source.GetValueOrDefault(key), Reference(source.GetValueOrDefault(key + "Ref")),
                limit, positive, negative, out var value)) fields[key] = value.ToString(Invariant);
        }
    }

    /// <summary>Recognizes coordinate fields without treating altitude as a component of the position pair.</summary>
    public static bool IsAxis(string key) => key is "GPSLatitude" or "GPSLongitude";

    /// <summary>Parses an axis in decimal or conventional comma-separated XMP degrees, minutes and seconds.</summary>
    private static bool TryCoordinate(string? value, string? reference, int limit, char positive, char negative, out decimal coordinate)
    {
        coordinate = 0;
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return false;
        if (char.IsAsciiLetter(text[^1]))
        {
            string suffix = char.ToUpperInvariant(text[^1]).ToString();
            if (reference is not null && reference != suffix) return false;
            reference = suffix;
            text = text[..^1];
        }
        if (reference is not null && reference != positive.ToString() && reference != negative.ToString()) return false;
        var parts = text.Split(',');
        if (parts.Length is < 1 or > 3 || !TryScalar(parts[0], out var degrees) || degrees < -limit || degrees > limit)
            return false;
        if (parts.Length > 1 && (reference is null || degrees < 0)) return false;
        if (reference == positive.ToString() && degrees < 0) return false;
        var magnitude = decimal.Abs(degrees);
        for (int i = 1; i < parts.Length; i++)
        {
            if (!TryScalar(parts[i], out var component) || component is < 0 or >= 60) return false;
            magnitude += component / (i == 1 ? 60 : 3600);
        }
        if (magnitude > limit) return false;
        coordinate = degrees < 0 || reference == negative.ToString() ? -magnitude : magnitude;
        return true;
    }

    /// <summary>Reads a strict invariant decimal or rational with a positive denominator.</summary>
    private static bool TryScalar(string? value, out decimal number)
    {
        number = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var parts = value.Split('/');
        if (parts.Length == 1)
            return decimal.TryParse(parts[0], NumberStyles.Float, Invariant, out number);
        if (parts.Length != 2 || !decimal.TryParse(parts[0], NumberStyles.Float, Invariant, out var numerator) ||
            !decimal.TryParse(parts[1], NumberStyles.Float, Invariant, out var denominator) || denominator <= 0) return false;
        try { number = numerator / denominator; return true; }
        catch (OverflowException) { return false; }
    }

    /// <summary>Normalizes an optional reference without inferring any value when it is absent.</summary>
    private static string? Reference(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();
}
