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
    /// <summary>
    /// Returns the path to the XMP sidecar file for the given image.
    /// </summary>
    /// <param name="imagePath">Path to the image file.</param>
    /// <returns>The path to the corresponding XMP sidecar file.</returns>
    public string GetPath(string imagePath) => appendExtension ? imagePath + ".xmp" : System.IO.Path.ChangeExtension(imagePath, ".xmp");

    /// <summary>
    /// Constants for XMP namespace URIs.
    /// </summary>
    private static readonly XNamespace X = "adobe:ns:meta/", Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#",
        Dc = "http://purl.org/dc/elements/1.1/";

    /// <summary>
    /// Constants for EXIF namespaces and element names.
    /// </summary>
    private static readonly string ExifNs = "http://ns.adobe.com/exif/1.0/";
    
    /// <summary>
    /// Asynchronously writes photo metadata to an XMP sidecar file.
    /// </summary>
    /// <param name="imagePath">Path to the image file.</param>
    /// <param name="text">The photo text containing title, description, keywords.</param>
    /// <param name="exif">Optional EXIF metadata (date, focal length, aperture, ISO).</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task WriteAsync(string imagePath, PhotoText text, ExifData? exif = null, CancellationToken ct)
    {
        if (!text.Validate(out string error)) throw new InvalidDataException(error);

        var path = GetPath(imagePath);
        var exists = File.Exists(path);
        var before = exists ? await File.ReadAllBytesAsync(path, ct) : null;
        XDocument doc;
        // Load existing XMP file if it exists.
        if (before is not null)
        {
            using var stream = new MemoryStream(before);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            if (doc.Descendants(Rdf + "RDF").Count() != 1) throw new InvalidDataException($"Structure XMP ambiguë : {path}");
        }
        else doc = new(new XElement(X + "xmpmeta", new XAttribute(XNamespace.Xmlns + "x", X),
            new XElement(Rdf + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", Rdf),
                new XElement(Rdf + "Description", new XAttribute(Rdf + "about", "")))));

        var rdf = doc.Descendants(Rdf + "RDF").Single();
        var descriptions = rdf.Elements(Rdf + "Description").Where(d => (string?)d.Attribute(Rdf + "about") is null or "").ToList();
        if (descriptions.Count == 0) { var d = new XElement(Rdf + "Description", new XAttribute(Rdf + "about", "")); rdf.Add(d); descriptions.Add(d); }
        // Get the target Description element to modify.
        var target = descriptions[0];

        // Update or create title and description in the XMP metadata.
        foreach (var (field, value) in new[] { ("title", text.Title), ("description", text.Description) })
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
            if (defaults.Count == 1) defaults[0].Value = value;
            else alt.AddFirst(new XElement(Rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), value));
        }

        // Process subject and keywords.
        var subjects = descriptions.SelectMany(d => d.Elements(Dc + "subject")).ToList();
        // Extract keywords from subject elements and add the text's keywords.
        var keywords = subjects.SelectMany(s => s.Descendants(Rdf + "li")).Select(e => e.Value)
            .Concat(descriptions.Select(d => (string?)d.Attribute(Dc + "subject")).OfType<string>())
            .Concat(text.Keywords).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        // Remove all existing subject elements and attributes to consolidate into a single Bag element.
        foreach (var s in subjects) s.Remove();
        foreach (var d in descriptions) d.Attribute(Dc + "subject")?.Remove();

        // Add keywords as a new Bag element inside the Description element.
        target.Add(new XElement(Dc + "subject", new XElement(Rdf + "Bag", keywords.Select(k => new XElement(Rdf + "li", k)))));

        // Write EXIF data to XMP if available.
        if (exif != null && !string.IsNullOrWhiteSpace(exif.DateTimeOriginal))
        {
            var exifRdflist = new List<XElement>();
            
            // DateTimeOriginal (EXIF 1.2+ or IPTC)
            var dateTimeExif = new XElement(ExifNs + "DateTimeOriginal", DateTime.ParseExact(exif.DateTimeOriginal,
                ("yyyy:MM'd HH':'mm:ss" + "Z").Split('\'')[0], null));
            exifRdflist.Add(dateTimeExif);
            
            // FocalLength
            var focalLengthExif = new XElement(ExifNs + "FocalLength", exif.FocalLength);
            exifRdflist.Add(focalLengthExif);
            
            // Aperture
            var apertureExif = new XElement(ExifNs + "Aperture", exif.Aperture);
            exifRdflist.Add(apertureExif);
            
            // ShutterSpeedValue
            if (!string.IsNullOrWhiteSpace(exif.ShutterSpeed))
            {
                var shutterSpeedExif = new XElement(ExifNs + "ShutterSpeedValue", exif.ShutterSpeed);
                exifRdflist.Add(shutterSpeedExif);
            }
            
            // ISOSpeedRatings
            if (!string.IsNullOrWhiteSpace(exif.IsoSpeed))
            {
                var isoExif = new XElement(ExifNs + "ISOSpeedRatings", exif.IsoSpeed);
                exifRdflist.Add(isoExif);
            }

            // Create and add EXIF element to Description
            var exifElement = new XElement(ExifNs + "EXIF", 
                new XAttribute(XNamespace.Xmlns + "ex", ExifNs),
                exifRdflist.ToArray());
            
            target.Add(exifElement);
        }

        // Write the XMP file to disk atomically using a temporary file.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Create XML writer with UTF-8 encoding and pretty-print indentation.
            await using (var output = File.Create(temp))
            {
                using var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Async = true, Indent = true });
                await doc.SaveAsync(writer, ct);
            }

            // Throw if cancellation was requested during processing.
            ct.ThrowIfCancellationRequested();

            // Validate that the file content hasn't been modified externally.
            if (before is not null)
            {
                if (!File.Exists(path) || !(await File.ReadAllBytesAsync(path, ct)).SequenceEqual(before))
                    throw new IOException($"XMP modifié pendant le traitement : {path}");

                // Keep every previous revision by copying to a backup file. Move/replace are in the same NAS directory.
                var backup = path + "." + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff") + "." + Guid.NewGuid().ToString("N") + ".bak";
                File.Replace(temp, path, backup);
            }
            else File.Move(temp, path, false);
        }
        finally {
            // Delete the temporary file after successful write or exception.
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}