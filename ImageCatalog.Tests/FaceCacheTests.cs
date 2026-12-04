using System.Xml.Linq;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageMagick;

namespace ImageCatalog.Tests;

/// <summary>Exercises anonymous XMP persistence through its public reader and shared writer.</summary>
internal static class FaceCacheTests
{
    /// <summary>Checks orientation, exact geometry, lazy inference, semantic merges and write safeguards.</summary>
    internal static async Task RunAsync(string root, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "face-xmp")).FullName;
        var cache = new XmpFaceCache();
        var writer = new XmpSidecarWriter();
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace mwg = "http://www.metadataworkinggroup.com/schemas/regions/";
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace area = "http://ns.adobe.com/xmp/sType/Area#";
        XNamespace own = "https://warny.github.io/ImageCatalog/ns/faces/1.0/";
        (double X, double Y)[] centers =
            [(.25, .375), (.75, .375), (.75, .625), (.25, .625), (.375, .25), (.375, .75), (.625, .75), (.625, .25)];
        var point = new FacePoint(.25f, .375f);
        var face = new DetectedFace(new(.125f, .25f, .25f, .25f), .875f, new(point, point, point, point, point));
        for (ushort orientation = 1; orientation <= 8; orientation++)
        {
            string photo = Path.Combine(folder, $"orientation-{orientation}.jpg");
            using (var image = new MagickImage(MagickColors.White, 80, 40))
            {
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Orientation, orientation);
                exif.SetValue(ExifTag.Model, "Cache camera");
                image.SetProfile(exif);
                image.Orientation = (Orientation)orientation;
                image.Write(photo, MagickFormat.Jpeg);
            }
            var detection = new PhotoFaceDetection(photo, SourceStamp.Read(photo), orientation >= 5 ? 40u : 80u,
                orientation >= 5 ? 80u : 40u, "test-model", [face]);
            var saved = await cache.SaveAsync(detection, default);
            string sidecar = writer.GetPath(photo);
            var xmp = XDocument.Load(sidecar);
            var center = xmp.Descendants(mwg + "Area").Single();
            assert(saved.Changed && ((double)center.Element(area + "x")!, (double)center.Element(area + "y")!) ==
                centers[orientation - 1], $"MWG center is in stored coordinates for orientation {orientation}");
            var restored = await cache.ReadAsync(photo, "test-model", default);
            assert(restored?.Faces.Single() == face && restored.Width == detection.Width && restored.Height == detection.Height,
                "The private XMP cache round-trips oriented geometry, confidence and landmarks");
            assert(!(await cache.SaveAsync(detection, default)).Changed && !xmp.Descendants(dc + "title").Any(),
                "Repeated face saves are byte-stable and do not fabricate semantic metadata");
            using var lazy = new CachedFaceDetector<NeverDetector>(cache, "test-model", () => throw new InvalidOperationException());
            assert((await lazy.DetectAsync(photo, default)).Faces.Single() == face && lazy.Reused == 1 && lazy.Inferred == 0,
                "An XMP hit avoids creating the detector");
            if (orientation != 1) continue;

            XNamespace tiff = "http://ns.adobe.com/tiff/1.0/";
            await writer.EnsureAsync(photo, new("Titre", "Description", ["chat", "rue", "portrait"]), null, default);
            xmp = XDocument.Load(sidecar);
            assert(xmp.Descendants(dc + "title").Single().Value == "Titre" &&
                xmp.Descendants(tiff + "Model").Single().Value == "Cache camera" &&
                (await cache.ReadAsync(photo, "test-model", default))?.Faces.Single() == face,
                "Semantic writes preserve regions and EXIF initialized by a face-only XMP");
            var ownedRegion = xmp.Descendants(mwg + "RegionList").Single().Element(rdf + "Bag")!.Elements(rdf + "li").Single();
            ownedRegion.Add(new XElement(mwg + "Name", "Annotation manuelle"));
            ownedRegion.Parent!.Add(new XElement(rdf + "li", new XAttribute(rdf + "parseType", "Resource"),
                new XElement(mwg + "Type", "Pet")));
            xmp.Save(sidecar);
            await cache.SaveAsync(detection with { Faces = [] }, default);
            xmp = XDocument.Load(sidecar);
            assert(xmp.Descendants(mwg + "Name").Single().Value == "Annotation manuelle" &&
                xmp.Descendants(mwg + "Type").Any(type => type.Value == "Pet") &&
                (await cache.ReadAsync(photo, "test-model", default))?.Faces.Count == 0,
                "An empty detection remains reusable and preserves names and third-party regions");
            assert(await cache.ReadAsync(photo, "other-model", default) is null, "Detector identity invalidates the cache");
            File.SetLastWriteTimeUtc(photo, File.GetLastWriteTimeUtc(photo).AddSeconds(10));
            assert(await cache.ReadAsync(photo, "test-model", default) is null, "An original stamp change invalidates the cache");
            await File.WriteAllTextAsync(sidecar, "<broken");
            try
            {
                await cache.SaveAsync(detection with { Stamp = SourceStamp.Read(photo) }, default);
                assert(false, "Malformed XMP must be rejected");
            }
            catch (System.Xml.XmlException)
            {
                assert(await File.ReadAllTextAsync(sidecar) == "<broken", "Malformed XMP is preserved byte for byte");
            }

            xmp.Descendants(own + "Detection").Single().Value = """<detection version="2"/>""";
            xmp.Save(sidecar);
            try
            {
                await cache.SaveAsync(detection with { Stamp = SourceStamp.Read(photo) }, default);
                assert(false, "Unknown cache schema must be rejected");
            }
            catch (InvalidDataException)
            {
                assert(XDocument.Load(sidecar).Descendants(own + "Detection").Single().Value.Contains("version=\"2\""),
                    "Unknown cache schema is preserved");
            }
        }
        var concurrent = Path.Combine(folder, "concurrent.jpg");
        File.Copy(Path.Combine(folder, "orientation-2.jpg"), concurrent);
        var concurrentDetection = new PhotoFaceDetection(concurrent, SourceStamp.Read(concurrent), 80, 40, "test-model", [face]);
        await Task.WhenAll(cache.SaveAsync(concurrentDetection, default),
            writer.EnsureAsync(concurrent, new("Concurrent", "Description", ["chat", "rue", "portrait"]), null, default));
        var concurrentPath = writer.GetPath(concurrent);
        byte[] previous = await File.ReadAllBytesAsync(concurrentPath);
        assert((await cache.ReadAsync(concurrent, "test-model", default))?.Faces.Single() == face &&
            XDocument.Load(concurrentPath).Descendants(dc + "title").Single().Value == "Concurrent",
            "Concurrent face and semantic writes retain both payloads");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try
        {
            await cache.SaveAsync(concurrentDetection with { Faces = [] }, cancel.Token);
            assert(false, "Cancelled cache save must not publish");
        }
        catch (OperationCanceledException)
        {
            assert((await File.ReadAllBytesAsync(concurrentPath)).SequenceEqual(previous),
                "Cancellation preserves the previous XMP bytes");
        }

        var original = Path.Combine(folder, "collision.jpg");
        File.Copy(Path.Combine(folder, "orientation-2.jpg"), original);
        File.Copy(original, Path.Combine(folder, "collision.png"));
        try
        {
            await cache.SaveAsync(new(original, SourceStamp.Read(original), 80, 40, "test-model", []), default);
            assert(false, "Excluded sibling still claims the stem path");
        }
        catch (InvalidDataException)
        {
            assert(!File.Exists(writer.GetPath(original)), "A competing original blocks writing even outside the selection");
        }
    }

    /// <summary>Represents a detector that must never be reached on a cache hit.</summary>
    private sealed class NeverDetector : IFaceDetector, IDisposable
    {
        /// <inheritdoc />
        public Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token) => throw new InvalidOperationException();

        /// <inheritdoc />
        public void Dispose() { }
    }
}
