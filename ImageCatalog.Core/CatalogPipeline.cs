using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
namespace ImageCatalog.Core;

/// <summary>
/// Pipeline for processing image files with AI analysis.
/// Reads images, analyzes them with an AI model, and writes metadata to XMP sidecar files.
/// </summary>
public sealed class CatalogPipeline(IImageFileFactory factory, IPhotoIntelligence ai, Action<string>? log = null)
{
    /// <summary>
    /// Runs the complete image analysis pipeline.
    /// Reads all images, analyzes each with AI, generates context summaries, and revises descriptions.
    /// Writes validated metadata to XMP sidecar files for each image.
    /// </summary>
    /// <param name="files">List of image file paths to process</param>
    /// <param name="settings">Configuration settings for the pipeline (workers, queue size, context limit)</param>
    /// <param name="store">State store for persisting analysis results between runs</param>
    /// <param name="state">Current run state containing previously cached photos</param>
    /// <param name="dryRun">If true, analyzes but does not write XMP files</param>
    /// <param name="cancellationToken">Token to cancel the operation</param>
    /// <exception cref="ArgumentOutOfRangeException">When settings have invalid values</exception>
    /// <exception cref="InvalidOperationException">When multiple images share the same XMP file</exception>
    public async Task RunAsync(IReadOnlyList<string> files, RunSettings settings, StateStore store,
        RunState state, bool dryRun, CancellationToken cancellationToken)
    {
        if (settings.Readers < 1 || settings.AiWorkers < 1 || settings.QueueCapacity < 1 || settings.ContextBatchChars < 2000)
            throw new ArgumentOutOfRangeException(nameof(settings));
        if (files.Count == 0) return;
        if (files.Select(factory.SidecarPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new InvalidOperationException("Plusieurs images partagent le même XMP. Utiliser --sidecar-naming append.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = linked.Token;
        var queue = Channel.CreateBounded<(string Path, SourceStamp Stamp, byte[] Preview, string ExifJson)>(settings.QueueCapacity);
        // State mutations and snapshots share a lock; only small text records are retained.
        var stateGate = new SemaphoreSlim(1);
        
        /// <summary>
        /// Saves a photo's analysis results to the state, using a lock to ensure thread safety.
        /// </summary>
        /// <param name="path">Image file path</param>
        /// <param name="value">CachedPhoto containing stamp and analysis</param>
        async Task Checkpoint(string path, CachedPhoto value)
        {
            await stateGate.WaitAsync(ct);
            try { state.Photos[path] = value; await store.SaveAsync(state, ct); }
            finally { stateGate.Release(); }
        }

        var producer = Task.Run(async () =>
        {
            try
            {
                await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = settings.Readers, CancellationToken = ct }, async (path, token) =>
                {
                    var stamp = SourceStamp.Read(path);
                    await stateGate.WaitAsync(token);
                    bool cached;
                    try { cached = state.Photos.TryGetValue(path, out var value) && value.Stamp == stamp; }
                    finally { stateGate.Release(); }
                    if (cached) return;
                    log?.Invoke($"Lecture : {path}");
                    
                    // Read EXIF metadata before generating preview
                    var exif = await factory.Open(path).ReadExifAsync(token);
                    log?.Invoke($"  EXIF : Date={exif.DateTimeOriginal}, Focale={exif.FocalLength}, Aperture={exif.Aperture}, ISO={exif.IsoSpeed}");

                    // Generate preview and store EXIF for AI analysis
                    var bytes = await factory.Open(path).OpenPreviewAsync(token);
                    var exifJson = JsonSerializer.Serialize(exif);
                    if (SourceStamp.Read(path) != stamp) throw new IOException($"Image modifiée pendant la lecture : {path}");
                    await queue.Writer.WriteAsync((path, stamp, bytes, exifJson), token);
                });
                queue.Writer.TryComplete();
            }
            catch (Exception ex) { queue.Writer.TryComplete(ex); linked.Cancel(); throw; }
        }, ct);

        var consumers = Enumerable.Range(0, settings.AiWorkers).Select(_ => Task.Run(async () =>
        {
            try
            {
                await foreach (var item in queue.Reader.ReadAllAsync(ct))
                {
                    log?.Invoke($"Analyse : {item.Path}");

                    // Parse EXIF data from JSON if available
                    ExifData exif = new ExifData();
                    if (!string.IsNullOrWhiteSpace(item.ExifJson))
                    {
                        try {
                            var parsed = JsonSerializer.Deserialize<ExifData>(item.ExifJson);
                            if (parsed != null) exif = parsed;
                        }
                        catch { /* Ignore EXIF parsing errors */ }
                    }

                    // Build instruction with EXIF data for AI
                    string instruction = settings.Instruction + "\n" + item.ExifJson + " Analyse cette image. Consigne utilisateur :";

                    PhotoText photoText = new PhotoText("", "", [], exif);
                    bool validated = false;
                    string lastError = "";
                    for (int tries = 0; tries < 5 && !validated; tries++)
                    {
                        photoText = await ai.AnalyzeAsync(item.Preview, instruction, ct);
                        validated = photoText.Validate(out lastError);
                    }
                    if (!validated) throw new InvalidDataException (lastError);
                    
                    // Store EXIF data in the checkpoint
                    var cachedPhoto = new CachedPhoto(item.Stamp, photoText, null, string.Empty);
                    await Checkpoint(item.Path, cachedPhoto);
                }
            }
            catch(Exception ex) {
                Console.WriteLine($"[{ex.GetType().Name}] {ex.Source} : {ex.Message}");
                linked.Cancel(); throw;
            }
        }, ct)).ToArray();
        await Task.WhenAll(consumers.Append(producer));
        // Barrier: every image has been read and analyzed before context/revision/writes.
        var observations = files.Select(f => JsonSerializer.Serialize(state.Photos[f].Initial)).ToList();
        var contextKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", observations))));
        log?.Invoke("Synthèse du contexte de la série");
        var context = state.ContextInputKey == contextKey && state.Context is not null
            ? state.Context : await SummarizeTree(observations, settings, ct);
        state.ContextInputKey = contextKey;
        state.Context = context;
        await store.SaveAsync(state, ct);
        // Include actual synthesis output so cached revisions are reused only for the same context.
        contextKey += Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context)));
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = settings.AiWorkers, CancellationToken = ct }, async (path, token) =>
        {
            CachedPhoto item;
            await stateGate.WaitAsync(token);
            try { item = state.Photos[path]; } finally { stateGate.Release(); }
            if (item.Revised is not null && item.ContextKey == contextKey) return;
            log?.Invoke($"Révision : {path}");
            PhotoText revised = new PhotoText();
            bool validated = false;
            string errors = "";
            for (int i = 0; i < 5 && !validated; i++)
            {
                revised = await ai.ReviseAsync(item.Initial, context, settings.Instruction + "\n" + errors, token);
                validated = revised.Validate(out errors);
            }
            if(!validated) throw new InvalidDataException (errors);

            await Checkpoint(path, item with { Revised = revised, ContextKey = contextKey });
        });
        // Fail before any write if a source changed during inference.
        foreach (var path in files)
            if (SourceStamp.Read(path) != state.Photos[path].Stamp) throw new IOException($"Image modifiée : {path}");
        if (dryRun) { log?.Invoke("Simulation terminée : aucun XMP écrit."); return; }
        foreach (var path in files)
        {
            ct.ThrowIfCancellationRequested();
            log?.Invoke($"XMP : {factory.SidecarPath(path)}");
            var exif = state.Photos[path].Initial.ExifData ?? default;
            await factory.Open(path).WriteMetadataAsync(state.Photos[path].Revised!, exif, ct);
        }
    }
    /// <summary>
    /// Recursively summarizes image observations by grouping them into batches and generating AI summaries.
    /// Continues summarizing until a single context string is produced or the limit is exceeded.
    /// </summary>
    /// <param name="items">List of observation text strings to summarize</param>
    /// <param name="settings">Pipeline settings including context batch character limit</param>
    /// <param name="ct">CancellationToken to cancel the operation</param>
    /// <returns>A single consolidated context string</returns>
    /// <exception cref="InvalidDataException">When observations exceed context limits or summaries don't shrink</exception>
    private async Task<string> SummarizeTree(List<string> items, RunSettings settings, CancellationToken ct)
    {
        // Each generation must shrink both count and text. Bound each individual observation.
        for (var depth = 0; depth < 16; depth++)
        {
            var batches = new List<List<string>>();
            var batch = new List<string>(); var size = 0;
            foreach (var item in items)
            {
                if (item.Length > settings.ContextBatchChars)
                    throw new InvalidDataException("Une observation dépasse --context-batch-chars. Augmenter cette limite.");
                if (size + item.Length > settings.ContextBatchChars && batch.Count > 0)
                { batches.Add(batch); batch = []; size = 0; }
                batch.Add(item); size += item.Length;
            }
            if (batch.Count > 0) batches.Add(batch);
            var summaries = new List<string>();
            foreach (var group in batches) summaries.Add(await ai.SummarizeAsync(group, settings.Instruction, ct));
            if (summaries.Count == 1) return summaries[0];
            if (summaries.Count >= items.Count && summaries.Sum(x => x.Length) >= items.Sum(x => x.Length))
                throw new InvalidDataException("La synthèse ne réduit pas les textes ; augmenter --context-batch-chars.");
            items = summaries;
        }
        throw new InvalidDataException("Trop de niveaux de synthèse.");
    }
}
