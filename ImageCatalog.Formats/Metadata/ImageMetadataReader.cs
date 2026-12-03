using System.Globalization;
using ImageMagick;

namespace ImageCatalog.Formats.Metadata;

/// <summary>Identifies the origin of a displayed value.</summary>
public enum MetadataSource { EmbeddedExif, SidecarXmp, File }

/// <summary>Retains the chosen value and the original conflicting value when present.</summary>
public sealed record MetadataField(string Key, string Value, MetadataSource Source, string? XmpAlternative = null);

/// <summary>Contains read-only consultation results, including recoverable errors.</summary>
public sealed record ConsultedMetadata(IReadOnlyList<MetadataField> Fields, IReadOnlyList<string> Warnings);

/// <summary>Combines independent XMP, EXIF and measured file properties without writing to disk.</summary>
public sealed class ImageMetadataReader
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly (string Directory, ushort Id, string Key)[] ExifFields =
    [
        ("Exif", 0x9003, "DateTimeOriginal"), ("IFD0", 0x010f, "Make"), ("IFD0", 0x0110, "Model"),
        ("Exif", 0xa434, "LensModel"), ("Exif", 0xa435, "LensSerialNumber"), ("Exif", 0x920a, "FocalLength"),
        ("Exif", 0x829d, "Aperture"), ("Exif", 0x829a, "ExposureTime"), ("Exif", 0x8833, "Iso"),
        ("Exif", 0x8827, "Iso"), ("IFD0", 0x0112, "Orientation"), ("GPS", 6, "GPSAltitude"),
        ("GPS", 5, "GPSAltitudeRef"), ("IFD0", 0x0131, "Software"), ("IFD0", 0x8298, "Copyright"),
        ("Exif", 0xa002, "DeclaredWidth"), ("Exif", 0xa003, "DeclaredHeight")
    ];

    /// <summary>Reads technical headers and the selected XMP independently, retaining either on failure.</summary>
    public async Task<ConsultedMetadata> ReadAsync(string path, XmpCompanion companion, CancellationToken token)
    {
        var embedded = new Dictionary<string, string>(StringComparer.Ordinal);
        var measured = new Dictionary<string, string>(StringComparer.Ordinal);
        var warnings = new List<string>();
        IReadOnlyDictionary<string, string> xmp = new Dictionary<string, string>();
        try
        {
            using var stream = File.OpenRead(path);
            ReadImage(stream, Path.GetExtension(path), embedded, measured, warnings);
        }
        catch (Exception ex) when (IsReadError(ex)) { warnings.Add($"Image ou EXIF illisibles. {ex.Message}"); }
        token.ThrowIfCancellationRequested();
        if (companion.Selected is { } selected)
        {
            try
            {
                var result = await new XmpSidecarReader().ReadAsync(selected, Path.GetFileName(path), token).ConfigureAwait(false);
                xmp = result.Fields;
                warnings.AddRange(result.Warnings);
            }
            catch (Exception ex) when (IsReadError(ex) || ex is System.Xml.XmlException)
            {
                warnings.Add($"XMP illisible. {ex.Message}");
            }
        }
        return new(Consolidate(embedded, xmp, measured), warnings);
    }

    /// <summary>Reads only headers and EXIF tags, never the full decoded raster.</summary>
    private static void ReadImage(Stream stream, string extension, Dictionary<string, string> embedded,
        Dictionary<string, string> measured, List<string> warnings)
    {
        measured["Bytes"] = stream.Length.ToString(Invariant);
        try
        {
            var tags = extension.ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => JpegExifReader.Read(stream),
                ".png" => PhotoOrientation.ReadPng(stream),
                _ => []
            };
            AddExif(tags, embedded);
        }
        catch (Exception ex) when (IsReadError(ex)) { warnings.Add($"EXIF illisibles. {ex.Message}"); }
        stream.Position = 0;
        using var image = new MagickImage();
        image.Ping(stream, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
        measured["Format"] = image.Format.ToString();
        measured["Dimensions"] = $"{image.Width}x{image.Height}";
        if (embedded.Count == 0 && image.GetExifProfile() is { } profile)
        {
            ReadOnlySpan<byte> tiff = profile.ToByteArray();
            if (tiff.StartsWith("Exif\0\0"u8)) tiff = tiff[6..];
            List<JpegExifTag> tags = [];
            JpegExifReader.ParseExif(tiff, tags);
            AddExif(tags, embedded);
        }
    }

    /// <summary>Projects existing EXIF parser results into the consultation field model.</summary>
    private static void AddExif(IReadOnlyList<JpegExifTag> tags, Dictionary<string, string> fields)
    {
        var lookup = tags.ToLookup(tag => (tag.Directory, tag.TagId), tag => tag.Value);
        foreach (var (directory, id, key) in ExifFields)
        {
            var values = lookup[(directory, id)].FirstOrDefault();
            var value = values is object[] array ? string.Join("\n", array.Select(Raw)) : Raw(values);
            if (!string.IsNullOrWhiteSpace(value)) fields.TryAdd(key, value);
        }

        if (lookup[("IFD0", 0x010e)].FirstOrDefault() is string description)
        {
            var sequence = new string([.. description.Split(':')[0].Where(char.IsAsciiDigit)]);
            if (sequence.Length > 0) fields["Sequence"] = sequence;
        }

        AddCoordinate(1, 2, "GPSLatitude");
        AddCoordinate(3, 4, "GPSLongitude");

        /// <summary>Converts a standard degree/minute/second coordinate to signed decimal degrees.</summary>
        void AddCoordinate(ushort referenceTag, ushort coordinateTag, string key)
        {
            if (lookup[("GPS", coordinateTag)].FirstOrDefault() is not object[] { Length: 3 } parts ||
                !TryNumber(Raw(parts[0]), out var degrees) || !TryNumber(Raw(parts[1]), out var minutes) ||
                !TryNumber(Raw(parts[2]), out var seconds) ||
                lookup[("GPS", referenceTag)].FirstOrDefault() is not string { Length: > 0 } reference) return;
            var coordinate = (degrees + minutes / 60 + seconds / 3600) * (reference[0] is 'S' or 'W' ? -1 : 1);
            fields[key] = coordinate.ToString(Invariant);
        }
    }

    /// <summary>Formats the scalar EXIF value without losing a rational denominator.</summary>
    private static string Raw(object? value) => value switch
    {
        ExifRational { Denominator: not 0 } ratio => $"{ratio.Numerator}/{ratio.Denominator}",
        ExifRational => "",
        _ => Convert.ToString(value, Invariant)?.Trim() ?? ""
    };

    /// <summary>Consolidates technical precedence and keeps conflicting sidecar values with their provenance.</summary>
    public static IReadOnlyList<MetadataField> Consolidate(IReadOnlyDictionary<string, string> embedded,
        IReadOnlyDictionary<string, string> sidecar, IReadOnlyDictionary<string, string> measured)
    {
        var result = new List<MetadataField>();
        foreach (var key in measured.Keys.Concat(embedded.Keys).Concat(sidecar.Keys).Distinct())
        {
            var file = NonEmpty(measured.GetValueOrDefault(key));
            var exif = NonEmpty(embedded.GetValueOrDefault(key));
            var xmp = NonEmpty(sidecar.GetValueOrDefault(key));
            bool editorial = key is "Title" or "Description" or "Keywords";
            var preferred = file ?? (editorial ? xmp ?? exif : exif ?? xmp);
            if (preferred is null) continue;
            var source = file is not null ? MetadataSource.File :
                exif is not null && (!editorial || xmp is null) ? MetadataSource.EmbeddedExif : MetadataSource.SidecarXmp;
            if (key == "Keywords")
                preferred = string.Join("\n", preferred.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase));
            var conflict = source != MetadataSource.SidecarXmp && xmp is not null && !Equivalent(key, preferred, xmp) ? xmp : null;
            result.Add(new(key, preferred, source, conflict));
        }
        return result;
    }

    /// <summary>Parses rationals, decimal values and conventional photographic units using invariant rules.</summary>
    public static bool TryNumber(string value, out decimal number)
    {
        static string Strip(string input) => input.Trim().TrimStart('f', 'F').TrimStart('/').Trim()
            .Replace("ISO ", "", StringComparison.OrdinalIgnoreCase).TrimEnd('m', 's', ' ').Replace(',', '.');
        string[] fields = Strip(value).Split('/');
        if (fields.Length == 1) return decimal.TryParse(fields[0], NumberStyles.Float, Invariant, out number);
        number = 0;
        if (fields.Length != 2 || !decimal.TryParse(fields[0], NumberStyles.Float, Invariant, out var numerator) ||
            !decimal.TryParse(fields[1], NumberStyles.Float, Invariant, out var denominator) || denominator == 0) return false;
        try { number = numerator / denominator; return true; }
        catch (OverflowException) { return false; }
    }

    /// <summary>Compares known numeric fields independent of formatting and treats other values as text.</summary>
    private static bool Equivalent(string key, string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase) ||
        ((key is "FocalLength" or "Aperture" or "ExposureTime" or "Iso" or "Orientation" or "GPSAltitude"
            or "GPSLatitude" or "GPSLongitude" or "DeclaredWidth" or "DeclaredHeight") &&
            TryNumber(left, out var a) && TryNumber(right, out var b) && a == b);

    /// <summary>Filters values that carry no usable information.</summary>
    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Classifies file, access and image codec failures expected from external data.</summary>
    private static bool IsReadError(Exception error) => error is IOException or UnauthorizedAccessException or
        System.Security.SecurityException or InvalidDataException or MagickException;
}
