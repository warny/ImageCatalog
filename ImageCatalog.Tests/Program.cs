/// <summary>
/// ImageCatalog.Tests provides unit and integration tests for the ImageCatalog library.
/// It validates image file handling, XMP sidecar metadata, catalog pipeline processing,
/// state persistence, failure scenarios, and simulated HTTP communication with Ollama.
/// </summary>
using System.Security.Cryptography;
using System.Xml.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Ollama;
using ImageMagick;

if (args is ["--benchmark-references", var referenceCount])
{
    await ImageCatalog.Tests.ReferenceSeriesTests.MeasureAsync(int.Parse(referenceCount));
    return;
}

if (args is ["--reference-fixture", var outputFolder])
{
    string directory = Path.GetFullPath(outputFolder);
    if (Directory.Exists(directory)) throw new IOException("Choisir un nouveau répertoire.");
    Directory.CreateDirectory(directory);
    string image = Path.Combine(directory, "fixture.jpg");
    using (var frame = new MagickImage(MagickColors.White, 800, 400)) frame.Write(image);
    var stamp = SourceStamp.Read(image);
    var detection = PhotoFaceDetection.FromInference(image, stamp, 800, 400, "synthetic",
        [new(new(.01f, .1f, .2f, .4f), .9f)]);
    var cache = new XmpFaceCache();
    await cache.SyncNamesAsync(Guid.NewGuid(), image, stamp, 1, detection,
        [new("Élodie", detection.Occurrences.Single().Id, Guid.NewGuid(), Guid.NewGuid()),
         new("Élodie", null, Guid.NewGuid(), Guid.NewGuid())], false, false, new(), () => { }, default, publicIds: true);
    var transport = new FakeHandler("[IC_F1] joue");
    using var http = new HttpClient(transport) { BaseAddress = new Uri("http://localhost/") };
    await cache.ProcessReferencesAsync(image, new OllamaClient(http, "test"), "test", "", default);
    var timer = System.Diagnostics.Stopwatch.StartNew();
    for (int i = 0; i < 100; i++)
        if ((await cache.ProcessReferencesAsync(image, null, "", "", default)).Changed) throw new Exception("Unexpected rewrite");
    Console.WriteLine($"100 resolutions: {timer.Elapsed.TotalMilliseconds:F1} ms, HTTP calls including initial analysis: {transport.Calls}");
    return;
}

if (args is ["--benchmark-xmp-hashes", var hashFolder])
{
    await ImageCatalog.Tests.PeopleXmpTests.MeasureContentAsync(hashFolder);
    return;
}

if (args is ["--benchmark-people-xmp", var destination])
{
    foreach (int count in (int[])[100, 500, 1000])
        await ImageCatalog.Tests.PeopleXmpTests.RunAsync(destination, (ok, message) => { if (!ok) throw new InvalidOperationException(message); }, count);
    return;
}

if (args is ["--verify-local-sface", _] or ["--verify-local-sface", _, "--warnings"])
{
    Environment.ExitCode = await ImageCatalog.Tests.SFaceDiagnostic.RunAsync(args[1], warnings: args.Length == 3);
    return;
}

if (args is ["--face-resolution-study", var studyDirectory])
{
    await ImageCatalog.Tests.FaceTests.StudyResolutionAsync(studyDirectory);
    return;
}

if (args is ["--face-benchmark", var sampleDirectory, var edge, var workers])
{
    await ImageCatalog.Tests.FaceTests.BenchmarkAsync(sampleDirectory, int.Parse(edge), int.Parse(workers));
    return;
}

if (args is ["--face-cache-benchmark", var sampleSize])
{
    await ImageCatalog.Tests.FaceCacheBenchmark.RunAsync(int.Parse(sampleSize));
    return;
}

if (args is ["--face-cache-benchmark", var reuseSample, "--reuse-with-save-only"])
{
    await ImageCatalog.Tests.FaceCacheBenchmark.RunAsync(int.Parse(reuseSample), reuseOnly: true);
    return;
}

if (args is ["--people-workspace-benchmark"] or ["--people-workspace-benchmark", "--large-only"])
{
    await ImageCatalog.Tests.PeopleWorkspaceBenchmark.RunAsync(largeOnly: args.Length == 2);
    return;
}

if (args is ["--identity-benchmark"])
{
    ImageCatalog.Tests.PersonGroupingBenchmark.Run(true);
    return;
}

if (args is ["--consolidation-benchmark"])
{
    ImageCatalog.Tests.PersonGroupingBenchmark.Run(pairs: true);
    return;
}

if (args is ["--person-grouping-benchmark"])
{
    ImageCatalog.Tests.PersonGroupingBenchmark.Run();
    return;
}

if (args is ["--face-similarity-benchmark"])
{
    ImageCatalog.Tests.FaceSimilarityBenchmark.Run();
    return;
}

if (args is ["--incremental-recognition-benchmark"])
{
    ImageCatalog.Tests.IncrementalRecognitionBenchmark.Run();
    return;
}

if (args is ["--recognition-catalog-benchmark"])
{
    ImageCatalog.Tests.RecognitionCatalogBenchmark.Run();
    return;
}

if (args is ["--photo-catalog-benchmark"])
{
    await ImageCatalog.Tests.PhotoCatalogBenchmark.RunAsync();
    return;
}

if (args is ["--exit-during-write", var folder])
{
    await ImageCatalog.Tests.RecoveryTests.ExitDuringWriteAsync(folder);
    return;
}

/// <summary>
/// Main test program that orchestrates comprehensive tests for the ImageCatalog system.
/// Sets up temporary directories, executes test scenarios, and verifies results.
/// </summary>
var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "imagecatalog-tests-" + Guid.NewGuid());
Directory.CreateDirectory(root);
int checks = 0;
/// <summary>
/// Asserts a boolean condition, throws an exception if false, and increments the check counter.
/// Used throughout the test suite to verify assertions.
/// </summary>
/// <param name="ok">The condition to verify.</param>
/// <param name="message">Error message if assertion fails.</param>
void Assert(bool ok, string message) { if (!ok) throw new Exception(message); checks++; }
try
{
    if (args is ["--bench-r8"]) { ImageCatalog.Tests.SearchTests.Run(root, Assert, true); return; }
    if (args is not ["--r7"]) ImageCatalog.Tests.SearchTests.Run(root, Assert, false);
    if (args is not ["--r7"]) await ImageCatalog.Tests.SearchTests.MetadataAsync(root, Assert);
    if (args is not ["--r7"]) await ImageCatalog.Tests.SearchTests.UnreadableCompanionAsync(root, Assert);
    if (args is ["--r8"]) { Console.WriteLine($"PASS R8 {checks}"); return; }
    await ImageCatalog.Tests.ManualEditorTests.RunAsync(root, Assert);
    await ImageCatalog.Tests.EditorialReviewTests.RunAsync(root, Assert);
    if (args is ["--r7"]) { Console.WriteLine($"PASS R7 {checks}"); return; }
    ImageCatalog.Tests.PipelineComponentTests.Run(Assert);
    await ImageCatalog.Tests.EnrichmentTests.RunAsync(root, Assert);
    await ImageCatalog.Tests.ConversationTests.RunAsync(Assert);
    await ImageCatalog.Tests.ChatClientTests.RunAsync(Assert);
    await ImageCatalog.Tests.ReferenceSeriesTests.RunAsync(root, Assert);
    /// <summary>
    /// XmpSidecarWriter handles the creation and modification of XMP sidecar files for metadata storage.
    /// </summary>
    var writer = new XmpSidecarWriter();
    /// <summary>
    /// ImageFileFactory creates image files and manages preview generation, file operations, and metadata handling.
    /// </summary>
    var factory = new ImageFileFactory(writer);
    /// <summary>
    /// PhotoText represents text-based metadata including a title, description, and keywords list.
    /// Used to describe images through natural language text.
    /// </summary>
    /// <param name="title">Image title or subject.</param>
    /// <param name="description">Detailed description of the image content.</param>
    /// <param name="keywords">Array of keywords for indexing and searchability.</param>
    var text = new PhotoText("Un paysage", "Arbres et ciel.", ["arbre", "ciel", "paysage"]);
    var paths = new List<string>();
    foreach (var ext in new[] { "jpg", "png", "gif", "bmp" })
    {
        /// <summary>
        /// Test scenario: Creates image files with various formats, generates previews, writes metadata, and verifies integrity.
        /// Tests preview resolution, metadata preservation, sidecar file creation, and XML validation.
        /// </summary>
        var path = System.IO.Path.Combine(root, "photo-" + ext + "." + ext);
        using (var image = new MagickImage(MagickColors.SkyBlue, 800, 400)) await image.WriteAsync(path);
        paths.Add(path);
        /// <summary>
        /// Computes SHA256 hash of byte data for content comparison and integrity verification.
        /// </summary>
        /// <param name="data">Byte array to hash.</param>
        var before = SHA256.HashData(await File.ReadAllBytesAsync(path));
        var preview = await factory.Open(path).OpenPreviewAsync(default);
        using var decoded = new MagickImage(preview);
        Assert(decoded.Width == 512 && decoded.Height == 512, ext + " preview dimensions");
        await factory.Open(path).WriteMetadataAsync(text, null, default);
        var after = SHA256.HashData(await File.ReadAllBytesAsync(path));
        Assert(before.SequenceEqual(after), ext + " original changed");
        Assert(File.Exists(writer.GetPath(path)), "missing sidecar");
    }
    var exifPath = System.IO.Path.Combine(root, "with-exif.jpg");
    var pngExifPath = System.IO.Path.Combine(root, "with-exif-png.png");
    using (var image = new MagickImage(MagickColors.SkyBlue, 2, 2))
    {
        var profile = new ExifProfile();
        profile.SetValue(ExifTag.DateTimeOriginal, "2024:03:02 11:22:33");
        profile.SetValue(ExifTag.Model, "Test camera");
        profile.SetValue(ExifTag.ExposureTime, new Rational(1, 125));
        profile.SetValue(ExifTag.FNumber, new Rational(28, 10));
        image.SetProfile(profile);
        await image.WriteAsync(exifPath);
        await image.WriteAsync(pngExifPath);
    }

    var exifImage = factory.Open(exifPath);
    var exif = await exifImage.ReadExifAsync(default);
    Assert(exif.DateTimeOriginal == "2024-03-02T11:22:33.0000000", "JPEG EXIF date");
    Assert(exif.CameraModel == "Test camera", "JPEG EXIF model");
    Assert((await factory.Open(paths[1]).ReadExifAsync(default)).DateTimeOriginal == "", "PNG without EXIF");
    var pngExif = await factory.Open(pngExifPath).ReadExifAsync(default);
    Assert(pngExif.DateTimeOriginal == exif.DateTimeOriginal && pngExif.CameraModel == "Test camera",
        "PNG EXIF profile");
    Assert(exif.ShutterSpeed == "1/125", "JPEG EXIF exposure time");
    await exifImage.WriteMetadataAsync(text, exif, default);
    XNamespace xmpExif = "http://ns.adobe.com/exif/1.0/";
    Assert(XDocument.Load(writer.GetPath(exifPath)).Descendants(xmpExif + "DateTimeOriginal").Single().Value
        == exif.DateTimeOriginal, "XMP EXIF date and namespace");

    /// <summary>
    /// XMP/RDF/XML test scenario: Modifies and validates XMP sidecar files, tests metadata preservation,
    /// backup file creation, XML validation against invalid content, and error handling for corrupted files.
    /// Verifies custom attributes, language support, keyword retention, automatic backups, and rejection of invalid XML.
    /// </summary>
    XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#", dc = "http://purl.org/dc/elements/1.1/", other = "urn:custom";
    var sidecar = writer.GetPath(paths[0]);
    var doc = XDocument.Load(sidecar);
    var description = doc.Descendants(rdf + "Description").First();
    description.Add(new XAttribute(other + "rating", "5"));
    description.Element(dc + "title")!.Element(rdf + "Alt")!.Add(new XElement(rdf + "li", new XAttribute(XNamespace.Xml + "lang", "en"), "English title"));
    description.Element(dc + "subject")!.Element(rdf + "Bag")!.Add(new XElement(rdf + "li", "manuel"));
    description.Add(new XElement(xmpExif + "ExposureTime", "1/250"));
    doc.Save(sidecar);
    var expected = XDocument.Load(sidecar);
    var expectedDescription = expected.Descendants(rdf + "Description").First();
    expectedDescription.Element(dc + "title")!.Element(rdf + "Alt")!.Elements(rdf + "li").First().Value = "Nouveau titre";
    expectedDescription.Element(dc + "description")!.Element(rdf + "Alt")!.Elements(rdf + "li").First().Value = "Nouvelle description";
    await writer.WriteAsync(paths[0], new PhotoText("Nouveau titre", "Nouvelle description", []),
        new ExifData { ShutterSpeed = "1/500", IsoSpeed = "800" }, default);
    doc = XDocument.Load(sidecar);
    Assert(XNode.DeepEquals(expected, doc), "existing XMP changes only title and description");
    Assert(doc.Descendants().Attributes(other + "rating").Single().Value == "5", "custom metadata lost");
    Assert(doc.Descendants(rdf + "li").Any(x => x.Value == "English title"), "language lost");
    Assert(doc.Descendants(rdf + "li").Any(x => x.Value == "manuel"), "manual keyword lost");
    /// <summary>
    /// Verifies that the writer creates backup files automatically when metadata is written.
    /// </summary>
    Assert(Directory.GetFiles(root, "*.bak").Length == 1, "backup missing");
    /// <summary>
    /// Tests rejection of invalid XML content and validation of sidecar integrity.
    /// Ensures corrupted files are rejected rather than silently processed.
    /// </summary>
    var good = await File.ReadAllBytesAsync(sidecar);
    await File.WriteAllTextAsync(sidecar, "<broken>");
    bool rejected = false;
    try { await writer.WriteAsync(paths[0], text, null, default); } catch (System.Xml.XmlException) { rejected = true; }
    Assert(rejected && await File.ReadAllTextAsync(sidecar) == "<broken>", "invalid XMP overwritten");
    /// <summary>
    /// Restores valid XMP content after validation test to prevent corruption in subsequent tests.
    /// </summary>
    await File.WriteAllBytesAsync(sidecar, good);

    // A reanalysis must merge the revised keywords without losing manual metadata.
    var originalHash = SHA256.HashData(await File.ReadAllBytesAsync(paths[0]));
    var previousXmp = await File.ReadAllBytesAsync(sidecar);
    var previousBackups = Directory.GetFiles(root, "*.bak").ToHashSet();
    var revisedText = new PhotoText("Titre réanalysé", "Description réanalysée", ["ARBRE", "montagne", "lac", "MONTAGNE"]);
    var receipt = await writer.EnsureAsync(paths[0], revisedText, null, default);
    var merged = XDocument.Load(sidecar);
    var mergedSubject = merged.Descendants(dc + "subject").Single();
    string[] expectedKeywords = ["arbre", "ciel", "paysage", "manuel", "montagne", "lac"];
    Assert(receipt.Changed && receipt.SemanticResult!.Contains(string.Join(", ", expectedKeywords)) &&
        receipt.SemanticResult.Contains(revisedText.Title), "Classic receipt includes preserved and generated keywords");
    Assert(mergedSubject.Element(rdf + "Bag")!.Elements(rdf + "li").Select(e => e.Value)
        .SequenceEqual(expectedKeywords), "reanalysis merges keywords without case-insensitive duplicates");
    Assert(merged.Descendants().Attributes(other + "rating").Single().Value == "5"
        && merged.Descendants(rdf + "li").Any(e => e.Value == "English title")
        && merged.Descendants(xmpExif + "ExposureTime").Single().Value == "1/250",
        "keyword update preserves unrelated XMP metadata");
    var keywordBackup = Directory.GetFiles(root, "*.bak").Single(p => !previousBackups.Contains(p));
    Assert((await File.ReadAllBytesAsync(keywordBackup)).SequenceEqual(previousXmp), "keyword update backup differs");
    await writer.WriteAsync(paths[0], revisedText, null, default);
    Assert(XNode.DeepEquals(merged, XDocument.Load(sidecar)), "keyword merge is not idempotent");
    var currentHash = SHA256.HashData(await File.ReadAllBytesAsync(paths[0]));
    Assert(originalHash.SequenceEqual(currentHash),
        "keyword update changed original image");

    // A missing or empty subject must be populated on an existing sidecar.
    var withoutSubject = XDocument.Load(sidecar);
    withoutSubject.Descendants(dc + "subject").Single().Remove();
    withoutSubject.Save(sidecar);
    await writer.WriteAsync(paths[0], text, null, default);
    Assert(XDocument.Load(sidecar).Descendants(dc + "subject").Single().Element(rdf + "Bag")!
        .Elements(rdf + "li").Select(e => e.Value).SequenceEqual(text.Keywords), "missing subject not created");
    var emptySubject = XDocument.Load(sidecar);
    emptySubject.Descendants(dc + "subject").Single().RemoveNodes();
    emptySubject.Save(sidecar);
    await writer.WriteAsync(paths[0], text, null, default);
    Assert(XDocument.Load(sidecar).Descendants(dc + "subject").Single().Element(rdf + "Bag")!
        .Elements(rdf + "li").Select(e => e.Value).SequenceEqual(text.Keywords), "empty subject not populated");

    // A subject in a different description of the same resource must be reused.
    var splitSubject = XDocument.Load(sidecar);
    var movedSubject = splitSubject.Descendants(dc + "subject").Single();
    movedSubject.Remove();
    splitSubject.Descendants(rdf + "RDF").Single().Add(new XElement(rdf + "Description",
        new XAttribute(rdf + "about", ""), movedSubject));
    splitSubject.Save(sidecar);
    await writer.WriteAsync(paths[0], revisedText, null, default);
    Assert(XDocument.Load(sidecar).Descendants(dc + "subject").Single().Element(rdf + "Bag")!
        .Elements(rdf + "li").Any(e => e.Value == "montagne"), "subject in another description ignored");

    // Ambiguous and unsupported subject structures must fail without overwriting the XMP.
    foreach (var invalidSubject in new[] {
        new XElement(dc + "subject", new XElement(rdf + "Seq")),
        new XElement(dc + "subject", new XElement(rdf + "Bag"), new XElement(rdf + "Bag")),
        new XElement(dc + "subject", new XElement(rdf + "Bag", new XElement(rdf + "li", new XElement(other + "nested"))))
    })
    {
        var invalidDoc = XDocument.Load(sidecar);
        invalidDoc.Descendants(dc + "subject").Single().ReplaceWith(invalidSubject);
        invalidDoc.Save(sidecar);
        var invalidBytes = await File.ReadAllBytesAsync(sidecar);
        bool invalidRejected = false;
        try { await writer.WriteAsync(paths[0], text, null, default); }
        catch (InvalidDataException) { invalidRejected = true; }
        var persistedInvalidBytes = await File.ReadAllBytesAsync(sidecar);
        Assert(invalidRejected && invalidBytes.SequenceEqual(persistedInvalidBytes),
            "invalid subject overwritten");
        await File.WriteAllBytesAsync(sidecar, good);
    }
    var duplicateSubject = XDocument.Load(sidecar);
    duplicateSubject.Descendants(rdf + "Description").First().Add(new XElement(dc + "subject", new XElement(rdf + "Bag")));
    duplicateSubject.Save(sidecar);
    var duplicateBytes = await File.ReadAllBytesAsync(sidecar);
    bool duplicateRejected = false;
    try { await writer.WriteAsync(paths[0], text, null, default); }
    catch (InvalidDataException) { duplicateRejected = true; }
    var persistedDuplicateBytes = await File.ReadAllBytesAsync(sidecar);
    Assert(duplicateRejected && duplicateBytes.SequenceEqual(persistedDuplicateBytes),
        "duplicate subject overwritten");
    await File.WriteAllBytesAsync(sidecar, good);


    /// <summary>
    /// Pipeline test scenario: Simulates catalog processing with mocked AI and factory components.
    /// Tests analysis execution order, execution barriers between stages, dry-run mode,
    /// failure handling, state persistence, collision detection, and HTTP simulation.
    /// </summary>
    var events = new List<string>();
    var fakeFactory = new FakeFactory(events);
    var fakeAi = new FakeAi(events);
    var stateStore = new StateStore(System.IO.Path.Combine(root, "state.json"));
    var state = await stateStore.LoadAsync("test", default);
    /// <summary>
    /// CatalogPipeline orchestrates image catalog operations including analysis, metadata processing, and revision.
    /// Coordinates AI inference, factory operations, and persistence through a structured pipeline.
    /// </summary>
    var pipeline = new CatalogPipeline(fakeFactory, fakeAi);
    /// <summary>
    /// RunSettings configures pipeline parameters: number of image batch sizes, processing concurrency, and retry limits.
    /// Controls the behavior and performance characteristics of catalog processing.
    /// </summary>
    /// <param name="batchSize">Number of images processed in each batch.</param>
    /// <param name="concurrencyLevel">Parallel execution level.</param>
    /// <param name="retryCount">Maximum retry attempts on failure.</param>
    var settings = new RunSettings(2, 2, 1);
    await pipeline.RunAsync(paths, settings, stateStore, state, false, default);
    Assert(events.Count(x => x == "analyze") == paths.Count, "analysis count");
    /// <summary>
    /// Verifies that execution barriers are respected: write must occur after revise, and summary after analyze.
    /// </summary>
    var firstWrite = events.IndexOf("write");
    Assert(firstWrite > events.LastIndexOf("revise") && events.IndexOf("summary") > events.LastIndexOf("analyze"), "barrier violated");
    events.Clear();
    state = await stateStore.LoadAsync("test", default);
    /// <summary>
    /// Tests dry-run mode: verifies that the pipeline does not write files or execute inference when enabled.
    /// Ensures safe preview-only processing without side effects on the filesystem.
    /// </summary>
    await pipeline.RunAsync(paths, settings, stateStore, state, true, default);
    Assert(events.Count == 0, "resume re-ran inference or dry run wrote files");
    /// <summary>
    /// Failure handling test: verifies that when the AI component fails, the pipeline does not proceed
    /// to write operations and prevents deadlocks. Ensures graceful failure handling with proper error propagation.
    /// </summary>
    var badStore = new StateStore(System.IO.Path.Combine(root, "failed.json"));
    var badState = await badStore.LoadAsync("bad", default);
    events.Clear();
    bool failed = false;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    try { await new CatalogPipeline(fakeFactory, new FakeAi(events, true)).RunAsync(paths, settings, badStore, badState, false, timeout.Token); }
    catch (Exception) { failed = true; }
    Assert(failed && !events.Contains("write") && !events.Contains("summary"), "failure wrote sidecars or deadlocked");
    events.Clear();
    /// <summary>
    /// Collision detection test: verifies that the pipeline rejects files with conflicting filenames.
    /// Ensures proper handling of file system conflicts during catalog processing.
    /// </summary>
    var collision = new[] { paths[0], System.IO.Path.ChangeExtension(paths[0], ".png") };
    bool collisionRejected = false;
    try { await pipeline.RunAsync(collision, settings, stateStore, state, false, default); }
    catch (InvalidOperationException) { collisionRejected = true; }
    Assert(collisionRejected, "sidecar collision accepted");
    /// <summary>
    /// HTTP Ollama simulation test: Simulates communication with the Ollama API to verify image payload handling.
    /// Tests that the client correctly sends and receives image data through HTTP requests and responses.
    /// </summary>
    var handler = new FakeHandler();
    using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:11434/") };
    var ollama = new OllamaClient(http, "test-model");
    var scope = new PersonReferences(1, 1, [], []);
    var result = await ollama.AnalyzeReferencedAsync([1, 2, 3], scope, "consigne", default);
    Assert(scope.Resolve(result.Title) == "Photo", "Ollama parsing");
    Assert(handler.SawImage, "Ollama image payload");
    await factory.Open(pngExifPath).WriteMetadataAsync(text, new ExifData { ShutterSpeed = exif.ShutterSpeed }, default);
    Assert(XDocument.Load(writer.GetPath(pngExifPath)).Descendants(xmpExif + "ExposureTime").Single().Value == "1/125",
        "XMP exposure without EXIF timestamp");
    await CheckTitleLengthsAsync(root, exifPath, factory, writer, settings, Assert);
    var exifStore = new StateStore(System.IO.Path.Combine(root, "exif-state.json"));
    var exifState = await exifStore.LoadAsync("exif", default);
    File.Delete(writer.GetPath(exifPath));
    await new CatalogPipeline(factory, new FakeAi([])).RunAsync([exifPath], settings with { Instruction = "consigne EXIF" },
        exifStore, exifState, false, default);
    Assert(handler.SawProjection, "Empty identity projection uses the same scoped protocol");
    var savedExif = (await exifStore.LoadAsync("exif", default)).Photos[exifPath].Initial.ExifData;
    Assert(savedExif?.DateTimeOriginal == exif.DateTimeOriginal, "EXIF saved in pipeline checkpoint");
    var pipelineXmp = XDocument.Load(writer.GetPath(exifPath));
    XNamespace xmpTiff = "http://ns.adobe.com/tiff/1.0/";
    Assert(pipelineXmp.Descendants(xmpTiff + "Model").Single().Value == exif.CameraModel,
        "new XMP includes camera model read from EXIF");
    Assert(pipelineXmp.Descendants(xmpExif + "ExposureTime").Single().Value == "1/125"
        && pipelineXmp.Descendants(xmpExif + "FNumber").Single().Value == exif.Aperture,
        "pipeline writes EXIF exposure and aperture");

    var legacyState = await exifStore.LoadAsync("exif", default);
    legacyState.Photos[exifPath].Initial.ExifData = null;
    await exifStore.SaveAsync(legacyState, default);
    await new CatalogPipeline(factory, new FakeAi([])).RunAsync([exifPath], settings, exifStore, legacyState, false, default);
    Assert((await exifStore.LoadAsync("exif", default)).Photos[exifPath].Initial.ExifData?.CameraModel
        == "Test camera", "legacy checkpoint recovers missing EXIF");
    Assert(XDocument.Load(writer.GetPath(exifPath)).Descendants(xmpExif + "ExposureTime").Count() == 1,
        "EXIF update keeps a single exposure value");

    /// <summary>
    /// Prints the test result summary showing the total number of verification checks completed.
    /// </summary>
    await ImageCatalog.Tests.RecoveryTests.RunAsync(root, exifPath, Assert);
    await ImageCatalog.Tests.RecoveryTests.CheckFinalizationAsync(root, exifPath, Assert);
    await ImageCatalog.Tests.RecoveryTests.CheckAbruptExitAsync(root, exifPath, Assert);
    await ImageCatalog.Tests.RecoveryTests.CheckIntermediateAsync(root, exifPath, Assert);
    await ImageCatalog.Tests.RecoveryTests.CheckSupersessionAsync(root, exifPath, Assert);
    await ImageCatalog.Tests.RecoveryTests.CheckTerminalFailuresAsync(root, exifPath, Assert);
    await ImageCatalog.Tests.RecoveryTests.CheckRevalidationAsync(root, exifPath, Assert);
    await ImageCatalog.Tests.RecoveryTests.CheckPrimaryExceptionAsync(root, exifPath, Assert);
    await ImageCatalog.Tests.StateStoreRetryTests.RunAsync(root, Assert);
    await ImageCatalog.Tests.FaceTests.RunAsync(root, Assert);
    await ImageCatalog.Tests.PeopleXmpTests.RunAsync(root, Assert);
    await ImageCatalog.Tests.FaceCacheTests.RunAsync(root, Assert);
    await ImageCatalog.Tests.PhotoCatalogTests.RunAsync(root, Assert);
    await ImageCatalog.Tests.PeopleWorkspaceTests.RunAsync(root, Assert);
    await ImageCatalog.Tests.RecognitionCatalogTests.RunAsync(root, Assert);
    await ImageCatalog.Tests.IncrementalRecognitionTests.RunAsync(root, Assert);
    ImageCatalog.Tests.FaceSimilarityTests.Run(root, Assert);
    await ImageCatalog.Tests.PersonGroupingTests.RunAsync(root, Assert);
    await ImageCatalog.Tests.FaceProviderTests.RunAsync(root, Assert);
    await ImageCatalog.Tests.FaceOperationTests.RunAsync(root, Assert);
    ImageCatalog.Tests.CatalogPrefixTests.Run(root, Assert);
    await ImageCatalog.Tests.CatalogStabilizationTests.RunAsync(root, Assert);
    if (args.Contains("--checkpoint-benchmark", StringComparer.Ordinal))
        foreach (var size in (int[])[50, 200, 500])
            await ImageCatalog.Tests.RecoveryTests.BenchmarkAsync(root, exifPath, size, Assert);
    Console.WriteLine($"PASS : {checks} vérifications (formats, XMP, pipeline, reprise, échec et HTTP Ollama simulé).");
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    Directory.Delete(root, true);
}

/// <summary>Verifies exact titles across Ollama, checkpoint resume and XMP.</summary>
static async Task CheckTitleLengthsAsync(string root, string source, IImageFileFactory factory,
    XmpSidecarWriter writer, RunSettings settings, Action<bool, string> assert)
{
    foreach (var empty in (string[])["", " \t", null!])
        assert(!new PhotoText(empty, "Description", ["un", "deux", "trois"]).Validate(out _),
            "Empty, whitespace and null titles are rejected");

    const string unicode = "Été 漢字 🐈 e\u0301";
    foreach (int length in (int[])[79, 80, 81, 256, 1024])
    {
        string title = unicode + new string('x', length - unicode.Length);
        string photo = Path.Combine(root, $"long-title-{length}.jpg");
        File.Copy(source, photo);
        var handler = new FakeHandler(title);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:11434/") };
        var model = new OllamaClient(http, "test-model");
        var statePath = Path.Combine(root, $"long-title-{length}.json");
        var store = new StateStore(statePath);
        /// <summary>Exercises the actual unified runner including simulated checkpoints.</summary>
        Task<RunCompletion> Run(bool simulate) => ReferenceRunner.RunAsync(root, [photo], model, "test-model",
            http.BaseAddress!, 16384, "stem", statePath, settings, false, simulate, default);
        await Run(true);
        assert(handler.Calls == 3 && handler.TitlePrompts == 2,
            $"Title length {length} needs exactly one analysis, summary and revision");
        if (length == 79)
        {
            var history = new Conversation();
            string? changedPath = null;
            var alternate = new FakeHandler(title);
            using var otherHttp = new HttpClient(alternate) { BaseAddress = http.BaseAddress };
            var other = new OllamaClient(otherHttp, "test-model", history: history, think: "high");
            await ReferenceRunner.RunAsync(root, [photo], other, "test-model", http.BaseAddress!, 16384, "stem",
                statePath, settings, false, true, default, opened: value => changedPath = value);
            assert(changedPath != null && changedPath != statePath && alternate.Calls == 3 &&
                history.Snapshot().All(item => item.Read() is { RequestedThink: "high", Thinking: "PRIVATE_TRACE" }) &&
                !File.ReadAllText(changedPath).Contains("PRIVATE_TRACE"), "Changed level isolates checkpoints in every phase");
            model = new OllamaClient(http, "test-model", history: new Conversation(), thinkingDiagnostic: _ => { });
        }
        using var stateJson = JsonDocument.Parse(File.ReadAllText(statePath));
        var checkpoint = await store.LoadAsync(stateJson.RootElement.GetProperty("ConfigurationKey").GetString()!, default);
        var refs = new PersonReferences(1, 1, [], []);
        assert(refs.Resolve(checkpoint.Photos[photo].Initial.Title) == title &&
            refs.Resolve(checkpoint.Photos[photo].Revised!.Title) == title,
            $"Checkpoint JSON preserves all {length} title characters");
        await Run(false);
        assert(handler.Calls == 3, $"Checkpoint resume reuses the {length}-character title");
        assert(!File.ReadAllText(writer.GetPath(photo)).Contains("PRIVATE_TRACE") &&
            !stateJson.RootElement.GetRawText().Contains("PRIVATE_TRACE"), "Thinking stays out of XMP and checkpoint JSON");
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        assert(XDocument.Load(writer.GetPath(photo)).Descendants(dc + "title").Single().Value == title,
            $"XMP preserves all {length} title characters");
    }
}

/// <summary>
/// FakeFactory is a mock implementation of IImageFileFactory for testing the catalog pipeline.
/// It provides minimal image file operations and tracks metadata write events for verification.
/// </summary>
sealed class FakeFactory(List<string> events) : IImageFileFactory
{
    /// <summary>
    /// Returns the path to the XMP sidecar file associated with the given image path.
    /// The extension is changed from the original format to .xmp.
    /// </summary>
    /// <param name="path">Original image file path.</param>
    public string SidecarPath(string path) => System.IO.Path.ChangeExtension(path, ".xmp");
    /// <summary>
    /// Opens a mock image file wrapped in FakeImage for testing purposes.
    /// </summary>
    /// <param name="path">Mock image path to load.</param>
    public IImageFile Open(string path) => new FakeImage(path, events);
}
/// <summary>
/// FakeImage is a mock implementation of IImageFile for testing the catalog pipeline.
/// It simulates preview generation and metadata writing operations with minimal functionality.
/// </summary>
sealed class FakeImage(string path, List<string> events) : IImageFile
{
    /// <summary>
    /// The file system path to the mock image.
    /// </summary>
    public string Path => path;
    /// <summary>
    /// Generates a preview image with a delay to simulate processing time.
    /// Returns a minimal 512x512 pixel preview.
    /// </summary>
    /// <param name="ct">Cancellation token for async operations.</param>
    public async Task<byte[]> OpenPreviewAsync(CancellationToken ct) { await Task.Delay(5, ct); return [1]; }
    /// <summary>Returns empty EXIF metadata for the test image.</summary>
    public Task<ExifData> ReadExifAsync(CancellationToken ct) => Task.FromResult(new ExifData());

    /// <summary>
    /// Simulates metadata writing to the image file and logs the event.
    /// Thread-safe implementation using a lock on the shared events list.
    /// </summary>
    /// <param name="text">Metadata text to be written.</param>
    /// <param name="ct">Cancellation token for async operations.</param>
    public Task WriteMetadataAsync(PhotoText text, ExifData? exif, CancellationToken ct) { lock(events) events.Add("write"); return Task.CompletedTask; }
}
/// <summary>
/// FakeAi is a mock implementation of ICheckpointFixture for testing the catalog pipeline.
/// It simulates AI inference operations including analysis, summarization, and revision.
/// Supports configurable failure modes for testing error handling scenarios.
/// </summary>
sealed class FakeAi(List<string> events, bool fail = false) : ICheckpointFixture
{
    /// <summary>
    /// Performs AI-based image analysis on preview data and returns structured photo text metadata.
    /// Simulates analyzing an image and extracting title, description, and keywords.
    /// Throws simulated exception when failure mode is enabled.
    /// </summary>
    /// <param name="preview">Binary data representing the image preview.</param>
    /// <param name="instruction">Natural language instruction for analysis.</param>
    /// <param name="ct">Cancellation token for async operations.</param>
    public async Task<PhotoText> AnalyzeAsync(byte[] preview, string instruction, CancellationToken ct)
    { await Task.Delay(5, ct); if (fail) throw new IOException("simulated failure"); lock(events) events.Add("analyze"); return new("Photo", "Description", ["un", "deux", "trois"]); }
    /// <summary>
    /// Generates a text summary of observations for catalog processing.
    /// Thread-safe implementation that logs the summary event.
    /// </summary>
    /// <param name="observations">List of observed elements or observations.</param>
    /// <param name="instruction">Instruction for generating the summary.</param>
    /// <param name="ct">Cancellation token for async operations.</param>
    public Task<string> SummarizeAsync(IReadOnlyList<string> observations, string instruction, CancellationToken ct)
    { lock(events) events.Add("summary"); return Task.FromResult("Contexte prudent."); }
    /// <summary>
    /// Revises existing photo text metadata based on context and instruction.
    /// Thread-safe implementation that logs the revision event.
    /// </summary>
    /// <param name="original">Original photo text to be revised.</param>
    /// <param name="context">Context information for revision.</param>
    /// <param name="instruction">Instruction for revision guidance.</param>
    /// <param name="ct">Cancellation token for async operations.</param>
    public Task<PhotoText> ReviseAsync(PhotoText original, string context, string instruction, CancellationToken ct)
    { lock(events) events.Add("revise"); return Task.FromResult(original); }
}
/// <summary>
/// FakeHandler is a mock HTTPMessageHandler that simulates the Ollama API at localhost:11434.
/// It captures and validates incoming HTTP requests to test image payload handling in catalog processing.
/// </summary>
sealed class FakeHandler(string title = "Photo", string[]? keywords = null) : HttpMessageHandler
{
    /// <summary>
    /// Flag indicating whether an image payload was received in the HTTP request.
    /// Used to verify that images are correctly transmitted during Ollama analysis.
    /// </summary>
    public bool SawProjection { get; private set; }
    public string? ManualProjection { get; private set; }
    public bool SawImage;
    /// <summary>Counts requests to detect unnecessary retries and inference during resume.</summary>
    public int Calls { get; private set; }
    /// <summary>Counts analysis and revision prompts with the requested title wording.</summary>
    public int TitlePrompts { get; private set; }
    /// <summary>Captures the EXIF data block for image analysis requests.</summary>
    public string? ExifJson { get; private set; }

    /// <summary>Indicates that the EXIF analysis request also contained the preview.</summary>
    public bool SawExifImage { get; private set; }

    /// <summary>Captures image and metadata, and returns a simulated Ollama response.</summary>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var message = doc.RootElement.GetProperty("messages")[0];
        var images = message.GetProperty("images");
        var prompt = message.GetProperty("content").GetString()!;
        if (prompt.Contains("manualRegions", StringComparison.Ordinal)) ManualProjection ??= prompt;
        SawProjection |= prompt.Contains("\"persons\":[]") && prompt.Contains("crochets");
        Calls++;
        if (prompt.Contains("\"title\":\"titre factuel et concis\"", StringComparison.Ordinal))
            TitlePrompts++;

        if (images.ValueKind == JsonValueKind.Array)
        {
            SawImage = request.RequestUri!.AbsolutePath == "/api/chat" && images[0].GetString() == "AQID";
        }

        string content = prompt.Contains("OBSERVATIONS JSON", StringComparison.Ordinal)
            ? """{"context":"Contexte prudent."}"""
            : JsonSerializer.Serialize(new { title, description = "Description", keywords = keywords ?? ["un", "deux", "trois"] });
        return new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { done = true, message = new { content, thinking = "PRIVATE_TRACE" } }),
                Encoding.UTF8, "application/json")
        };
    }
}
