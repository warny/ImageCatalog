using ImageMagick;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static ImageCatalog.Formats.Metadata.XmpMerge;

namespace ImageCatalog.Formats.Metadata;

internal sealed partial class OriginalMetadata
{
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
        var tags = ReadNativeTags(stream, extension);
        if (report != null)
        {
            Interlocked.Add(ref report.ExifTicks, Stopwatch.GetTimestamp() - started);
            Interlocked.Add(ref report.ProfileCalls, tags.Count == 0 ? 3 : 2);
        }
        started = Stopwatch.GetTimestamp();
        if (tags.Count == 0) tags = ReadExifProfile(image);
        if (tags.Count == 0) result.Warnings.Add("Aucune balise EXIF exploitable dans ce format.");
        result.AddExif(tags, image.Width, image.Height);
        foreach (var (name, field) in result.Fields) result.Register(name, Values(field.Value), 1);
        if (image.GetXmpProfile()?.ToByteArray() is { Length: > 0 } packet) result.AddEmbeddedXmp(packet);
        if (image.GetIptcProfile() is { } profile) result.AddIptc(profile);
        if (report != null) Interlocked.Add(ref report.ProfileTicks, Stopwatch.GetTimestamp() - started);
        return result;
    }

    /// <summary>Reads the EXIF tags of formats supported by the native parser.</summary>
    private static IReadOnlyList<JpegExifTag> ReadNativeTags(Stream stream, string extension)
    {
        if (extension is not (".jpg" or ".jpeg" or ".png")) return [];
        stream.Position = 0;
        if (XmpSidecarWriter.Metrics.Value is { } report) Interlocked.Increment(ref report.NativeExifCalls);
        return extension == ".png" ? PhotoOrientation.ReadPng(stream) : JpegExifReader.Read(stream);
    }

    /// <summary>Parses the profile exposed by Magick for the other formats.</summary>
    private static IReadOnlyList<JpegExifTag> ReadExifProfile(MagickImage image)
    {
        if (image.GetExifProfile()?.ToByteArray() is not { Length: > 0 } bytes) return [];
        // Profile readers may include the six-byte JPEG Exif header before the TIFF payload.
        List<JpegExifTag> parsed = [];
        JpegExifReader.ParseExif(bytes.AsSpan(bytes.AsSpan().StartsWith("Exif\0\0"u8) ? 6 : 0), parsed);
        return parsed;
    }

    /// <summary>Adds the transferable properties of the primary resource of an embedded packet.</summary>
    private void AddEmbeddedXmp(byte[] packet)
    {
        try
        {
            var document = XmpSidecarWriter.Parse(packet, "XMP embarqué");
            foreach (var node in document.Descendants(Rdf + "RDF").Elements(Rdf + "Description")
                .Where(e => (string?)e.Attribute(Rdf + "about") is null or "" &&
                    e.Attribute(Rdf + "nodeID") == null && e.Attribute(Rdf + "ID") == null))
            foreach (var field in node.Elements().Concat(node.Attributes()
                .Where(a => !a.IsNamespaceDeclaration && a.Name.Namespace != Rdf)
                .Select(a => new XElement(a.Name, a.Value))))
                AddEmbeddedField(field);
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException)
        { Warnings.Add("XMP embarqué non récupérable : " + ex.Message); }
    }

    /// <summary>Prefers EXIF for instrument values and XMP for editorial ones.</summary>
    private void AddEmbeddedField(XElement field)
    {
        var name = field.Name;
        if (name.Namespace == XNamespace.None || name.Namespace == Rdf ||
            name.NamespaceName.StartsWith("https://warny.github.io/ImageCatalog/", StringComparison.Ordinal) ||
            field.DescendantsAndSelf().Any(e => e.Attribute(Rdf + "nodeID") != null))
        {
            Warnings.Add($"Non transféré {name}");
            return;
        }
        Register(name, Values(field), 4);
        bool gps = name.LocalName.StartsWith("GPS", StringComparison.Ordinal);
        if (gps && name.Namespace == Exif &&
            Fields.Any(pair => pair.Value.Origin == "EXIF" && pair.Key.LocalName.StartsWith("GPS", StringComparison.Ordinal)))
            return;
        bool instrument = gps || Repairable.Contains(name) || name == Exif + "DateTimeOriginal" ||
            name == Exif + "DateTimeDigitized" || name == Tiff + "Orientation";
        if (instrument) Fields.TryAdd(name, (new XElement(field), "XMP"));
        else Fields[name] = (new XElement(field), "XMP");
    }

    /// <summary>Completes missing fields from IPTC and merges its keywords with the other sources.</summary>
    private void AddIptc(IIptcProfile profile)
    {
        foreach (var group in profile.Values.Where(v => !string.IsNullOrWhiteSpace(v.Value)).GroupBy(v => v.Tag))
        {
            if (MapIptc(group.Key, group.Select(v => v.Value).ToArray()) is not { } field) continue;
            Register(field.Name, Values(field), 2);
            if (!Fields.TryGetValue(field.Name, out var existing)) Fields[field.Name] = (field, "IPTC");
            else if (group.Key == IptcTag.Keyword) MergeIptcKeywords(existing.Value, field);
        }
    }

    /// <summary>Converts a supported IPTC dataset to its XMP property.</summary>
    private static XElement? MapIptc(IptcTag tag, string[] values) => tag switch
    {
        IptcTag.Title => Array(Dc + "title", "Alt", values.Take(1), "x-default"),
        IptcTag.Caption => Array(Dc + "description", "Alt", values.Take(1), "x-default"),
        IptcTag.Keyword => Array(Dc + "subject", "Bag", values),
        IptcTag.Byline => Array(Dc + "creator", "Seq", values),
        IptcTag.CopyrightNotice => Array(Dc + "rights", "Alt", values.Take(1), "x-default"),
        IptcTag.City or IptcTag.Country or IptcTag.Source or IptcTag.Credit or IptcTag.Headline =>
            new XElement(Ps + tag.ToString(), values[0]),
        IptcTag.ProvinceState => new XElement(Ps + "State", values[0]),
        IptcTag.SpecialInstructions => new XElement(Ps + "Instructions", values[0]),
        _ => null
    };

    /// <summary>Keeps the existing keywords when their structure cannot receive the IPTC ones.</summary>
    private void MergeIptcKeywords(XElement existing, XElement keywords)
    {
        var subject = new XElement(Rdf + "Description", new XElement(existing));
        try
        {
            new XmpMerge([subject], subject, Warnings).Apply(keywords, MergeAction.Merge);
            Fields[keywords.Name] = (subject.Elements().Single(), "IPTC");
        }
        catch (InvalidDataException) { Warnings.Add("Mots-clés IPTC non fusionnables avec la structure XMP."); }
    }

    /// <summary>Stores a typed camera property.</summary>
    private void AddCamera(XName name, object value) => Fields[name] = (new XElement(name, value), "EXIF");

    /// <summary>Preserves rational precision and camera time, and converts normalized GPS to XMP degrees and minutes.</summary>
    private void AddExif(IReadOnlyList<JpegExifTag> tags, uint width, uint height)
    {
        var values = new Dictionary<string, string>();
        ImageMetadataReader.AddExif(tags, values);
        AddCamera(Tiff + "ImageWidth", width);
        AddCamera(Tiff + "ImageLength", height);
        AddCamera(Exif + "PixelXDimension", width);
        AddCamera(Exif + "PixelYDimension", height);
        foreach (var (key, name) in CameraFields)
            if (values.TryGetValue(key, out var value)) AddCamera(name, value);
        if (values.TryGetValue("Iso", out var iso))
            Fields[Exif + "ISOSpeedRatings"] = (Array(Exif + "ISOSpeedRatings", "Seq", iso.Split('\n')), "EXIF");
        if (values.TryGetValue("Copyright", out var rights))
            Fields[Dc + "rights"] = (Array(Dc + "rights", "Alt", [rights], "x-default"), "EXIF");
        foreach (var tag in tags) AddTag(tag, tags);
        AddPosition(values);
    }

    /// <summary>Maps the consultation fields to their camera properties, in publication order.</summary>
    private static readonly (string Key, XName Name)[] CameraFields =
    [
        ("Make", Tiff + "Make"), ("Model", Tiff + "Model"), ("Orientation", Tiff + "Orientation"), ("Software", Tiff + "Software"),
        ("FocalLength", Exif + "FocalLength"), ("ExposureTime", Exif + "ExposureTime"), ("Aperture", Exif + "FNumber"), ("LensModel", Aux + "Lens")
    ];

    /// <summary>Maps the tags transferred without a consultation field.</summary>
    private static readonly Dictionary<(string Directory, int Tag), XName> TagNames = new()
    {
        [("Exif", 0x9003)] = Exif + "DateTimeOriginal", [("Exif", 0x9004)] = Exif + "DateTimeDigitized",
        [("IFD0", 0x0132)] = Xmp + "ModifyDate", [("Exif", 0x9204)] = Exif + "ExposureBiasValue",
        [("Exif", 0x8822)] = Exif + "ExposureProgram", [("Exif", 0x9207)] = Exif + "MeteringMode",
        [("Exif", 0xa402)] = Exif + "ExposureMode", [("Exif", 0xa403)] = Exif + "WhiteBalance",
        [("IFD0", 0x011a)] = Tiff + "XResolution", [("IFD0", 0x011b)] = Tiff + "YResolution",
        [("IFD0", 0x0128)] = Tiff + "ResolutionUnit"
    };

    /// <summary>Adds an author, a description, a date or a numeric camera setting.</summary>
    private void AddTag(JpegExifTag tag, IReadOnlyList<JpegExifTag> tags)
    {
        if (tag.Directory == "IFD0" && tag.Value is string { Length: > 0 } literal)
        {
            if (tag.TagId == 0x013b) Fields[Dc + "creator"] = (Array(Dc + "creator", "Seq", [literal]), "EXIF");
            if (tag.TagId == 0x010e) Fields[Dc + "description"] = (Array(Dc + "description", "Alt", [literal], "x-default"), "EXIF");
        }
        if (!TagNames.TryGetValue((tag.Directory, tag.TagId), out var name)) return;
        if (tag.Value is string text && DateTime.TryParseExact(text, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date))
            AddCamera(name, FormatDate(date, tag.TagId, tags));
        else if (tag.Value is ushort or uint or ExifRational { Denominator: not 0 }) AddCamera(name, tag.Value.ToString()!);
    }

    /// <summary>Completes a camera date with its own fraction and offset, never with the local time zone.</summary>
    private static string FormatDate(DateTime date, int tag, IReadOnlyList<JpegExifTag> tags)
    {
        int index = tag == 0x9003 ? 1 : tag == 0x9004 ? 2 : 0;
        var fraction = tags.FirstOrDefault(t => t.TagId == 0x9290 + index)?.Value as string;
        var zone = tags.FirstOrDefault(t => t.TagId == 0x9010 + index)?.Value as string;
        return date.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) +
            (fraction is { Length: > 0 and <= 9 } && fraction.All(char.IsAsciiDigit) ? "." + fraction : "") +
            (zone != null && Regex.IsMatch(zone, @"^[+-](0\d|1[0-4]):[0-5]\d$") ? zone : "");
    }

    /// <summary>Adds the validated coordinates and altitude.</summary>
    private void AddPosition(Dictionary<string, string> values)
    {
        var gps = GpsMetadata.Normalize(values);
        foreach (var axis in new[] { "GPSLatitude", "GPSLongitude" })
        {
            if (!decimal.TryParse(gps.GetValueOrDefault(axis), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) continue;
            var degrees = decimal.Truncate(decimal.Abs(value));
            var minutes = (decimal.Abs(value) - degrees) * 60;
            var direction = axis == "GPSLatitude" ? value < 0 ? "S" : "N" : value < 0 ? "W" : "E";
            AddCamera(Exif + axis, FormattableString.Invariant($"{degrees},{minutes:0.########}{direction}"));
        }
        if (values.TryGetValue("GPSAltitude", out var altitude) && gps.ContainsKey("GPSAltitude"))
        {
            AddCamera(Exif + "GPSAltitude", altitude);
            AddCamera(Exif + "GPSAltitudeRef", values.GetValueOrDefault("GPSAltitudeRef", "0"));
        }
    }
}
