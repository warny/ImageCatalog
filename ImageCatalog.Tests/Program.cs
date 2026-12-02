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
        await factory.Open(path).WriteMetadataAsync(text, default);
        var after = SHA256.HashData(await File.ReadAllBytesAsync(path));
        Assert(before.SequenceEqual(after), ext + " original changed");
        Assert(File.Exists(writer.GetPath(path)), "missing sidecar");
    }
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
    doc.Save(sidecar);
    await writer.WriteAsync(paths[0], text with { Title = "Nouveau titre" }, default);
    doc = XDocument.Load(sidecar);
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
    try { await writer.WriteAsync(paths[0], text, default); } catch (System.Xml.XmlException) { rejected = true; }
    Assert(rejected && await File.ReadAllTextAsync(sidecar) == "<broken>", "invalid XMP overwritten");
    /// <summary>
    /// Restores valid XMP content after validation test to prevent corruption in subsequent tests.
    /// </summary>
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
    var result = await ollama.AnalyzeAsync([1, 2, 3], "consigne", default);
    Assert(result.Title == "Photo", "Ollama parsing");
    Assert(handler.SawImage, "Ollama image payload");
    /// <summary>
    /// Prints the test result summary showing the total number of verification checks completed.
    /// </summary>
    Console.WriteLine($"PASS : {checks} vérifications (formats, XMP, pipeline, reprise, échec et HTTP Ollama simulé).");
}
finally { Directory.Delete(root, true); }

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
    /// <summary>
    /// Simulates metadata writing to the image file and logs the event.
    /// Thread-safe implementation using a lock on the shared events list.
    /// </summary>
    /// <param name="text">Metadata text to be written.</param>
    /// <param name="ct">Cancellation token for async operations.</param>
    public Task WriteMetadataAsync(PhotoText text, CancellationToken ct) { lock(events) events.Add("write"); return Task.CompletedTask; }
}
/// <summary>
/// FakeAi is a mock implementation of IPhotoIntelligence for testing the catalog pipeline.
/// It simulates AI inference operations including analysis, summarization, and revision.
/// Supports configurable failure modes for testing error handling scenarios.
/// </summary>
sealed class FakeAi(List<string> events, bool fail = false) : IPhotoIntelligence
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
sealed class FakeHandler : HttpMessageHandler
{
    /// <summary>
    /// Flag indicating whether an image payload was received in the HTTP request.
    /// Used to verify that images are correctly transmitted during Ollama analysis.
    /// </summary>
    public bool SawImage;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        SawImage = request.RequestUri!.AbsolutePath == "/api/chat" && doc.RootElement.GetProperty("messages")[0].GetProperty("images")[0].GetString() == "AQID";
        return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { message = new { content = "{\"title\":\"Photo\",\"description\":\"Description\",\"keywords\":[\"un\",\"deux\",\"trois\"]}" } }), Encoding.UTF8, "application/json") };
    }
}
