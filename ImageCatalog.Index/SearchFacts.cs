using System.Globalization;
using System.Text.Json;
using ImageCatalog.Formats.Metadata;

namespace ImageCatalog.Index;

/// <summary>Projects existing sidecar reads without opening files or exposing private analysis payloads.</summary>
internal sealed record SearchFacts(string Embedded, string Fields, bool? Analysis, bool? Edited, bool? Anonymous)
{
    /// <summary>Converts EXIF rational numbers to searchable native units.</summary>
    private static double? Number(string value)
    {
        var parts = value.Split('/');
        if (parts.Length > 2 || !double.TryParse(parts[0], CultureInfo.InvariantCulture, out double result)) return null;
        if (parts.Length == 2)
        {
            if (!double.TryParse(parts[1], CultureInfo.InvariantCulture, out double denominator)) return null;
            result /= denominator;
        }
        return double.IsFinite(result) ? result : null;
    }

    /// <summary>Retains only searchable fields and presence flags from a verified metadata read.</summary>
    internal static SearchFacts Capture(XmpMetadata? metadata, Dictionary<string,string>? header, string? previous)
    {
        Dictionary<string, object?> fields = [];
        var embedded = header?.Where(kv => kv.Key is "Make" or "Model" or "LensModel" or "Iso" or "Aperture" or
            "FocalLength" or "ExposureTime" or "GPSLatitude" or "GPSLongitude" or "GPSLatitudeRef" or "GPSLongitudeRef").ToDictionary()
            ?? JsonSerializer.Deserialize<Dictionary<string,string>>(previous ?? "{}") ?? [];
        foreach (var field in ImageMetadataReader.Consolidate(embedded, metadata?.Fields ?? new Dictionary<string,string>(), new Dictionary<string,string>()))
        {
            string name = field.Key, value = field.Value;
            if (name is "Make" or "Model" or "LensModel" or "Country" or "State" or "City" or "Location")
                fields[name] = value;
            if (name is "Iso" or "Aperture" or "FocalLength" or "ExposureTime" or "GPSLatitude" or "GPSLongitude") fields[name] = Number(value);
        }
        return new(JsonSerializer.Serialize(embedded), JsonSerializer.Serialize(fields), metadata?.AnalysisPresent ?? false,
            metadata == null ? false : metadata.Edited, metadata == null ? false : metadata.Anonymous);
    }
}
