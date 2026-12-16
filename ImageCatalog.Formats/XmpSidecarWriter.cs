using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using ImageCatalog.Core;
namespace ImageCatalog.Formats;

/// <summary>
/// Writes metadata to a XMP sidecar file for an image.
/// </summary>
public sealed class XmpSidecarWriter(bool appendExtension = false)
{
    /// <summary>Tracks application reads in the current asynchronous campaign only.</summary>
    internal static readonly AsyncLocal<ReferenceReport?> Metrics = new();

    /// <summary>
    /// Returns the path to the XMP sidecar file for the given image.
    /// </summary>
    /// <param name="imagePath">Path to the image file.</param>
    /// <returns>The path to the corresponding XMP sidecar file.</returns>
    public string GetPath(string imagePath) => Metadata.XmpSidecarResolver.PathFor(imagePath, appendExtension);

    /// <summary>
    /// Constants for XMP namespace URIs.
    /// </summary>
    private static readonly XNamespace X = "adobe:ns:meta/", Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#",
        Dc = "http://purl.org/dc/elements/1.1/";

    /// <summary>
    /// Constants for EXIF namespaces and element names.
    /// </summary>
    private static readonly XNamespace ExifNs = "http://ns.adobe.com/exif/1.0/",
        ExifExtension = "http://cipa.jp/exif/1.0/",
        Tiff = "http://ns.adobe.com/tiff/1.0/";
    
    /// <summary>
    /// Creates a sidecar with available metadata or updates the title, description and keywords of an existing sidecar.
    /// </summary>
    /// <param name="imagePath">Path to the image file.</param>
    /// <param name="text">The photo text containing title, description, keywords.</param>
    /// <param name="exif">Optional EXIF metadata (date, focal length, aperture, ISO).</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task WriteAsync(string imagePath, PhotoText text, ExifData? exif, CancellationToken ct) =>
        _ = await EnsureAsync(imagePath, text, exif, ct);

    /// <summary>Applies the normal metadata merge and leaves an already compliant document untouched.</summary>
    public Task<SidecarWriteResult> EnsureAsync(string imagePath, PhotoText text, ExifData? exif, CancellationToken ct) =>
        UpdateAsync(GetPath(imagePath), (descriptions, target, exists) =>
        {
            if (descriptions.SelectMany(d => d.Elements().Select(e => e.Name).Concat(d.Attributes().Select(a => a.Name)))
                .Any(n => n.LocalName == "Analysis" && n.NamespaceName.StartsWith("https://warny.github.io/ImageCatalog/ns/analysis/", StringComparison.Ordinal)))
                throw new InvalidDataException("Texte référencé protégé. Utiliser le mode référencé.");
            MergeText(descriptions, target, exists, text, exif);
        }, null, ct);

    /// <summary>Serializes in-process updates with a fixed set of path-based locks.</summary>
    internal static async Task<SidecarWriteResult> UpdateAsync(string path,
        Action<IReadOnlyList<XElement>, XElement, bool> merge, Action? verifySource, CancellationToken ct, bool simulate = false, Func<Task>? verifyContent = null, byte[]? expected = null)
    {
        var gate = Gates[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFullPath(path)) % (uint)Gates.Length];
        await gate.WaitAsync(ct);
        try { return await UpdateDocumentAsync(path, merge, verifySource, ct, simulate, verifyContent, expected); }
        finally { gate.Release(); }
    }

    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();

    /// <summary>Reads, merges and atomically publishes one sidecar under its in-process lock.</summary>
    private static async Task<SidecarWriteResult> UpdateDocumentAsync(string path,
        Action<IReadOnlyList<XElement>, XElement, bool> merge, Action? verifySource, CancellationToken ct, bool simulate = false, Func<Task>? verifyContent = null, byte[]? expected = null)
    {
        var before = File.Exists(path) ? await ReadBytesAsync(path, ct) : null;
        if (expected != null && (before == null || !expected.AsSpan().SequenceEqual(before))) throw new IOException("XMP modifié depuis l’analyse.");
        XDocument doc;
        // Load existing XMP file if it exists.
        if (before is not null)
        {
            doc = Parse(before, path);
        }
        else doc = new(new XElement(X + "xmpmeta", new XAttribute(XNamespace.Xmlns + "x", X),
            new XElement(Rdf + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", Rdf),
                new XElement(Rdf + "Description", new XAttribute(Rdf + "about", "")))));

        var original = before is null ? null : new XDocument(doc);
        var rdf = doc.Descendants(Rdf + "RDF").Single();
        var descriptions = rdf.Elements(Rdf + "Description").Where(d =>
            d.Attribute(Rdf + "ID") == null && d.Attribute(Rdf + "nodeID") == null &&
            (string?)d.Attribute(Rdf + "about") is null or "").ToList();
        bool synthesized = descriptions.Count == 0;
        if (synthesized) { var d = new XElement(Rdf + "Description", new XAttribute(Rdf + "about", "")); rdf.Add(d); descriptions.Add(d); }
        // Get the target Description element to modify.
        var target = descriptions[0];

        merge(descriptions, target, before is not null);
        if (synthesized && !target.Nodes().Any() && target.Attributes().All(a => a.Name == Rdf + "about"))
            target.Remove();

        if (before is not null && XNode.DeepEquals(original, doc))
        {
            verifySource?.Invoke();
            await VerifyUnchangedAsync(path, before, ct);
            return new(false, Convert.ToHexString(SHA256.HashData(before)));
        }

        /// <summary>Applies identical publication fences to both prepared paths, with at most one source digest.</summary>
        async Task VerifyPreparedAsync()
        {
            ct.ThrowIfCancellationRequested();
            verifySource?.Invoke();
            if (verifyContent != null)
            {
                await verifyContent();
                verifySource?.Invoke();
            }
            if (before != null)
            {
                await VerifyUnchangedAsync(path, before, ct);
                verifySource?.Invoke();
            }
            ct.ThrowIfCancellationRequested();
        }

        if (simulate)
        {
            using var buffer = new MemoryStream();
            await doc.SaveAsync(buffer, before == null ? SaveOptions.None : SaveOptions.DisableFormatting, ct);
            _ = Parse(buffer.ToArray(), path);
            await VerifyPreparedAsync();
            return new(true, null);
        }

        // Write the XMP file to disk atomically using a temporary file.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool ownsTemp = false;
        try
        {
            // Create XML writer with UTF-8 encoding and pretty-print indentation.
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                using var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Async = true, Indent = before is null });
                await doc.SaveAsync(writer, ct);
            }

            var preparedBytes = await ReadBytesAsync(temp, ct);
            _ = Parse(preparedBytes, path);
            // Hash the prepared bytes before publishing them and close the stream before replacement.
            string hash = Convert.ToHexString(SHA256.HashData(preparedBytes));
            await VerifyPreparedAsync();
            if (before is not null)
            {
                // Keep every previous revision by copying to a backup file. Move/replace are in the same NAS directory.
                var backup = path + "." + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff") + "." + Guid.NewGuid().ToString("N") + ".bak";
                File.Replace(temp, path, backup);
            }
            else File.Move(temp, path, false);
            return new(true, hash) { PublishedPath = path, PublishedBytes = preparedBytes.Length };
        }
        finally {
            // Delete the temporary file after successful write or exception.
            if (ownsTemp && File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>Reads at most the maximum encoded size that the XMP reader accepts.</summary>
    internal static async Task<byte[]> ReadBytesAsync(string path, CancellationToken ct)
    {
        if (Metrics.Value is { } report && path.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase))
            Interlocked.Increment(ref report.CompanionReads);
        await using var stream = File.OpenRead(path);
        if (stream.Length > 4L * Metadata.XmpSidecarReader.MaximumCharacters)
            throw new InvalidDataException($"XMP trop volumineux : {path}");
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        if (stream.ReadByte() != -1) throw new IOException($"XMP modifié pendant la lecture : {path}");
        return bytes;
    }

    /// <summary>Parses bounded RDF without resolving outside resources or permitting deep nesting.</summary>
    internal static XDocument Parse(byte[] bytes, string path)
    {
        using var stream = new MemoryStream(bytes);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = Metadata.XmpSidecarReader.MaximumCharacters };
        using (var depth = XmlReader.Create(stream, settings))
            while (depth.Read())
                if (depth.Depth > 64) throw new InvalidDataException($"Structure XMP trop profonde : {path}");
        stream.Position = 0;
        using var reader = XmlReader.Create(stream, settings);
        var doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        if (doc.Descendants(Rdf + "RDF").Count() != 1) throw new InvalidDataException($"Structure XMP ambiguë : {path}");
        return doc;
    }

    /// <summary>Merges only the semantic properties and initializes EXIF for a new companion.</summary>
    internal static void MergeText(IReadOnlyList<XElement> descriptions, XElement target, bool exists,
        PhotoText text, ExifData? exif, bool preserveDuplicates = false)
    {
        if (!text.Validate(out string error, requireKeywords: !exists || text.Keywords is { Length: > 0 }))
            throw new InvalidDataException(error);
        // Update or create title and description in the XMP metadata.
        (string Field, string Value)[] textFields = [("title", text.Title), ("description", text.Description)];
        foreach (var (field, value) in textFields)
        {
            var properties = descriptions.SelectMany(d => d.Elements(Dc + field)).ToList();
            var property = properties.FirstOrDefault() ?? new XElement(Dc + field);

            // Add the property to the target Description element if it doesn't exist there.
            if (property.Parent is null) target.Add(property);
            // Remove duplicate properties from all Description elements.
            foreach (var duplicate in properties.Skip(1)) throw new InvalidDataException($"Champ XMP dupliqué : {field}");
            // Clear the field from all other Description elements to ensure single value per field.
            foreach (var d in descriptions) d.Attribute(Dc + field)?.Remove();

            var alt = property.Element(Rdf + "Alt");
            if (alt is null) { property.RemoveNodes(); alt = new XElement(Rdf + "Alt"); property.Add(alt); }

            // Update the value based on the lang attribute of list items.
            var defaults = alt.Elements(Rdf + "li").Where(e => (string?)e.Attribute(XNamespace.Xml + "lang") == "x-default").ToList();
            if (defaults.Count > 1) throw new InvalidDataException("Plusieurs valeurs x-default.");
            if (defaults.Count == 1)
            {
                if (defaults[0].Value != value) defaults[0].Value = value;
            }
            else alt.AddFirst(new XElement(Rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), value));
        }

        if (text.Keywords is { Length: > 0 }) MergeKeywords(descriptions, target, text.Keywords, preserveDuplicates);
        if (!exists) AddInitialMetadata(target, exif);

    }

    /// <summary>Checks that the bytes read during preparation still match the sidecar.</summary>
    private static async Task VerifyUnchangedAsync(string path, byte[] before, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!(await ReadBytesAsync(path, ct)).AsSpan().SequenceEqual(before))
            throw new IOException($"XMP modifié pendant le traitement : {path}");
    }

    /// <summary>
    /// Merges generated keywords into the single Dublin Core subject bag.
    /// Preserves existing entries, their spelling and order, and rejects ambiguous
    /// representations instead of silently discarding metadata.
    /// </summary>
    private static void MergeKeywords(IReadOnlyList<XElement> descriptions, XElement target, string[] keywords, bool preserveDuplicates)
    {
        var properties = descriptions.SelectMany(d => d.Elements(Dc + "subject")).ToList();
        if (properties.Count > 1 || descriptions.Any(d => d.Attribute(Dc + "subject") is not null))
            throw new InvalidDataException("Champ XMP subject ambigu.");

        var subject = properties.FirstOrDefault();
        if (subject is null)
        {
            subject = new XElement(Dc + "subject", new XElement(Rdf + "Bag"));
            target.Add(subject);
        } else if (!subject.Elements().Any() && string.IsNullOrWhiteSpace(subject.Value))
        {
            subject.Add(new XElement(Rdf + "Bag"));
        }

        var containers = subject.Elements().ToList();
        if (containers.Count != 1 || containers[0].Name != Rdf + "Bag" ||
            subject.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)))
            throw new InvalidDataException("Structure XMP subject invalide.");

        var bag = containers[0];
        if (bag.Elements().Any(e => e.Name != Rdf + "li" || e.HasElements || e.Attribute(Rdf + "resource") is not null) ||
            bag.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)))
            throw new InvalidDataException("Structure XMP des mots-clés invalide.");

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in bag.Elements(Rdf + "li").ToList())
        {
            if (!known.Add(item.Value) && !preserveDuplicates)
                item.Remove();
        }
        foreach (var keyword in keywords)
        {
            if (known.Add(keyword))
                bag.Add(new XElement(Rdf + "li", keyword));
        }
    }

    /// <summary>
    /// Adds available camera metadata to a newly created sidecar.
    /// </summary>
    internal static void AddInitialMetadata(XElement target, ExifData? exif)
    {
        if (exif is null) return;

        (XName Name, string Value)[] fields =
        [
            (ExifNs + "DateTimeOriginal", exif.DateTimeOriginal),
            (ExifNs + "FocalLength", exif.FocalLength),
            (ExifNs + "FNumber", exif.Aperture),
            (ExifNs + "ExposureTime", exif.ShutterSpeed),
            (ExifNs + "ISOSpeedRatings", exif.IsoSpeed),
            (Tiff + "Model", exif.CameraModel),
            (ExifExtension + "LensModel", exif.LensConstruction),
            (ExifExtension + "LensSerialNumber", exif.LensSerialNumber)
        ];
        foreach (var (name, value) in fields)
        {
            if (!string.IsNullOrWhiteSpace(value)) target.Add(new XElement(name, value));
        }
    }

}