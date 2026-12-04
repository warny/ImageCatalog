using System.Xml;
using System.Xml.Linq;
using ImageCatalog.Core;
using ImageCatalog.Formats.Metadata;

namespace ImageCatalog.Formats;

/// <summary>Reads and merges anonymous face detections into an image's XMP companion.</summary>
public sealed class XmpFaceCache(bool appendExtension = false)
{
    private static readonly XNamespace Ic = "https://warny.github.io/ImageCatalog/ns/faces/1.0/";
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace Mwg = "http://www.metadataworkinggroup.com/schemas/regions/";
    private static readonly XNamespace Area = "http://ns.adobe.com/xmp/sType/Area#";
    private static readonly XNamespace Dimensions = "http://ns.adobe.com/xap/1.0/sType/Dimensions#";
    private static readonly string[] PointNames = ["rightEye", "leftEye", "nose", "rightMouth", "leftMouth"];
    private const int MaximumFaces = 512;

    /// <summary>Reads only a successful cache with the expected source and detector, including empty results.</summary>
    public async Task<PhotoFaceDetection?> ReadAsync(string image, string detector, CancellationToken token)
    {
        image = Path.GetFullPath(image);
        var stamp = SourceStamp.Read(image);
        var path = Resolve(image, writing: false);
        if (path is null) return null;
        return await ReadResolvedAsync(image, path, stamp, detector, token);
    }

    /// <summary>Reads an already indexed companion without scanning the directory again.</summary>
    public static async Task<PhotoFaceDetection?> ReadResolvedAsync(string image, string path, SourceStamp stamp,
        string detector, CancellationToken token)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Lien interdit : {path}");
        try
        {
            var doc = XmpSidecarWriter.Parse(await XmpSidecarWriter.ReadBytesAsync(path, token), path);
            var resources = doc.Descendants(Rdf + "RDF").Single().Elements(Rdf + "Description")
                .Where(e => (string?)e.Attribute(Rdf + "about") is null or "").ToArray();
            var cache = ReadPayload(GetProperty(resources, Ic + "Detection"));
            if (cache is null || (string?)cache.Attribute("version") != "1" ||
                (string?)cache.Attribute("detector") != detector || (long?)cache.Attribute("length") != stamp.Length ||
                (long?)cache.Attribute("modifiedUtcTicks") != stamp.ModifiedTicks) return null;
            var entries = cache.Elements().ToArray();
            uint width = (uint?)cache.Attribute("width") ?? 0, height = (uint?)cache.Attribute("height") ?? 0;
            int orientation = (int?)cache.Attribute("orientation") ?? 0;
            if ((string?)cache.Attribute("status") != "success" || width == 0 || height == 0 ||
                orientation is < 1 or > 8 || entries.Length > MaximumFaces ||
                (int?)cache.Attribute("count") != entries.Length ||
                entries.Select(Id).Distinct(StringComparer.Ordinal).Count() != entries.Length)
                throw new InvalidDataException("Cache de visages XMP invalide.");
            var detection = new PhotoFaceDetection(image, stamp, width, height, detector, Array.AsReadOnly(entries.Select(ReadFace).ToArray()));
            var regions = GetProperty(resources, Mwg + "Regions");
            if (entries.Length > 0) ValidateProjection(detection, orientation, entries, regions);
            VerifySource(detection);
            return detection;
        }
        catch (Exception ex) when (ex is XmlException or FormatException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException($"Cache de visages XMP invalide : {path}", ex);
        }
    }

    /// <summary>Writes successful detections and their MWG projection with the shared atomic XMP writer.</summary>
    public async Task<SidecarWriteResult> SaveAsync(PhotoFaceDetection detection, CancellationToken token)
    {
        var image = Path.GetFullPath(detection.Path);
        var path = Resolve(image, writing: true)!;
        if (detection.Width == 0 || detection.Height == 0 || string.IsNullOrWhiteSpace(detection.Detector) ||
            detection.Detector.Length > 1024 || detection.Faces.Count > MaximumFaces)
            throw new InvalidDataException("Résultat de détection hors des limites du cache XMP.");
        VerifySource(detection);
        int orientation;
        using (var original = File.OpenRead(image))
            orientation = PhotoOrientation.Read(original, Path.GetExtension(image));
        var exif = !File.Exists(path)
            ? await new ImageFileFactory(new XmpSidecarWriter(appendExtension)).Open(image).ReadExifAsync(token)
            : null;
        return await XmpSidecarWriter.UpdateAsync(path, (resources, target, exists) =>
        {
            Merge(resources, target, detection, orientation);
            if (!exists) XmpSidecarWriter.AddInitialMetadata(target, exif);
        }, () =>
        {
            VerifySource(detection);
            if (!string.Equals(path, Resolve(image, writing: true), StringComparison.Ordinal))
                throw new IOException($"Le compagnon XMP a changé : {image}");
        }, token);
    }

    /// <summary>Resolves existing spelling and rejects ambiguous companions, collisions and linked paths.</summary>
    private string? Resolve(string image, bool writing)
    {
        var folder = Path.GetDirectoryName(image)!;
        if (ThumbnailProvidersConfiguration.Current.ContainsDirectory(folder))
            throw new IOException("Le répertoire configuré de miniatures est en lecture seule.");
        var files = Directory.GetFileSystemEntries(folder);
        string stem = XmpSidecarResolver.PathFor(image, false);
        var images = files.Where(p => string.Equals(XmpSidecarResolver.PathFor(p, false), stem, StringComparison.OrdinalIgnoreCase)
            && ImageSelection.ExtensionsForStateValidation.Contains(Path.GetExtension(p).TrimStart('.'), StringComparer.OrdinalIgnoreCase))
            .Append(image).Distinct(StringComparer.Ordinal).ToArray();
        // Keep the requested file in the index, including on filesystems with case-insensitive lookup.
        var resolution = XmpSidecarResolver.Index(images, files, appendExtension)[image];
        string configured = XmpSidecarResolver.PathFor(image, appendExtension);
        if (resolution.Ambiguous is not null || resolution.Alternative is not null ||
            writing && (!appendExtension && images.Count(p => string.Equals(XmpSidecarResolver.PathFor(p, false),
                configured, StringComparison.OrdinalIgnoreCase)) > 1 ||
                resolution.Selected is { } selected && !string.Equals(selected, configured, StringComparison.Ordinal)))
            throw new InvalidDataException($"Compagnon XMP ambigu ou différent de la convention configurée : {image}");
        string? path = resolution.Selected ?? (writing ? configured : null);
        if (path is not null)
        {
            for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"Lien interdit : {dir.FullName}");
            foreach (var file in files.Where(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)).Append(image))
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"Lien interdit : {file}");
        }
        return path;
    }

    /// <summary>Checks that the original still matches the detection before reuse or publication.</summary>
    private static void VerifySource(PhotoFaceDetection detection)
    {
        if (SourceStamp.Read(detection.Path) != detection.Stamp)
            throw new IOException($"Image modifiée depuis la détection : {detection.Path}");
    }

    /// <summary>Returns a single unambiguous element-form RDF property.</summary>
    private static XElement? GetProperty(IReadOnlyList<XElement> resources, XName name)
    {
        var properties = resources.SelectMany(e => e.Elements(name)).Take(2).ToArray();
        if (properties.Length > 1 || resources.Any(e => e.Attribute(name) is not null))
            throw new InvalidDataException($"Propriété XMP ambiguë : {name.LocalName}");
        return properties.SingleOrDefault();
    }

    /// <summary>Replaces previous anonymous regions owned by this cache and preserves foreign annotations.</summary>
    private static void Merge(IReadOnlyList<XElement> resources, XElement target, PhotoFaceDetection photo, int orientation)
    {
        var property = GetProperty(resources, Ic + "Detection");
        var previous = ReadPayload(property);
        if (previous is not null && (string?)previous.Attribute("version") != "1")
            throw new InvalidDataException("Version du cache de visages XMP inconnue.");
        var entries = photo.Faces.Select(WriteFace).ToArray();
        var next = new XElement("detection", new XAttribute("version", 1), new XAttribute("status", "success"),
            new XAttribute("length", photo.Stamp.Length), new XAttribute("modifiedUtcTicks", photo.Stamp.ModifiedTicks),
            new XAttribute("width", photo.Width), new XAttribute("height", photo.Height), new XAttribute("orientation", orientation),
            new XAttribute("detector", photo.Detector), new XAttribute("count", entries.Length), entries);
        var regions = GetProperty(resources, Mwg + "Regions");
        if (previous is not null && XNode.DeepEquals(previous, next))
        {
            if (entries.Length > 0) ValidateProjection(photo, orientation, entries, regions);
            return;
        }
        if (regions is not null || entries.Length > 0)
        {
            var dimensions = StoredDimensions(photo, orientation);
            if (regions is null)
            {
                regions = new XElement(Mwg + "Regions", new XAttribute(Rdf + "parseType", "Resource"),
                    dimensions, new XElement(Mwg + "RegionList", new XElement(Rdf + "Bag")));
                target.Add(regions);
            }
            var bag = RegionBag(regions, dimensions);
            var oldIds = previous?.Elements("face").Select(Id).ToHashSet(StringComparer.Ordinal) ?? [];
            foreach (var item in bag.Elements(Rdf + "li").ToArray())
                if (IsReplaceable(item) &&
                    item.Element(Mwg + "Extensions")?.Element(Ic + "Occurrence") is { } owner &&
                    oldIds.Contains(owner.Value)) item.Remove();
            foreach (var (face, entry) in photo.Faces.Zip(entries))
            {
                var id = Id(entry);
                if (bag.Elements(Rdf + "li").Any(item => (string?)item.Element(Mwg + "Extensions")?.Element(Ic + "Occurrence") == id))
                {
                    id = Guid.NewGuid().ToString("N");
                    entry.SetAttributeValue("id", id);
                }
                bag.Add(Region(face, orientation, id));
            }
        }
        if (property is null) target.Add(new XElement(Ic + "Detection", next.ToString(SaveOptions.DisableFormatting)));
        else property.Value = next.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Replaces only generated anonymous resources with no added annotations.</summary>
    private static bool IsReplaceable(XElement item) =>
        (string?)item.Element(Mwg + "Type") == "Face" &&
        item.Elements().All(e => e.Name == Mwg + "Type" || e.Name == Mwg + "Area" || e.Name == Mwg + "Extensions") &&
        item.Attributes().All(a => a.IsNamespaceDeclaration || a.Name == Rdf + "parseType") &&
        item.Element(Mwg + "Extensions") is { } extensions &&
        extensions.Elements().Take(2).ToArray() is [var owner] && owner.Name == Ic + "Occurrence" &&
        extensions.Attributes().All(a => a.IsNamespaceDeclaration || a.Name == Rdf + "parseType");

    /// <summary>Decodes the private RDF literal as bounded XML without DTD processing.</summary>
    private static XElement? ReadPayload(XElement? property)
    {
        if (property is null) return null;
        if (property.HasElements) throw new InvalidDataException("Structure du cache XMP invalide.");
        using var content = new StringReader(property.Value);
        using var reader = XmlReader.Create(content, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = XmpSidecarReader.MaximumCharacters
        });
        using (var depthInput = new StringReader(property.Value))
        using (var depth = XmlReader.Create(depthInput, reader.Settings!))
            while (depth.Read())
                if (depth.Depth > 4) throw new InvalidDataException("Structure du cache XMP trop profonde.");
        var result = XElement.Load(reader);
        if (result.Name != "detection") throw new InvalidDataException("Structure du cache XMP invalide.");
        return result;
    }

    /// <summary>Creates a deterministic identifier from the face geometry and its index in the detection.</summary>
    private static XElement WriteFace(DetectedFace face, int index)
    {
        var rect = face.Rectangle;
        var id = FormattableString.Invariant($"{index}-{rect.X:R}-{rect.Y:R}-{rect.Width:R}-{rect.Height:R}");
        var entry = new XElement("face", new XAttribute("id", id), new XAttribute("x", rect.X),
            new XAttribute("y", rect.Y), new XAttribute("w", rect.Width), new XAttribute("h", rect.Height),
            new XAttribute("score", face.Confidence));
        if (face.Landmarks is { } points)
        {
            FacePoint[] ordered = [points.RightEye, points.LeftEye, points.Nose, points.RightMouthCorner, points.LeftMouthCorner];
            for (int i = 0; i < ordered.Length; i++)
                entry.Add(new XElement(PointNames[i], new XAttribute("x", ordered[i].X), new XAttribute("y", ordered[i].Y)));
        }
        return entry;
    }

    /// <summary>Reads a bounded opaque occurrence identifier.</summary>
    private static string Id(XElement entry) =>
        (string?)entry.Attribute("id") is { Length: > 0 and <= 128 } id ? id : throw new InvalidDataException("Identifiant de visage invalide.");

    /// <summary>Restores oriented geometry and all five optional landmarks using the core contracts.</summary>
    private static DetectedFace ReadFace(XElement entry)
    {
        if (entry.Name != "face") throw new InvalidDataException("Occurrence XMP inconnue.");
        var points = entry.Elements().ToArray();
        FaceLandmarks? landmarks = null;
        if (points.Length != 0)
        {
            if (!points.Select(e => e.Name).SequenceEqual(PointNames.Select(name => (XName)name)))
                throw new InvalidDataException("Points caractéristiques XMP invalides.");
            var p = points.Select(point => new FacePoint(Number(point, "x"), Number(point, "y"))).ToArray();
            landmarks = new(p[0], p[1], p[2], p[3], p[4]);
        }
        return new(new(Number(entry, "x"), Number(entry, "y"), Number(entry, "w"), Number(entry, "h")),
            Number(entry, "score"), landmarks);
    }

    /// <summary>Reads one required numeric XML attribute.</summary>
    private static float Number(XElement e, string name) =>
        (float?)e.Attribute(name) ?? throw new InvalidDataException($"Attribut XMP manquant : {name}");

    /// <summary>Builds reference dimensions in the stored, unrotated coordinate system.</summary>
    private static XElement StoredDimensions(PhotoFaceDetection photo, int orientation) =>
        new(Mwg + "AppliedToDimensions", new XAttribute(Rdf + "parseType", "Resource"),
            new XElement(Dimensions + "w", orientation >= 5 ? photo.Height : photo.Width),
            new XElement(Dimensions + "h", orientation >= 5 ? photo.Width : photo.Height),
            new XElement(Dimensions + "unit", "pixel"));

    /// <summary>Accepts a single MWG bag and compatible pixel reference dimensions.</summary>
    private static XElement RegionBag(XElement regions, XElement dimensions)
    {
        var actual = regions.Elements(Mwg + "AppliedToDimensions").Take(2).ToArray();
        var lists = regions.Elements(Mwg + "RegionList").Take(2).ToArray();
        if (actual.Length != 1 || lists.Length != 1 || !dimensions.Elements().All(value =>
            EquivalentValue(actual[0], value)) ||
            lists[0].Elements().Take(2).ToArray() is not [var bag] || bag.Name != Rdf + "Bag")
            throw new InvalidDataException("Dimensions ou liste de régions MWG incompatibles.");
        return bag;
    }

    /// <summary>Verifies that each private occurrence still projects onto exactly one owned MWG region.</summary>
    private static void ValidateProjection(PhotoFaceDetection photo, int orientation, XElement[] entries, XElement? regions)
    {
        if (regions is null) throw new InvalidDataException("Projection MWG absente.");
        var bag = RegionBag(regions, StoredDimensions(photo, orientation));
        var owned = bag.Elements(Rdf + "li").ToLookup(item =>
            (string?)item.Element(Mwg + "Extensions")?.Element(Ic + "Occurrence"), StringComparer.Ordinal);
        foreach (var (face, entry) in photo.Faces.Zip(entries))
        {
            var id = Id(entry);
            if (owned[id].Take(2).ToArray() is not [var item] ||
                (string?)item.Element(Mwg + "Type") != "Face" ||
                !SameArea(Region(face, orientation, id).Element(Mwg + "Area")!, item.Element(Mwg + "Area")))
                throw new InvalidDataException("Projection MWG incohérente avec le cache de visages.");
        }
    }

    /// <summary>Compares normalized geometry independently of RDF whitespace or namespace prefixes.</summary>
    private static bool SameArea(XElement expected, XElement? actual) =>
        actual is not null && expected.Elements().All(value =>
            EquivalentValue(actual, value));

    /// <summary>Reads a single RDF scalar in compact attribute or expanded element form.</summary>
    private static bool EquivalentValue(XElement actual, XElement expected)
    {
        var elements = actual.Elements(expected.Name).Take(2).ToArray();
        var attribute = actual.Attribute(expected.Name);
        var value = (elements, attribute) switch
        {
            ([var element], null) => element.Value,
            ([], { } scalar) => scalar.Value,
            _ => null
        };
        if (value == expected.Value) return true;
        return double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
            && double.TryParse(expected.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var reference)
            && double.IsFinite(number) && double.Abs(number - reference) <= 1e-10;
    }

    /// <summary>Projects a visually oriented rectangle to a normalized MWG center and dimensions.</summary>
    private static XElement Region(DetectedFace face, int orientation, string id)
    {
        var r = face.Rectangle;
        var a = Stored(r.X, r.Y, orientation);
        var b = Stored((double)r.X + r.Width, (double)r.Y + r.Height, orientation);
        return new(Rdf + "li", new XAttribute(Rdf + "parseType", "Resource"), new XElement(Mwg + "Type", "Face"),
            new XElement(Mwg + "Area", new XAttribute(Rdf + "parseType", "Resource"),
                new XElement(Area + "x", (a.X + b.X) / 2), new XElement(Area + "y", (a.Y + b.Y) / 2),
                new XElement(Area + "w", double.Abs(a.X - b.X)), new XElement(Area + "h", double.Abs(a.Y - b.Y)),
                new XElement(Area + "unit", "normalized")),
            new XElement(Mwg + "Extensions", new XAttribute(Rdf + "parseType", "Resource"), new XElement(Ic + "Occurrence", id)));
    }

    /// <summary>Converts a visually oriented point to the stored image for EXIF orientations 1–8.</summary>
    private static (double X, double Y) Stored(double x, double y, int orientation) => orientation switch
    {
        2 => (1 - x, y), 3 => (1 - x, 1 - y), 4 => (x, 1 - y),
        5 => (y, x), 6 => (y, 1 - x), 7 => (1 - y, 1 - x), 8 => (1 - y, x), _ => (x, y)
    };
}
