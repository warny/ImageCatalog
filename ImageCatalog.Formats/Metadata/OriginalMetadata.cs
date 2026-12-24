using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using static ImageCatalog.Formats.Metadata.XmpMerge;

namespace ImageCatalog.Formats.Metadata;

/// <summary>Controls independent non-destructive recovery and opt-in instrument corrections.</summary>
public enum RestoreMode { Preserve, Complete, RepairTechnical, Reconstruct }

/// <summary>Captures one bounded original header and reusable, typed RDF candidates.</summary>
internal sealed partial class OriginalMetadata
{
    internal readonly Dictionary<XName, (XElement Value, string Origin)> Fields = [];
    private static readonly XName Recovery = XNamespace.Get("https://warny.github.io/ImageCatalog/ns/analysis/1.0/") + "Recovered";
    private readonly Dictionary<string, int> origins = [];

    /// <summary>Keys a recovered value by property and spelling without duplicating sensitive literals.</summary>
    private static string Key(XName name, string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name + "\n" + TermKey(value))));

    /// <summary>Records all observed providers of a literal, even if another provider wins the merge.</summary>
    private void Register(XName name, IEnumerable<string> values, int source)
    {
        foreach (var value in values)
        {
            var key = Key(name, value);
            origins[key] = origins.GetValueOrDefault(key) | source;
        }
    }

    /// <summary>Reads the optional recovery ledger separately from model output and external values.</summary>
    internal static Dictionary<string, int> Recovered(IReadOnlyList<XElement> nodes)
    {
        if (Find(nodes, Recovery) is not { } entry) return [];
        if (entry is XElement { HasElements: false } element &&
            JsonSerializer.Deserialize<Dictionary<string, int>>(element.Value) is { } map &&
            map.All(pair => pair.Key.Length == 64 && pair.Value is > 0 and <= 7)) return map;
        throw new InvalidDataException("Provenance de récupération invalide.");
    }

    /// <summary>Requires at least one authorized origin for recovered or embedded values.</summary>
    internal bool Allowed(XName name, string value, Dictionary<string, int> recovered, EnrichmentOptions options, bool embedded)
    {
        var key = Key(name, value);
        if (!embedded && !recovered.ContainsKey(key)) return true;
        int available = origins.GetValueOrDefault(key) | recovered.GetValueOrDefault(key);
        return (available & ((options.Exif ? 1 : 0) | (options.Iptc ? 2 : 0) | (options.Embedded ? 4 : 0))) != 0;
    }

    internal readonly List<string> Warnings = [];
    private static readonly HashSet<XName> Repairable = [Tiff + "Make", Tiff + "Model", Aux + "Lens",
        Exif + "ExposureTime", Exif + "FNumber", Exif + "FocalLength", Exif + "ISOSpeedRatings",
        Exif + "PixelXDimension", Exif + "PixelYDimension", Tiff + "ImageWidth", Tiff + "ImageLength"];

    private static readonly string[] GpsKeys = ["GPSLatitude", "GPSLongitude", "GPSAltitude", "GPSLatitudeRef", "GPSLongitudeRef", "GPSAltitudeRef"];

    /// <summary>Requires agreement on shared components before filling gaps from a single location.</summary>
    /// <returns>The conflicting component, or null when the positions are compatible.</returns>
    private string? FindGpsConflict(IReadOnlyList<XElement> nodes)
    {
        Dictionary<string, string> current = [], candidate = [];
        foreach (var key in GpsKeys)
        {
            if (Find(nodes, Exif + key) is { } field)
            {
                if (Values(field) is not [var value]) return key;
                current[key] = value;
            }
            if (Fields.TryGetValue(Exif + key, out var item)) candidate[key] = item.Value.Value;
        }
        if (candidate.Count == 0) return null;
        var right = GpsMetadata.Normalize(candidate);
        return FindIncompletePosition(candidate, right) ?? (current.Count == 0 ? null : ComparePositions(current, candidate, right));
    }

    /// <summary>Rejects an original position with a missing axis or an altitude without reference.</summary>
    private static string? FindIncompletePosition(Dictionary<string, string> candidate, IReadOnlyDictionary<string, string> normalized)
    {
        bool latitude = candidate.ContainsKey("GPSLatitude"), longitude = candidate.ContainsKey("GPSLongitude");
        if (latitude != longitude) return "position horizontale";
        if (latitude && (!normalized.ContainsKey("GPSLatitude") || !normalized.ContainsKey("GPSLongitude"))) return "position horizontale";
        bool altitude = candidate.ContainsKey("GPSAltitude"), reference = candidate.ContainsKey("GPSAltitudeRef");
        return altitude != reference || altitude && !normalized.ContainsKey("GPSAltitude") ? "altitude ou référence" : null;
    }

    /// <summary>Compares the shared components and requires a common axis with an existing horizontal position.</summary>
    private static string? ComparePositions(Dictionary<string, string> current, Dictionary<string, string> candidate,
        IReadOnlyDictionary<string, string> right)
    {
        var left = GpsMetadata.Normalize(current);
        bool shared = false;
        foreach (var key in GpsKeys.Take(3))
        {
            if (!current.ContainsKey(key))
            {
                if (current.ContainsKey(key + "Ref")) return key;
                continue;
            }
            if (!left.TryGetValue(key, out var a)) return key;
            if (!right.TryGetValue(key, out var b)) continue;
            if (!decimal.TryParse(a, CultureInfo.InvariantCulture, out var x) ||
                !decimal.TryParse(b, CultureInfo.InvariantCulture, out var y) ||
                decimal.Abs(x - y) > (key == "GPSAltitude" ? 0.01m : 0.000001m)) return key;
            if (GpsMetadata.IsAxis(key)) shared = true;
        }
        bool horizontal = current.ContainsKey("GPSLatitude") || current.ContainsKey("GPSLongitude");
        bool compatible = horizontal ? shared : candidate.ContainsKey("GPSLatitude") || current.ContainsKey("GPSAltitude");
        return compatible ? null : "position horizontale sans axe commun";
    }

    /// <summary>Applies scoped restoration with conservative conflict handling and paired GPS ownership.</summary>
    internal bool Merge(IReadOnlyList<XElement> nodes, XElement target, RestoreMode mode, List<string> log,
        bool analysis = false, IReadOnlySet<string>? selected = null, bool mergeTerms = false,
        bool protectTitle = false, bool protectDescription = false)
    {
        if (mode == RestoreMode.Preserve) return false;
        var writer = new XmpMerge(nodes, target, log);
        log.AddRange(Warnings);
        var recovered = Recovered(nodes);
        bool ledgerChanged = false;
        var conflict = FindGpsConflict(nodes);
        if (conflict != null) log.Add($"Conflit GPS ({conflict}), coordonnées conservées.");
        else if (Find(nodes, Exif + "GPSAltitude") != null && Find(nodes, Exif + "GPSLongitude") == null &&
            Find(nodes, Exif + "GPSLatitude") == null && Fields.ContainsKey(Exif + "GPSLatitude"))
            log.Add("Position originale indépendante de l’altitude existante.");
        bool hasHumanProjection = nodes.Any(n => n.Elements().Any(e => e.Name.LocalName is
            "Regions" or "PersonInImage" or "PersonInImageWDetails" or "Publication" or "Detection"));
        foreach (var (name, field) in Fields)
        {
            if (protectTitle && name == Dc + "title" || protectDescription && name == Dc + "description") continue;
            if (hasHumanProjection && name.LocalName is "Regions" or "PersonInImage" or "PersonInImageWDetails")
            {
                log.Add($"Conservé groupe humain {name}");
                continue;
            }
            if (selected is { Count: > 0 } && !selected.Contains(name.ToString()) ||
                mode == RestoreMode.RepairTechnical && !Repairable.Contains(name)) continue;
            // A normal replay respects a removed bag. Explicit reconstruction can reimport original terms.
            if (analysis && name == Dc + "subject" && mode != RestoreMode.Reconstruct) continue;
            if (IsGps(name) && ExcludeGps(name, conflict != null, selected) is { } reason)
            {
                log.Add($"{reason} {name}");
                continue;
            }
            ledgerChanged |= Restore(nodes, writer, name, field, SelectAction(name, mode, mergeTerms), recovered, log);
        }
        if (selected != null)
            foreach (var missing in selected.Where(key => !Fields.Keys.Any(name => name.ToString() == key)))
                log.Add($"Non récupérable {missing}");
        if (ledgerChanged)
            writer.Apply(new XElement(Recovery, JsonSerializer.Serialize(recovered)), MergeAction.Replace);
        return writer.Changed;
    }

    /// <summary>Recognizes the EXIF position group.</summary>
    private static bool IsGps(XName name) => name.Namespace == Exif && name.LocalName.StartsWith("GPS", StringComparison.Ordinal);

    /// <summary>Explains why a position field cannot be restored. A group is restored completely or not at all.</summary>
    private string? ExcludeGps(XName name, bool conflict, IReadOnlySet<string>? selected)
    {
        if (name.LocalName is not ("GPSLatitude" or "GPSLongitude" or "GPSAltitude" or "GPSAltitudeRef")) return "GPS annexe non importé";
        bool partial = selected is { Count: > 0 } && Fields.Keys.Any(key => IsGps(key) && !selected.Contains(key.ToString()));
        return conflict || partial ? "Conservé groupe GPS" : null;
    }

    /// <summary>Replaces only repairable instrument values. Other fields are merged or completed.</summary>
    private static MergeAction SelectAction(XName name, RestoreMode mode, bool mergeTerms)
    {
        if (mode == RestoreMode.RepairTechnical) return MergeAction.Replace;
        bool merge = name == Dc + "subject" && (mode == RestoreMode.Reconstruct || mergeTerms && mode == RestoreMode.Complete);
        return merge ? MergeAction.Merge : MergeAction.SetIfMissing;
    }

    /// <summary>Applies one field and records the origin of the values that it introduced.</summary>
    /// <returns>True when the recovery ledger changed.</returns>
    private bool Restore(IReadOnlyList<XElement> nodes, XmpMerge writer, XName name, (XElement Value, string Origin) field,
        MergeAction action, Dictionary<string, int> recovered, List<string> log)
    {
        var prior = Find(nodes, name);
        if (prior != null && !Values(prior).SequenceEqual(Values(field.Value)))
            log.Add($"Divergence {name} ({field.Origin})");
        var priorKeys = action == MergeAction.SetIfMissing && prior != null ? null : Values(prior).Select(TermKey).ToHashSet();
        writer.Apply(field.Value, action);
        if (priorKeys == null || name.LocalName is not ("title" or "description" or "subject" or "DateTimeOriginal" or
            "Make" or "Model" or "Lens" or "FocalLength" or "City" or "Country" or "State" or "Location" or "Headline")) return false;
        bool changed = false;
        foreach (var value in Values(field.Value).Where(value => !priorKeys.Contains(TermKey(value))))
        {
            var key = Key(name, value);
            if (!origins.TryGetValue(key, out var mask) || recovered.GetValueOrDefault(key) == mask) continue;
            recovered[key] = mask;
            changed = true;
        }
        return changed;
    }
}
