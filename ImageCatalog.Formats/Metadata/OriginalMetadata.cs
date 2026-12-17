using ImageMagick;
using System.Globalization;
using System.Xml.Linq;
using static ImageCatalog.Formats.Metadata.XmpMerge;

namespace ImageCatalog.Formats.Metadata;

/// <summary>Controls independent non-destructive recovery and opt-in instrument corrections.</summary>
public enum RestoreMode { Preserve, Complete, RepairTechnical, Reconstruct }

/// <summary>Captures one bounded original header and reusable, typed RDF candidates.</summary>
internal sealed class OriginalMetadata
{
    internal readonly Dictionary<XName, (XElement Value, string Origin)> Fields = [];
    internal readonly List<string> Warnings = [];
    private static readonly HashSet<XName> Repairable = [Tiff + "Make", Tiff + "Model", Aux + "Lens",
        Exif + "ExposureTime", Exif + "FNumber", Exif + "FocalLength", Exif + "ISOSpeedRatings",
        Exif + "PixelXDimension", Exif + "PixelYDimension", Tiff + "ImageWidth", Tiff + "ImageLength"];

    /// <summary>Reads profiles without requesting pixel decoding.</summary>
    internal static OriginalMetadata Read(string path)
    {
        using var stream = File.OpenRead(path);
        return Read(stream, Path.GetExtension(path).ToLowerInvariant());
    }

    /// <summary>Uses the shared TIFF parser, Magick profile readers and hardened XMP parser.</summary>
    private static OriginalMetadata Read(Stream stream, string extension)
    {
        var result = new OriginalMetadata();
        using var image = new MagickImage();
        image.Ping(stream, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
        stream.Position = 0;
        var tags = extension switch
        {
            ".jpg" or ".jpeg" => JpegExifReader.Read(stream),
            ".png" => PhotoOrientation.ReadPng(stream),
            _ => []
        };
        result.FromExif(tags, image.Width, image.Height);
        if (image.GetXmpProfile()?.ToByteArray() is { Length: > 0 } packet)
        {
            try
            {
                var document = XmpSidecarWriter.Parse(packet, "XMP embarqué");
                foreach (var node in document.Descendants(Rdf + "RDF").Elements(Rdf + "Description")
                    .Where(e => (string?)e.Attribute(Rdf + "about") is null or "" &&
                        e.Attribute(Rdf + "nodeID") == null && e.Attribute(Rdf + "ID") == null))
                {
                    foreach (var field in node.Elements().Concat(node.Attributes()
                        .Where(a => !a.IsNamespaceDeclaration && a.Name.Namespace != Rdf)
                        .Select(a => new XElement(a.Name, a.Value))))
                    {
                        if (field.Name.Namespace == XNamespace.None || field.Name.Namespace == Rdf ||
                            field.Name.NamespaceName.StartsWith("https://warny.github.io/ImageCatalog/", StringComparison.Ordinal) ||
                            field.DescendantsAndSelf().Any(e => e.Attribute(Rdf + "nodeID") != null))
                        {
                            result.Warnings.Add($"Non transféré {field.Name}");
                            continue;
                        }
                        if (field.Name.Namespace == Exif && field.Name.LocalName.StartsWith("GPS", StringComparison.Ordinal) &&
                            result.Fields.Any(pair => pair.Value.Origin == "EXIF" && pair.Key.LocalName.StartsWith("GPS", StringComparison.Ordinal)))
                            continue;
                        if (!Repairable.Contains(field.Name) && !field.Name.LocalName.StartsWith("GPS", StringComparison.Ordinal) &&
                            field.Name != Exif + "DateTimeOriginal" && field.Name != Exif + "DateTimeDigitized" &&
                            field.Name != Tiff + "Orientation")
                            result.Fields[field.Name] = (new XElement(field), "XMP");
                        else result.Fields.TryAdd(field.Name, (new XElement(field), "XMP"));
                    }
                }
            }
            catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException)
            { result.Warnings.Add("XMP embarqué non récupérable : " + ex.Message); }
        }
        if (image.GetIptcProfile() is { } profile)
        {
            foreach (var group in profile.Values.Where(v => !string.IsNullOrWhiteSpace(v.Value)).GroupBy(v => v.Tag))
            {
                var values = group.Select(v => v.Value).ToArray();
                var field = group.Key switch
                {
                    IptcTag.Title => Array(Dc + "title", "Alt", values.Take(1), "x-default"),
                    IptcTag.Caption => Array(Dc + "description", "Alt", values.Take(1), "x-default"),
                    IptcTag.Keyword => Array(Dc + "subject", "Bag", values),
                    IptcTag.Byline => Array(Dc + "creator", "Seq", values),
                    IptcTag.CopyrightNotice => Array(Dc + "rights", "Alt", values.Take(1), "x-default"),
                    IptcTag.City or IptcTag.Country or IptcTag.Source or IptcTag.Credit or IptcTag.Headline =>
                        new XElement(Ps + group.Key.ToString(), values[0]),
                    IptcTag.ProvinceState => new XElement(Ps + "State", values[0]),
                    IptcTag.SpecialInstructions => new XElement(Ps + "Instructions", values[0]),
                    _ => null
                };
                if (field == null) continue;
                if (group.Key == IptcTag.Keyword && result.Fields.TryGetValue(field.Name, out var existing))
                    field = Array(field.Name, "Bag", Values(existing.Value).Concat(values).Distinct(StringComparer.OrdinalIgnoreCase));
                else if (result.Fields.ContainsKey(field.Name)) continue;
                result.Fields[field.Name] = (field, "IPTC");
            }
        }
        return result;
    }

    /// <summary>Preserves rational precision and camera time, and converts normalized GPS to XMP degrees and minutes.</summary>
    private void FromExif(IReadOnlyList<JpegExifTag> tags, uint width, uint height)
    {
        var values = new Dictionary<string, string>();
        ImageMetadataReader.AddExif(tags, values);
        var gps = GpsMetadata.Normalize(values);
        /// <summary>Adds a typed camera property.</summary>
        void Add(XName name, object value) => Fields[name] = (new XElement(name, value), "EXIF");
        Add(Tiff + "ImageWidth", width);
        Add(Tiff + "ImageLength", height);
        Add(Exif + "PixelXDimension", width);
        Add(Exif + "PixelYDimension", height);
        foreach (var key in new[] { "Make", "Model", "Orientation", "Software" })
            if (values.TryGetValue(key, out var value)) Add(Tiff + key, value);
        foreach (var key in new[] { "FocalLength", "ExposureTime", "Aperture", "LensModel" })
            if (values.TryGetValue(key, out var value))
                Add(key == "LensModel" ? Aux + "Lens" : Exif + (key == "Aperture" ? "FNumber" : key), value);
        if (values.TryGetValue("Iso", out var iso))
            Fields[Exif + "ISOSpeedRatings"] = (Array(Exif + "ISOSpeedRatings", "Seq", iso.Split('\n')), "EXIF");
        if (values.TryGetValue("Copyright", out var rights))
            Fields[Dc + "rights"] = (Array(Dc + "rights", "Alt", [rights], "x-default"), "EXIF");
        foreach (var tag in tags)
        {
            var name = (tag.Directory, tag.TagId) switch
            {
                ("Exif", 0x9003) => Exif + "DateTimeOriginal", ("Exif", 0x9004) => Exif + "DateTimeDigitized",
                ("IFD0", 0x0132) => Xmp + "ModifyDate", ("Exif", 0x9204) => Exif + "ExposureBiasValue",
                ("Exif", 0x8822) => Exif + "ExposureProgram", ("Exif", 0x9207) => Exif + "MeteringMode",
                ("Exif", 0xa402) => Exif + "ExposureMode", ("Exif", 0xa403) => Exif + "WhiteBalance",
                ("IFD0", 0x011a) => Tiff + "XResolution", ("IFD0", 0x011b) => Tiff + "YResolution",
                ("IFD0", 0x0128) => Tiff + "ResolutionUnit", _ => null
            };
            if (tag.Directory == "IFD0" && tag.Value is string { Length: > 0 } literal)
            {
                if (tag.TagId == 0x013b) Fields[Dc + "creator"] = (Array(Dc + "creator", "Seq", [literal]), "EXIF");
                if (tag.TagId == 0x010e) Fields[Dc + "description"] = (Array(Dc + "description", "Alt", [literal], "x-default"), "EXIF");
            }
            if (name == null) continue;
            if (tag.Value is string text && DateTime.TryParseExact(text, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
            {
                int index = tag.TagId == 0x9003 ? 1 : tag.TagId == 0x9004 ? 2 : 0;
                var fraction = tags.FirstOrDefault(t => t.TagId == 0x9290 + index)?.Value as string;
                var zone = tags.FirstOrDefault(t => t.TagId == 0x9010 + index)?.Value as string;
                Add(name, date.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) +
                    (fraction is { Length: > 0 and <= 9 } && fraction.All(char.IsAsciiDigit) ? "." + fraction : "") +
                    (zone != null && System.Text.RegularExpressions.Regex.IsMatch(zone, @"^[+-](0\d|1[0-4]):[0-5]\d$") ? zone : ""));
            }
            else if (tag.Value is ushort or uint or ExifRational { Denominator: not 0 }) Add(name, tag.Value.ToString()!);
        }
        foreach (var axis in new[] { "GPSLatitude", "GPSLongitude" })
        {
            if (!decimal.TryParse(gps.GetValueOrDefault(axis), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) continue;
            var degrees = decimal.Truncate(decimal.Abs(value));
            var minutes = (decimal.Abs(value) - degrees) * 60;
            var direction = axis == "GPSLatitude" ? value < 0 ? "S" : "N" : value < 0 ? "W" : "E";
            Add(Exif + axis, FormattableString.Invariant($"{degrees},{minutes:0.########}{direction}"));
        }
        if (values.TryGetValue("GPSAltitude", out var altitude) && gps.ContainsKey("GPSAltitude"))
        {
            Add(Exif + "GPSAltitude", altitude);
            Add(Exif + "GPSAltitudeRef", values.GetValueOrDefault("GPSAltitudeRef", "0"));
        }
    }

    /// <summary>Applies scoped restoration with conservative conflict handling and paired GPS ownership.</summary>
    internal void Merge(IReadOnlyList<XElement> nodes, XElement target, RestoreMode mode, List<string> log,
        bool analysis = false, IReadOnlySet<string>? selected = null)
    {
        if (mode == RestoreMode.Preserve) return;
        var writer = new XmpMerge(nodes, target, log);
        log.AddRange(Warnings);
        bool hasGps = nodes.Any(n => n.Elements().Select(e => e.Name).Concat(n.Attributes().Select(a => a.Name))
            .Any(name => name.Namespace == Exif && name.LocalName.StartsWith("GPS", StringComparison.Ordinal)));
        bool hasHumanProjection = nodes.Any(n => n.Elements().Any(e => e.Name.LocalName is
            "Regions" or "PersonInImage" or "PersonInImageWDetails" or "Publication" or "Detection"));
        foreach (var (name, field) in Fields)
        {
            if (hasHumanProjection && name.LocalName is "Regions" or "PersonInImage" or "PersonInImageWDetails")
            { log.Add($"Conservé groupe humain {name}"); continue; }
            if (selected is { Count: > 0 } && !selected.Contains(name.ToString())) continue;
            bool technical = Repairable.Contains(name);
            if (mode == RestoreMode.RepairTechnical && !technical) continue;
            if (analysis && (name == Dc + "title" || name == Dc + "description" || name == Dc + "subject" ||
                name.LocalName is "Regions" or "PersonInImage" or "PersonInImageWDetails")) continue;
            if (name.Namespace == Exif && name.LocalName.StartsWith("GPS", StringComparison.Ordinal) &&
                (hasGps || selected is { Count: > 0 } && Fields.Keys.Any(k => k.Namespace == Exif &&
                    k.LocalName.StartsWith("GPS", StringComparison.Ordinal) && !selected.Contains(k.ToString()))))
            { log.Add($"Conservé groupe GPS {name}"); continue; }
            var action = mode == RestoreMode.RepairTechnical && technical ? MergeAction.Replace :
                name == Dc + "subject" && mode == RestoreMode.Reconstruct ? MergeAction.Merge : MergeAction.SetIfMissing;
            if (Find(nodes, name) is { } current && !Values(current).SequenceEqual(Values(field.Value)))
                log.Add($"Divergence {name} ({field.Origin})");
            writer.Apply(field.Value, action);
        }
        if (selected != null)
            foreach (var missing in selected.Where(key => !Fields.Keys.Any(name => name.ToString() == key)))
                log.Add($"Non récupérable {missing}");
    }
}
