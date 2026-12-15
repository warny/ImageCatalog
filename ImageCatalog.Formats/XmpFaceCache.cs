using System.Collections.Concurrent;
using System.Xml;
using System.Xml.Linq;
using ImageCatalog.Core;
using ImageCatalog.Formats.Metadata;

namespace ImageCatalog.Formats;

/// <summary>Reads and merges anonymous face detections into an image's XMP companion.</summary>
public sealed partial class XmpFaceCache(bool appendExtension = false)
{
    private static readonly XNamespace Ic = "https://warny.github.io/ImageCatalog/ns/faces/1.0/";
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace Mwg = "http://www.metadataworkinggroup.com/schemas/regions/";
    private static readonly XNamespace Area = "http://ns.adobe.com/xmp/sType/Area#";
    private static readonly XNamespace Dimensions = "http://ns.adobe.com/xap/1.0/sType/Dimensions#";
    private static readonly string[] PointNames = ["rightEye", "leftEye", "nose", "rightMouth", "leftMouth"];
    private const int MaximumFaces = 512;
    private readonly ConcurrentDictionary<string, Lazy<IReadOnlyDictionary<string, XmpCompanion>>> folders = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, XmpCompanion> modified = new(StringComparer.Ordinal);
    private int directoryScans, targetedScans, reads, originalOpensForSave;
    public int DirectoryScans => Volatile.Read(ref directoryScans);
    public int TargetedScans => Volatile.Read(ref targetedScans);
    public int Reads => Volatile.Read(ref reads);
    public int OriginalOpensForSave => Volatile.Read(ref originalOpensForSave);


    /// <summary>Reads only a successful cache with the expected source and detector, including empty results.</summary>
    public async Task<PhotoFaceDetection?> ReadAsync(string image, string detector, CancellationToken token)
    {
        image = Path.GetFullPath(image);
        var stamp = SourceStamp.Read(image);
        token.ThrowIfCancellationRequested();
        var path = ResolveIndexed(image, token);
        if (path is null) return null;
        Interlocked.Increment(ref reads);
        return await ReadResolvedAsync(image, path, stamp, detector, token);
    }

    /// <summary>Reads an already indexed companion without scanning the directory again.</summary>
    public static async Task<PhotoFaceDetection?> ReadResolvedAsync(string image, string path, SourceStamp stamp,
        string detector, CancellationToken token)
    {
        var bytes = await ReadResolvedBytesAsync(image, path, token);
        var detection = ReadSnapshot(image, path, stamp, detector, bytes);
        if (detection is not null) VerifySource(detection);
        return detection;
    }

    /// <summary>Reads bounded companion bytes after checking that neither source is a link.</summary>
    public static async Task<byte[]> ReadResolvedBytesAsync(string image, string companion, CancellationToken token)
    {
        EnsureNoLinks(image, companion);
        return await XmpSidecarWriter.ReadBytesAsync(companion, token);
    }

    /// <summary>Reads face geometry from the same bounded byte snapshot used for metadata and hashing.</summary>
    public static PhotoFaceDetection? ReadSnapshot(string image, string path, SourceStamp stamp, string? detector, byte[] bytes)
    {
        try
        {
            if (bytes.Length > 4 * Metadata.XmpSidecarReader.MaximumCharacters)
                throw new InvalidDataException("Le fichier XMP dépasse la taille maximale.");
            var doc = XmpSidecarWriter.Parse(bytes, path);
            var resources = doc.Descendants(Rdf + "RDF").Single().Elements(Rdf + "Description")
                .Where(e => (string?)e.Attribute(Rdf + "about") is null or "").ToArray();
            var cache = ReadPayload(GetProperty(resources, Ic + "Detection"));
            var identity = (string?)cache?.Attribute("detector");
            if (cache is null || string.IsNullOrWhiteSpace(identity) || (string?)cache.Attribute("version") != "1" ||
                (detector is not null && identity != detector) || (long?)cache.Attribute("length") != stamp.Length ||
                (long?)cache.Attribute("modifiedUtcTicks") != stamp.ModifiedTicks) return null;
            var entries = cache.Elements().ToArray();
            uint width = (uint?)cache.Attribute("width") ?? 0, height = (uint?)cache.Attribute("height") ?? 0;
            int orientation = (int?)cache.Attribute("orientation") ?? 0;
            if ((string?)cache.Attribute("status") != "success" || width == 0 || height == 0 ||
                orientation is < 1 or > 8 || entries.Length > MaximumFaces ||
                (int?)cache.Attribute("count") != entries.Length ||
                entries.Select(Id).Distinct(StringComparer.Ordinal).Count() != entries.Length)
                throw new InvalidDataException("Cache de visages XMP invalide.");
            var occurrences = entries.Select(entry => new FaceOccurrence(Id(entry), ReadFace(entry))).ToArray();
            var detection = new PhotoFaceDetection(image, stamp, width, height, identity, occurrences)
            {
                Origin = FaceDetectionOrigin.Xmp,
                InferenceVersion = cache.Attribute("inferenceVersion") is { } version
                    ? Guid.ParseExact(version.Value, "N") : null
            };
            var regions = GetProperty(resources, Mwg + "Regions");
            if (entries.Length > 0) ValidateProjection(detection, orientation, entries, regions);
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
        token.ThrowIfCancellationRequested();
        // A restored result is a snapshot for display, never a request to recreate a companion.
        if (detection.Origin != FaceDetectionOrigin.Inference) return new(false, null);
        var image = Path.GetFullPath(detection.Path);
        var path = ResolveForWrite(image);
        if (detection.Width == 0 || detection.Height == 0 || string.IsNullOrWhiteSpace(detection.Detector) ||
            detection.Detector.Length > 1024 || detection.Faces.Count > MaximumFaces)
            throw new InvalidDataException("Résultat de détection hors des limites du cache XMP.");
        VerifySource(detection);
        int orientation;
        using (var original = File.OpenRead(image))
        {
            Interlocked.Increment(ref originalOpensForSave);
            orientation = PhotoOrientation.Read(original, Path.GetExtension(image));
        }
        ExifData? exif = null;
        if (!File.Exists(path))
        {
            var extension = Path.GetExtension(image).ToLowerInvariant();
            if (extension is ".jpg" or ".jpeg" or ".png") Interlocked.Increment(ref originalOpensForSave);
            exif = await new ImageFileFactory(new XmpSidecarWriter(appendExtension)).Open(image).ReadExifAsync(token);
        }
        var result = await XmpSidecarWriter.UpdateAsync(path, (resources, target, exists) =>
        {
            try { Merge(resources, target, detection, orientation); }
            catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
            {
                throw new InvalidDataException($"Régions XMP invalides : {path}", ex);
            }
            if (!exists) XmpSidecarWriter.AddInitialMetadata(target, exif);
        }, () =>
        {
            VerifySource(detection);
            if (!string.Equals(path, ResolveForWrite(image), StringComparison.Ordinal))
                throw new IOException($"Le compagnon XMP a changé : {image}");
        }, token);
        modified[image] = new(path);
        return result;
    }

    /// <summary>Indexes companions and claims once per physical folder for this treatment.</summary>
    private string? ResolveIndexed(string image, CancellationToken token)
    {
        var folder = Path.GetDirectoryName(image)!;
        var index = folders.GetOrAdd(folder, path => new(() => BuildIndex(path, token))).Value;
        token.ThrowIfCancellationRequested();
        var result = modified.GetValueOrDefault(image) ?? index.GetValueOrDefault(image);
        if (result?.Ambiguous is not null || result?.Alternative is not null)
            throw new InvalidDataException($"Compagnon XMP ambigu : {image}");
        return result?.Selected;
    }

    /// <summary>Snapshots filenames without touching image pixels or reading XMP content.</summary>
    private IReadOnlyDictionary<string, XmpCompanion> BuildIndex(string folder, CancellationToken token)
    {
        Interlocked.Increment(ref directoryScans);
        var files = new List<string>();
        foreach (var file in Directory.EnumerateFileSystemEntries(folder))
        {
            token.ThrowIfCancellationRequested();
            files.Add(file);
        }
        return XmpSidecarResolver.Index(files.Where(IsOriginal), files, appendExtension);
    }

    /// <summary>Revalidates the specific stem, append name and all matching original extensions before publishing.</summary>
    private string ResolveForWrite(string image)
    {
        var folder = Path.GetDirectoryName(image)!;
        if (ThumbnailProvidersConfiguration.Current.ContainsDirectory(folder))
            throw new IOException("Le répertoire configuré de miniatures est en lecture seule.");
        var stemName = Path.GetFileNameWithoutExtension(image);
        string pattern = stemName.IndexOfAny(['*', '?']) < 0 ? stemName + ".*" : "*";
        Interlocked.Increment(ref targetedScans);
        if (pattern == "*") Interlocked.Increment(ref directoryScans);
        var files = Directory.GetFileSystemEntries(folder, pattern, new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive, MatchType = MatchType.Simple, AttributesToSkip = 0, IgnoreInaccessible = false
        });
        string stem = XmpSidecarResolver.PathFor(image, false);
        var images = files.Where(p => IsOriginal(p) &&
            (string.Equals(XmpSidecarResolver.PathFor(p, false), stem, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(XmpSidecarResolver.PathFor(p, false), image + ".xmp", StringComparison.OrdinalIgnoreCase)))
            .Append(image).Distinct(StringComparer.Ordinal).ToArray();
        var resolution = XmpSidecarResolver.Index(images, files, appendExtension)[image];
        string configured = XmpSidecarResolver.PathFor(image, appendExtension);
        if (resolution.Ambiguous is not null || resolution.Alternative is not null ||
            (images.Count(p => string.Equals(XmpSidecarResolver.PathFor(p, false), configured, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(XmpSidecarResolver.PathFor(p, true), configured, StringComparison.OrdinalIgnoreCase)) > 1 ||
                resolution.Selected is { } selected && !string.Equals(selected, configured, StringComparison.Ordinal)))
            throw new InvalidDataException($"Compagnon XMP ambigu ou différent de la convention configurée : {image}");
        string path = resolution.Selected ?? configured;
        EnsureNoLinks(image, files.FirstOrDefault(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)));
        return path;
    }

    /// <summary>Checks path components and rejects source or companion symbolic links.</summary>
    private static void EnsureNoLinks(string image, string? companion)
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(image)!); dir is not null; dir = dir.Parent)
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"Lien interdit : {dir.FullName}");
        if (File.GetAttributes(image).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Lien interdit : {image}");
        if (companion is not null && File.GetAttributes(companion).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Lien interdit : {companion}");
    }

    /// <summary>Recognizes candidate original extensions without opening the files.</summary>
    private static bool IsOriginal(string path) => ImageSelection.ExtensionsForStateValidation.Contains(
        Path.GetExtension(path).TrimStart('.'), StringComparer.OrdinalIgnoreCase);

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
        var entries = photo.Occurrences.Select(WriteFace).ToArray();
        var next = new XElement("detection", new XAttribute("version", 1), new XAttribute("status", "success"),
            new XAttribute("length", photo.Stamp.Length), new XAttribute("modifiedUtcTicks", photo.Stamp.ModifiedTicks),
            new XAttribute("width", photo.Width), new XAttribute("height", photo.Height), new XAttribute("orientation", orientation),
            new XAttribute("detector", photo.Detector), new XAttribute("count", entries.Length), entries);
        if (photo.InferenceVersion is { } version) next.SetAttributeValue("inferenceVersion", version.ToString("N"));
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
            var oldEntries = previous?.Elements("face").ToDictionary(Id, StringComparer.Ordinal) ?? [];
            int previousOrientation = (int?)previous?.Attribute("orientation") ?? orientation;
            var keptIds = entries.Select(Id).ToHashSet(StringComparer.Ordinal);
            foreach (var item in bag.Elements(Rdf + "li").ToArray())
                if (OccurrenceId(item) is { } id && !keptIds.Contains(id) && IsReplaceable(item, resources, id) &&
                    oldEntries.TryGetValue(id, out var old) && Matches(Region(ReadFace(old), previousOrientation, id), item))
                    item.Remove();
            foreach (var (face, entry) in photo.Faces.Zip(entries))
            {
                var id = Id(entry);
                var existing = bag.Elements(Rdf + "li").Where(item => OccurrenceId(item) == id).Take(2).ToArray();
                var projected = Region(face, orientation, id);
                if (existing.Length == 0) bag.Add(projected);
                else if (existing is not [var item] || !Matches(projected, item))
                    throw new InvalidDataException($"Identifiant de région XMP déjà utilisé : {id}");
            }
        }
        if (property is null) target.Add(new XElement(Ic + "Detection", next.ToString(SaveOptions.DisableFormatting)));
        else property.Value = next.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Protects added annotations unless the publication explicitly owns the unchanged name.</summary>
    private static bool IsReplaceable(XElement item, IReadOnlyList<XElement> resources, string id)
    {
        var node = Resource(item);
        if (node.Attribute(Mwg + "Name") != null || node.Elements(Mwg + "Name").Any())
        {
            if (Previous(resources)?.Regions.GetValueOrDefault(id) is not { } expected ||
                Literal(node, Mwg + "Name") != expected) return false;
            node = new XElement(node);
            node.Attribute(Mwg + "Name")?.Remove();
            node.Elements(Mwg + "Name").Remove();
        }
        if (!HasOnly(node, Mwg + "Type", Mwg + "Area", Mwg + "Extensions") ||
            !EquivalentValue(node, new XElement(Mwg + "Type", "Face")) ||
            node.Element(Mwg + "Area") is not { } area || node.Element(Mwg + "Extensions") is not { } extensions)
            return false;
        return HasOnly(Resource(area), Area + "x", Area + "y", Area + "w", Area + "h", Area + "unit") &&
            HasOnly(Resource(extensions), Ic + "Occurrence") &&
            Resource(area).Elements().Concat(Resource(extensions).Elements()).Concat(node.Elements(Mwg + "Type")).All(e =>
                !e.HasElements && e.Attributes().All(a => a.IsNamespaceDeclaration));
    }

    /// <summary>Recognizes resource fields without discarding attributes from other applications.</summary>
    private static bool HasOnly(XElement resource, params XName[] names) =>
        resource.Elements().All(e => names.Contains(e.Name)) &&
        resource.Attributes().All(a => a.IsNamespaceDeclaration || a.Name == Rdf + "parseType" || names.Contains(a.Name));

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

    /// <summary>Serializes one occurrence, preserving its previously assigned identifier.</summary>
    private static XElement WriteFace(FaceOccurrence occurrence)
    {
        var face = occurrence.Face;
        var id = occurrence.Id;
        var rect = face.Rectangle;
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
        regions = Resource(regions);
        var actual = regions.Elements(Mwg + "AppliedToDimensions").Take(2).ToArray();
        var lists = regions.Elements(Mwg + "RegionList").Take(2).ToArray();
        if (actual.Length != 1 || lists.Length != 1 || !dimensions.Elements().All(value =>
            EquivalentValue(Resource(actual[0]), value)) ||
            lists[0].Elements().Take(2).ToArray() is not [var bag] || bag.Name != Rdf + "Bag")
            throw new InvalidDataException("Dimensions ou liste de régions MWG incompatibles.");
        return bag;
    }

    /// <summary>Verifies that each private occurrence still projects onto exactly one owned MWG region.</summary>
    private static void ValidateProjection(PhotoFaceDetection photo, int orientation, XElement[] entries, XElement? regions)
    {
        if (regions is null) throw new InvalidDataException("Projection MWG absente.");
        var bag = RegionBag(regions, StoredDimensions(photo, orientation));
        var owned = bag.Elements(Rdf + "li").ToLookup(OccurrenceId, StringComparer.Ordinal);
        foreach (var (face, entry) in photo.Faces.Zip(entries))
        {
            var id = Id(entry);
            if (owned[id].Take(2).ToArray() is not [var item] ||
                !Matches(Region(face, orientation, id), item))
                throw new InvalidDataException("Projection MWG incohérente avec le cache de visages.");
        }
    }

    /// <summary>Unwraps expanded RDF structures without accepting mixed or competing resource nodes.</summary>
    private static XElement Resource(XElement element)
    {
        if (element.Elements(Rdf + "Description").FirstOrDefault() is not { } nested) return element;
        if (element.Elements().Take(2).Count() != 1 ||
            element.Attributes().Any(a => !a.IsNamespaceDeclaration))
            throw new InvalidDataException("Structure RDF MWG ambiguë.");
        return nested;
    }

    /// <summary>Returns the private ownership marker from compact or expanded RDF.</summary>
    private static string? OccurrenceId(XElement item)
    {
        var extensions = Resource(item).Elements(Mwg + "Extensions").Take(2).ToArray();
        if (extensions.Length == 0) return null;
        if (extensions is not [var extension]) throw new InvalidDataException("Extensions MWG ambiguës.");
        var node = Resource(extension);
        var ids = node.Elements(Ic + "Occurrence").Select(e => e.Value)
            .Concat(node.Attributes(Ic + "Occurrence").Select(a => a.Value)).Take(2).ToArray();
        if (ids.Length > 1) throw new InvalidDataException("Identifiant de région XMP ambigu.");
        return ids.SingleOrDefault();
    }

    /// <summary>Checks that a named or anonymous resource still represents the projected occurrence.</summary>
    private static bool Matches(XElement expected, XElement item)
    {
        var node = Resource(item);
        return node.Elements(Mwg + "Area").Take(2).ToArray() is [var projected] &&
            EquivalentValue(node, expected.Element(Mwg + "Type")!) &&
            SameArea(expected.Element(Mwg + "Area")!, projected);
    }

    /// <summary>Compares normalized geometry independently of RDF whitespace or namespace prefixes.</summary>
    private static bool SameArea(XElement expected, XElement? actual) =>
        actual is not null && expected.Elements().All(value =>
            EquivalentValue(Resource(actual), value));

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
