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
            var detection = PhotoFaceDetection.FromInference(photo, SourceStamp.Read(photo), orientation >= 5 ? 40u : 80u,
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
            var catalog = Guid.NewGuid();
            var link = new XmpIdentity("Ada", detection.Occurrences.Single().Id, Guid.NewGuid(), Guid.NewGuid());
            await cache.SyncNamesAsync(catalog, photo, detection.Stamp, orientation, detection, [link], false, false, new(), () => { }, default);
            var namedRegion = XDocument.Load(sidecar);
            assert(namedRegion.Descendants(mwg + "Name").Single().Value == "Ada" &&
                (await cache.ReadAsync(photo, "test-model", default))?.Occurrences.Single().Id == link.Occurrence,
                $"Named region matches persistent identity and geometry for orientation {orientation}");
            var prior = File.ReadAllBytes(sidecar);
            await cache.SyncNamesAsync(catalog, photo, detection.Stamp, orientation, detection, [link], false, false,
                new(), () => { }, default, publicIds: true);
            var input = await cache.CaptureAsync(photo, "fixture", default);
            var preview = await cache.PreviewAsync(input, default);
            using (var raster = new MagickImage(preview.Bytes))
                assert(raster.Width == preview.Width && raster.Height == preview.Height &&
                    preview.Width == (orientation >= 5 ? 256 : 512) && preview.Height == (orientation >= 5 ? 512 : 256) &&
                    input.Faces.Single().Region == face.Rectangle, $"Complete oriented reference preview {orientation}");
            File.WriteAllBytes(sidecar, prior);
            if (orientation != 1)
            {
                await cache.SaveAsync(PhotoFaceDetection.FromInference(photo, detection.Stamp, detection.Width, detection.Height, "test-model", [face]), default);
                assert(XDocument.Load(sidecar).Descendants(mwg + "Name").Single().Value == "Ada" &&
                    (await cache.ReadAsync(photo, "test-model", default))?.Occurrences.Single().Id != link.Occurrence,
                    "Detection preserves managed names without transferring them to the new occurrence");
                await cache.SyncNamesAsync(catalog, photo, detection.Stamp, orientation, null, [], false, false, new(), () => { }, default);
                assert(!XDocument.Load(sidecar).Descendants(mwg + "Name").Any(), "Owner reconciliation removes obsolete managed regions");
                continue;
            }
            await cache.SyncNamesAsync(catalog, photo, detection.Stamp, orientation, detection, [], false, false, new(), () => { }, default);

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
            XNamespace third = "urn:fixture:annotations";
            XNamespace iptc = "http://iptc.org/std/Iptc4xmpExt/2008-02-29/";
            var named = new XElement(ownedRegion);
            xmp.Descendants(rdf + "Description").First().Add(new XElement(iptc + "ImageRegion",
                new XElement(rdf + "Bag", new XElement(rdf + "li", new XElement(third + "annotation", "à préserver")))));
            var dimensionNode = xmp.Descendants(mwg + "AppliedToDimensions").Single();
            var compact = new XElement(rdf + "Description", dimensionNode.Elements()
                .Select(element => new XAttribute(element.Name, element.Value)));
            dimensionNode.RemoveAttributes();
            dimensionNode.ReplaceNodes(compact);
            xmp.Save(sidecar);
            var priorIds = restored!.Occurrences.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            for (int repeat = 0; repeat < 3; repeat++)
            {
                var fresh = PhotoFaceDetection.FromInference(photo, detection.Stamp, 80, 40, "test-model", [face]);
                await cache.SaveAsync(fresh, default);
                var fromDisk = await cache.ReadAsync(photo, "test-model", default);
                var occurrence = fromDisk!.Occurrences.Single();
                assert(priorIds.Add(occurrence.Id) && fromDisk.Origin == FaceDetectionOrigin.Xmp,
                    "A fresh inference receives a new identity even at the same geometry");
                var current = XDocument.Load(sidecar);
                var bag = current.Descendants(mwg + "RegionList").Single().Element(rdf + "Bag")!;
                assert(bag.Elements().Count() == 3 && XNode.DeepEquals(named, bag.Elements().First()) &&
                    current.Descendants(iptc + "ImageRegion").Single().Value == "à préserver",
                    "Named, IPTC and foreign regions survive without accumulating anonymous regions");
                if (repeat == 0)
                {
                    var areaElement = bag.Elements().Last().Element(mwg + "Area")!;
                    var packedArea = new XElement(rdf + "Description", areaElement.Elements()
                        .Select(e => new XAttribute(e.Name, e.Value)));
                    areaElement.RemoveAttributes();
                    areaElement.ReplaceNodes(packedArea);
                    current.Save(sidecar);
                    fromDisk = await cache.ReadAsync(photo, "test-model", default);
                    assert(fromDisk?.Occurrences.Single().Id == occurrence.Id, "Compact expanded RDF keeps the same occurrence");
                }
                int backups = Directory.GetFiles(folder, Path.GetFileName(sidecar) + ".*.bak").Length;
                assert(!(await cache.SaveAsync(fromDisk!, default)).Changed &&
                    Directory.GetFiles(folder, Path.GetFileName(sidecar) + ".*.bak").Length == backups,
                    "Restored saves are byte-stable and emit no backup");
            }
            var movedFolder = Directory.CreateDirectory(Path.Combine(folder, "moved")).FullName;
            var moved = Path.Combine(movedFolder, "renamed.jpg");
            File.Copy(photo, moved);
            File.SetLastWriteTimeUtc(moved, File.GetLastWriteTimeUtc(photo));
            File.Copy(sidecar, Path.ChangeExtension(moved, ".xmp"));
            assert((await cache.ReadAsync(moved, "test-model", default))?.Occurrences.Single().Id ==
                (await cache.ReadAsync(photo, "test-model", default))?.Occurrences.Single().Id,
                "Moving the original and companion together preserves the occurrence");
            await cache.SaveAsync(detection with { Occurrences = [] }, default);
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
        await CheckStableOccurrencesAsync(folder, face, assert);
        await CheckDirectoryResolutionAsync(folder, assert);
        await CheckPortraitsAsync(folder, face, assert);

        var concurrent = Path.Combine(folder, "concurrent.jpg");
        File.Copy(Path.Combine(folder, "orientation-2.jpg"), concurrent);
        var concurrentDetection = PhotoFaceDetection.FromInference(concurrent, SourceStamp.Read(concurrent), 80, 40, "test-model", [face]);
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
            await cache.SaveAsync(concurrentDetection with { Occurrences = [] }, cancel.Token);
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

    /// <summary>Checks reconstruction and rejects stale writes from a disk snapshot.</summary>
    private static async Task CheckStableOccurrencesAsync(string folder, DetectedFace first, Action<bool, string> assert)
    {
        var path = Path.Combine(folder, "occurrences.jpg");
        File.Copy(Path.Combine(folder, "orientation-2.jpg"), path);
        var sidecar = Path.ChangeExtension(path, ".xmp");
        var stamp = SourceStamp.Read(path);
        var second = new DetectedFace(new(.5f, .5f, .25f, .25f), .5f);
        const string legacyId = "0-0.125-0.25-0.25-0.25";
        FaceOccurrence[] source = [new(legacyId, first), new("second", second)];
        var initial = new PhotoFaceDetection(path, stamp, 80, 40, "test-model", source);
        source[0] = source[1];
        assert(initial.Occurrences[0].Id == legacyId && initial.Faces[0] == first, "A mutable input cannot change the detection");
        try { _ = initial with { Occurrences = [source[0], source[1]] }; assert(false, "Reject duplicate identities"); }
        catch (ArgumentException) { assert(true, "Duplicate identities are rejected at the contract boundary"); }
        foreach (string invalid in (string[])["", " ", "broken/id", new string('x', 129)])
        {
            try { _ = new FaceOccurrence(invalid, first); assert(false, "Reject invalid occurrence identity"); }
            catch (ArgumentException) { assert(true, "Invalid occurrence identity is rejected"); }
        }
        var empty = initial with { Occurrences = [] };
        assert(empty.Occurrences.Count == 0 && empty.Faces.Count == 0, "Empty results have one consistent representation");

        var cache = new XmpFaceCache();
        await cache.SaveAsync(initial, default);
        var reordered = initial with
        {
            Occurrences = initial.Occurrences.Reverse().Select(item => new FaceOccurrence(item.Id,
                new DetectedFace(item.Face.Rectangle, item.Face.Confidence, item.Face.Landmarks))).ToArray()
        };
        await cache.SaveAsync(reordered, default);
        var read = (await cache.ReadAsync(path, "test-model", default))!;
        assert(read.Occurrences.SequenceEqual(reordered.Occurrences) && read.Faces.SequenceEqual(reordered.Faces),
            "Rebuilt and reordered face objects retain their IDs, including legacy IDs");

        var writer = new XmpSidecarWriter();
        await writer.EnsureAsync(path, new("Titre", "Description", ["chat", "rue", "portrait"]), null, default);
        var before = File.ReadAllText(sidecar);
        var targeted = cache.TargetedScans;
        var opens = cache.OriginalOpensForSave;
        var backups = Directory.GetFiles(folder, Path.GetFileName(sidecar) + ".*.bak").Length;
        assert(!(await cache.SaveAsync(read, default)).Changed && File.ReadAllText(sidecar) == before,
            "An unchanged restored detection does not rewrite independent semantic edits");
        XNamespace mwg = "http://www.metadataworkinggroup.com/schemas/regions/";
        XNamespace area = "http://ns.adobe.com/xmp/sType/Area#";
        var modified = XDocument.Load(sidecar);
        modified.Descendants(mwg + "Area").First().Element(area + "x")!.Value = "0.66";
        modified.Descendants(mwg + "Area").Last().Parent!.Remove();
        modified.Save(sidecar);
        before = File.ReadAllText(sidecar);
        assert(!(await cache.SaveAsync(read, default)).Changed && File.ReadAllText(sidecar) == before,
            "A stale snapshot cannot restore a region the user moved or deleted");
        File.Delete(sidecar);
        assert(!(await cache.SaveAsync(read, default)).Changed && !File.Exists(sidecar),
            "A stale snapshot cannot recreate a deleted sidecar");
        await new XmpFaceCache(appendExtension: true).SaveAsync(initial, default);
        var append = path + ".xmp";
        before = File.ReadAllText(append);
        assert(!(await cache.SaveAsync(read, default)).Changed && !File.Exists(sidecar) && File.ReadAllText(append) == before,
            "A stale snapshot cannot create a competing stem companion");
        File.Delete(append);

        var fresh = PhotoFaceDetection.FromInference(path, stamp, 80, 40, "test-model", [first, second]);
        await new XmpFaceCache().SaveAsync(fresh, default);
        before = File.ReadAllText(sidecar);
        assert(!(await cache.SaveAsync(read, default)).Changed && File.ReadAllText(sidecar) == before &&
            !fresh.Occurrences.Select(item => item.Id).Intersect(read.Occurrences.Select(item => item.Id)).Any(),
            "A stale snapshot cannot overwrite the identifiers of a new inference");
        File.Copy(sidecar, append);
        assert(!(await cache.SaveAsync(read, default)).Changed && File.ReadAllText(sidecar) == before &&
            File.ReadAllText(append) == before, "A stale snapshot leaves both competing companions untouched");
        assert(cache.TargetedScans == targeted && cache.OriginalOpensForSave == opens &&
            Directory.GetFiles(folder, Path.GetFileName(sidecar) + ".*.bak").Length == backups,
            "Restored detections cause no targeted scans, original opens or backups");
    }

    /// <summary>Verifies scale and revalidation when the directory changes after a read snapshot.</summary>
    private static async Task CheckDirectoryResolutionAsync(string folder, Action<bool, string> assert)
    {
        foreach (int count in (int[])[100, 500])
        {
            var directory = Directory.CreateDirectory(Path.Combine(folder, $"scale-{count}")).FullName;
            var paths = Enumerable.Range(0, count).Select(i => Path.Combine(directory, $"p{i}.jpg")).ToArray();
            foreach (var path in paths) File.WriteAllText(path, "fixture");
            var cache = new XmpFaceCache();
            await Task.WhenAll(paths.Select(path => cache.ReadAsync(path, "test-model", default)));
            assert(cache.DirectoryScans == 1 && cache.TargetedScans == 0, $"Only one initial scan for {count} photographs");
            string photo = paths[0];
            string sidecar = Path.ChangeExtension(photo, ".xmp");
            File.Copy(Path.Combine(folder, "orientation-2.jpg"), photo, overwrite: true);
            var detection = new PhotoFaceDetection(photo, SourceStamp.Read(photo), 80, 40, "test-model", []);
            var otherNaming = new XmpFaceCache(appendExtension: true);
            await otherNaming.SaveAsync(detection, default);
            try
            {
                await cache.SaveAsync(detection, default);
                assert(false, "An append companion created after initial indexing must block stem writes");
            }
            catch (InvalidDataException) { assert(!File.Exists(sidecar), "Companion naming is revalidated before writing"); }
            File.Delete(photo + ".xmp");
            File.Copy(photo, Path.ChangeExtension(photo, ".png"));
            try
            {
                await cache.SaveAsync(detection, default);
                assert(false, "A new competing original must block the write");
            }
            catch (InvalidDataException) { assert(!File.Exists(sidecar), "New originals are checked after indexing"); }
            var child = Directory.CreateDirectory(Path.Combine(directory, "child")).FullName;
            string childPhoto = Path.Combine(child, "child.jpg");
            File.Copy(photo, childPhoto);
            await cache.ReadAsync(childPhoto, "test-model", default);
            assert(cache.DirectoryScans == 2, "A recursive run indexes each physical directory once");
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try { await cache.ReadAsync(childPhoto, "test-model", cancel.Token); assert(false, "Cancelled cache read should stop"); }
            catch (OperationCanceledException) { assert(cache.DirectoryScans == 2, "Cancellation avoids directory work"); }
        }
    }

    /// <summary>Checks exact crops and a single source decode for a group of identified portraits.</summary>
    private static async Task CheckPortraitsAsync(string folder, DetectedFace first, Action<bool, string> assert)
    {
        var path = Path.Combine(folder, "orientation-6.jpg");
        var second = new DetectedFace(new(.55f, .55f, .4f, .4f), .75f);
        FaceOccurrence[] group = [new("first", first), new("second", second)];
        var photo = new PhotoFaceDetection(path, SourceStamp.Read(path), 40, 80, "test-model", group);
        int decodes = 0;
        var extractor = new ImageCatalog.Faces.FacePreviewExtractor(_ => decodes++);
        var batch = await extractor.ExtractBatchAsync(photo, group, default);
        assert(decodes == 1 && batch.Select(item => item.OccurrenceId).SequenceEqual(group.Select(item => item.Id)),
            "A portrait batch opens one original and preserves occurrence identifiers and order");
        for (int i = 0; i < group.Length; i++)
        {
            var individual = await extractor.ExtractAsync(photo, group[i].Face, default);
            assert(batch[i].Png.SequenceEqual(individual), "Batch and individual crops use identical pixels and orientation");
        }
        foreach (var invalid in new IReadOnlyList<FaceOccurrence>[]
        {
            [group[0], group[0]], [new("foreign", first)], [new(group[0].Id, second)]
        })
        {
            try { await extractor.ExtractBatchAsync(photo, invalid, default); assert(false, "Reject an incompatible batch"); }
            catch (ArgumentException) { assert(decodes == 3, "Incompatible requests are rejected before opening the original"); }
        }
        var oversized = Enumerable.Range(0, ImageCatalog.Faces.FacePreviewExtractor.MaximumBatchPortraits + 1)
            .Select(i => new FaceOccurrence($"portrait-{i}", first)).ToArray();
        try { await extractor.ExtractBatchAsync(photo, oversized, default); assert(false, "Reject an oversized batch"); }
        catch (ArgumentOutOfRangeException) { assert(decodes == 3, "The portrait limit applies before any image I/O"); }
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try { await extractor.ExtractBatchAsync(photo, group, cancel.Token); assert(false, "Cancelled crop should stop"); }
        catch (OperationCanceledException) { assert(decodes == 3, "Cancelled crop does not reopen the original"); }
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
