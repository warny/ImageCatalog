using ImageMagick;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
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

    /// <summary>Reads profiles without requesting pixel decoding.</summary>
    internal static OriginalMetadata Read(string path)
    {
        using var file = File.OpenRead(path);
        using var stream = new HeaderStream(file);
        return Read(stream, Path.GetExtension(path).ToLowerInvariant());
    }

    /// <summary>Measures logical header traffic without buffering or owning the original.</summary>
    private sealed class HeaderStream(Stream inner) : Stream
    {
        private readonly long started = System.Diagnostics.Stopwatch.GetTimestamp();
        private long bytes, calls, seeks;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => inner.CanSeek;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => Seek(value, SeekOrigin.Begin); }

        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        /// <inheritdoc />
        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            bytes += read;
            calls++;
            return read;
        }

        /// <inheritdoc />
        public override long Seek(long offset, SeekOrigin origin)
        {
            seeks++;
            return inner.Seek(offset, origin);
        }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing && XmpSidecarWriter.Metrics.Value is { } report)
            {
                Interlocked.Add(ref report.HeaderTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started);
                Interlocked.Add(ref report.HeaderBytes, bytes);
                Interlocked.Add(ref report.HeaderCalls, calls);
                Interlocked.Add(ref report.HeaderSeeks, seeks);
            }
            base.Dispose(disposing);
        }

        /// <inheritdoc />
        public override void Flush() { }
        /// <inheritdoc />
        public override void SetLength(long value) => throw new NotSupportedException();
        /// <inheritdoc />
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Uses the shared TIFF parser, Magick profile readers and hardened XMP parser.</summary>
    private static OriginalMetadata Read(Stream stream, string extension)
    {
        var result = new OriginalMetadata();
        using var image = new MagickImage();
        var report = XmpSidecarWriter.Metrics.Value;
        long started = Stopwatch.GetTimestamp();
        image.Ping(stream, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
        if (report != null)
        {
            Interlocked.Increment(ref report.PingCalls);
            Interlocked.Add(ref report.PingTicks, Stopwatch.GetTimestamp() - started);
        }
        started = Stopwatch.GetTimestamp();
        if (extension is ".jpg" or ".jpeg" or ".png")
        {
            stream.Position = 0;
            if (report != null) Interlocked.Increment(ref report.NativeExifCalls);
        }
        var tags = extension switch
        {
            ".jpg" or ".jpeg" => JpegExifReader.Read(stream),
            ".png" => PhotoOrientation.ReadPng(stream),
            _ => []
        };
        if (report != null)
        {
            Interlocked.Add(ref report.ExifTicks, Stopwatch.GetTimestamp() - started);
            Interlocked.Add(ref report.ProfileCalls, tags.Count == 0 ? 3 : 2);
        }
        started = Stopwatch.GetTimestamp();
        if (tags.Count == 0 && image.GetExifProfile()?.ToByteArray() is { Length: > 0 } profileBytes)
        {
            // Profile readers may include the six-byte JPEG Exif header before the TIFF payload.
            List<JpegExifTag> parsed = [];
            JpegExifReader.ParseExif(profileBytes.AsSpan(profileBytes.AsSpan().StartsWith("Exif\0\0"u8) ? 6 : 0), parsed);
            tags = parsed;
        }
        if (tags.Count == 0) result.Warnings.Add("Aucune balise EXIF exploitable dans ce format.");
        result.FromExif(tags, image.Width, image.Height);
        foreach (var (name, field) in result.Fields) result.Register(name, Values(field.Value), 1);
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
                        result.Register(field.Name, Values(field), 4);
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
                result.Register(field.Name, Values(field), 2);
                if (group.Key == IptcTag.Keyword && result.Fields.TryGetValue(field.Name, out var existing))
                {
                    var subject = new XElement(Rdf + "Description", new XElement(existing.Value));
                    try
                    {
                        new XmpMerge([subject], subject, result.Warnings).Apply(field, MergeAction.Merge);
                        field = subject.Elements().Single();
                    }
                    catch (InvalidDataException)
                    {
                        result.Warnings.Add("Mots-clés IPTC non fusionnables avec la structure XMP.");
                        continue;
                    }
                }
                else if (result.Fields.ContainsKey(field.Name)) continue;
                result.Fields[field.Name] = (field, "IPTC");
            }
        }
        if (report != null) Interlocked.Add(ref report.ProfileTicks, Stopwatch.GetTimestamp() - started);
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

    /// <summary>Requires agreement on shared components before filling gaps from a single location.</summary>
    private bool CompatibleGps(IReadOnlyList<XElement> nodes, out string component)
    {
        component = "position horizontale";
        string[] keys = ["GPSLatitude", "GPSLongitude", "GPSAltitude", "GPSLatitudeRef", "GPSLongitudeRef", "GPSAltitudeRef"];
        Dictionary<string, string> current = [], candidate = [];
        foreach (var key in keys)
        {
            if (Find(nodes, Exif + key) is { } field)
            {
                if (Values(field) is not [var value]) { component = key; return false; }
                current[key] = value;
            }
            if (Fields.TryGetValue(Exif + key, out var item)) candidate[key] = item.Value.Value;
        }
        if (candidate.Count == 0) return true;
        bool horizontal = current.ContainsKey("GPSLatitude") || current.ContainsKey("GPSLongitude");
        bool position = candidate.ContainsKey("GPSLatitude") && candidate.ContainsKey("GPSLongitude");
        if (candidate.ContainsKey("GPSLatitude") != candidate.ContainsKey("GPSLongitude")) return false;
        var left = GpsMetadata.Normalize(current);
        var right = GpsMetadata.Normalize(candidate);
        if (position && (!right.ContainsKey("GPSLatitude") || !right.ContainsKey("GPSLongitude"))) return false;
        component = "altitude ou référence";
        if (candidate.ContainsKey("GPSAltitude") && (!right.ContainsKey("GPSAltitude") || !candidate.ContainsKey("GPSAltitudeRef"))) return false;
        if (candidate.ContainsKey("GPSAltitudeRef") && !candidate.ContainsKey("GPSAltitude")) return false;
        if (current.Count == 0) return true;
        bool shared = false;
        foreach (var key in keys.Take(3))
        {
            component = key;
            if (!current.ContainsKey(key))
            {
                if (current.ContainsKey(key + "Ref")) return false;
                continue;
            }
            if (!left.TryGetValue(key, out var a)) return false;
            if (!right.TryGetValue(key, out var b)) continue;
            if (!decimal.TryParse(a, CultureInfo.InvariantCulture, out var x) ||
                !decimal.TryParse(b, CultureInfo.InvariantCulture, out var y) ||
                decimal.Abs(x - y) > (key == "GPSAltitude" ? 0.01m : 0.000001m)) return false;
            if (GpsMetadata.IsAxis(key)) shared = true;
        }
        component = "position horizontale sans axe commun";
        return horizontal ? shared : position || current.ContainsKey("GPSAltitude");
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
        bool conflict = !CompatibleGps(nodes, out var component);
        if (!conflict && Find(nodes, Exif + "GPSAltitude") != null && Find(nodes, Exif + "GPSLongitude") == null &&
            Find(nodes, Exif + "GPSLatitude") == null && Fields.ContainsKey(Exif + "GPSLatitude"))
            log.Add("Position originale indépendante de l’altitude existante.");
        if (conflict) log.Add($"Conflit GPS ({component}), coordonnées conservées.");
        bool hasHumanProjection = nodes.Any(n => n.Elements().Any(e => e.Name.LocalName is
            "Regions" or "PersonInImage" or "PersonInImageWDetails" or "Publication" or "Detection"));
        foreach (var (name, field) in Fields)
        {
            if (protectTitle && name == Dc + "title" || protectDescription && name == Dc + "description") continue;
            if (hasHumanProjection && name.LocalName is "Regions" or "PersonInImage" or "PersonInImageWDetails")
            { log.Add($"Conservé groupe humain {name}"); continue; }
            if (selected is { Count: > 0 } && !selected.Contains(name.ToString())) continue;
            bool technical = Repairable.Contains(name);
            if (mode == RestoreMode.RepairTechnical && !technical) continue;
            // A normal replay respects a removed bag. Explicit reconstruction can reimport original terms.
            if (analysis && name == Dc + "subject" && mode != RestoreMode.Reconstruct) continue;
            if (name.Namespace == Exif && name.LocalName.StartsWith("GPS", StringComparison.Ordinal) &&
                name.LocalName is not ("GPSLatitude" or "GPSLongitude" or "GPSAltitude" or "GPSAltitudeRef"))
            { log.Add($"GPS annexe non importé {name}"); continue; }
            if (name.Namespace == Exif && name.LocalName.StartsWith("GPS", StringComparison.Ordinal) &&
                (conflict || selected is { Count: > 0 } && Fields.Keys.Any(k => k.Namespace == Exif &&
                    k.LocalName.StartsWith("GPS", StringComparison.Ordinal) && !selected.Contains(k.ToString()))))
            { log.Add($"Conservé groupe GPS {name}"); continue; }
            var action = mode == RestoreMode.RepairTechnical && technical ? MergeAction.Replace :
                name == Dc + "subject" && (mode == RestoreMode.Reconstruct || mergeTerms && mode == RestoreMode.Complete) ? MergeAction.Merge : MergeAction.SetIfMissing;
            if (Find(nodes, name) is { } current && !Values(current).SequenceEqual(Values(field.Value)))
                log.Add($"Divergence {name} ({field.Origin})");
            var prior = Find(nodes, name);
            var priorKeys = action == MergeAction.SetIfMissing && prior != null ? null : Values(prior).Select(TermKey).ToHashSet();
            writer.Apply(field.Value, action);
            if (priorKeys == null || name.LocalName is not ("title" or "description" or "subject" or "DateTimeOriginal" or
                "Make" or "Model" or "Lens" or "FocalLength" or "City" or "Country" or "State" or "Location" or "Headline")) continue;
            foreach (var value in Values(field.Value))
            {
                if (priorKeys.Contains(TermKey(value))) continue;
                var key = Key(name, value);
                if (origins.TryGetValue(key, out var mask) && recovered.GetValueOrDefault(key) != mask)
                {
                    recovered[key] = mask;
                    ledgerChanged = true;
                }
            }
        }
        if (selected != null)
            foreach (var missing in selected.Where(key => !Fields.Keys.Any(name => name.ToString() == key)))
                log.Add($"Non récupérable {missing}");
        if (ledgerChanged)
            writer.Apply(new XElement(Recovery, JsonSerializer.Serialize(recovered)), MergeAction.Replace);
        return writer.Changed;
    }
}
