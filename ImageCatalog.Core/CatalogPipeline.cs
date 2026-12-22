using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
namespace ImageCatalog.Core;

/// <summary>
/// Pipeline for processing image files with AI analysis.
/// Reads images, analyzes them with an AI model, and writes metadata to XMP sidecar files.
/// </summary>
internal sealed class CatalogPipeline(IImageFileFactory factory, ICheckpointFixture? fixture, Action<string>? log = null,
    FaceDetectionService? faceDetection = null, Action<IReadOnlyList<PhotoFaceDetection>>? facesDetected = null,
    Func<PhotoFaceDetection, CancellationToken, Task>? saveFace = null,
    Func<string, ConfirmedPhotographContext?>? confirmedContext = null,
    Func<string, CancellationToken, Task>? sidecarPublished = null, ReferenceCampaign? references = null,
    Action<AggregateException>? parallelFailures = null)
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
    /// <param name="progress">Optional structured reporting for pipeline clients.</param>
    /// <param name="reportCompletion">Whether the pipeline owns the terminal progress notification.</param>
    /// <exception cref="ArgumentOutOfRangeException">When settings have invalid values</exception>
    /// <exception cref="InvalidOperationException">When multiple images share the same XMP file</exception>
    public async Task RunAsync(IReadOnlyList<string> files, RunSettings settings, StateStore store,
        RunState state, bool dryRun, CancellationToken cancellationToken, IProgress<AnalysisProgress>? progress = null, bool reportCompletion = true)
    {
        AnalysisDefaults.ValidateWorkers(settings);
        if (files.Count == 0) return;
        if (files.Select(factory.SidecarPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new InvalidOperationException("Plusieurs images partagent le même XMP. Utiliser --sidecar-naming append.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = linked.Token;
        var queue = Channel.CreateBounded<(string Path, SourceStamp Stamp, byte[] Preview, ExifData Exif, ReferencePreview? Frame)>(settings.QueueCapacity);
        // State mutations and snapshots share a lock; only small text records are retained.
        using var stateGate = new SemaphoreSlim(1);
        var reportingGate = new object();
        var completed = 0;
        var lastPercent = 0;
        int faceStages = faceDetection is null ? 0 : 1;
        var plannedStages = (dryRun ? 4 : 6) + faceStages;
        Dictionary<string, SourceStamp>? detectedSources = null;
        if (faceDetection is not null)
        {
            progress?.Report(new(AnalysisPhase.DetectFaces, files.Count, 0, files.Count, null, 0));
            var detections = await faceDetection.DetectAsync(files, ct, (path, count) =>
                progress?.Report(new(AnalysisPhase.DetectFaces, files.Count, count, files.Count, path,
                    (int)(100L * count / files.Count / plannedStages))));
            var failure = detections.FirstOrDefault(item => item.Error is not null);
            if (failure is not null) throw new InvalidDataException($"Détection impossible pour {failure.Path} : {failure.Error}");
            var results = Array.AsReadOnly(detections.Select(item => item.Detection!).ToArray());
            detectedSources = results.ToDictionary(item => item.Path, item => item.Stamp, StringComparer.Ordinal);
            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                VerifySource(path, detectedSources[path]);
            }
            ct.ThrowIfCancellationRequested();
            facesDetected?.Invoke(results);
            if (!dryRun && saveFace is not null)
                foreach (var photo in results)
                    await saveFace(photo, ct);
        }
        var contexts = new Dictionary<string, ConfirmedPhotographContext?>(StringComparer.Ordinal);
        var annotations = new Dictionary<string, string>(StringComparer.Ordinal);
        if (confirmedContext is not null)
            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                var captured = confirmedContext(path);
                contexts[path] = captured;
                if (captured is { Names.Count: > 0 })
                    annotations[path] = JsonSerializer.Serialize(captured.Names);
            }

        /// <summary>Refuses semantic publication when its catalog dependency changed during processing.</summary>
        void VerifyContext(string path)
        {
            if (confirmedContext is null) return;
            var expected = contexts.GetValueOrDefault(path);
            var current = confirmedContext(path);
            if (expected?.DependencyKey != current?.DependencyKey ||
                expected?.PhotographId != current?.PhotographId || expected?.StorageRootId != current?.StorageRootId ||
                expected?.RelativePath != current?.RelativePath ||
                expected is not null && current is not null && expected.SourceStamp != current.SourceStamp)
                throw new IOException($"Contexte nominatif modifié pour {path}. Reprendre l’analyse.");
        }

        if (references != null)
        {
            if (confirmedContext != null) throw new InvalidOperationException("Modes nominatifs incompatibles.");
            var capture = System.Diagnostics.Stopwatch.StartNew();
            await references.PrepareAsync(files, state, ct);
            references.Report.CaptureMs = capture.Elapsed.TotalMilliseconds;
        }
        var isResuming = state.Photos.Count > 0;
        var reusedWrites = 0;

        /// <summary>Publishes a serialized update and caps in-flight work below completion.</summary>
        void Report(AnalysisPhase phase, int stage, int workItems, string? path = null,
            bool advance = false, bool indeterminate = false, bool fileChanged = false)
        {
            if (progress is null) return;
            lock (reportingGate)
            {
                if (advance) completed++;
                var fraction = workItems == 0 ? 0 : (double)completed / workItems;
                var percent = phase == AnalysisPhase.Complete ? 100 :
                    int.Clamp((int)(100 * (faceStages + stage + fraction) / plannedStages), lastPercent, 99);
                lastPercent = percent;
                progress.Report(new(phase, files.Count, completed, workItems, path, percent, indeterminate, fileChanged, reusedWrites, isResuming));
            }
        }

        Report(AnalysisPhase.Analyze, 0, files.Count);
        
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

        /// <summary>Persists the return to incomplete status before new work starts.</summary>
        async Task BeginWorkAsync(CancellationToken token)
        {
            await stateGate.WaitAsync(token);
            try
            {
                if (state.Lifecycle is not (RunLifecycle.Finalized or RunLifecycle.Interrupted)) return;
                state.Lifecycle = RunLifecycle.Incomplete;
                await store.SaveAsync(state, token);
            }
            finally { stateGate.Release(); }
        }

        var producer = Task.Run(async () =>
        {
            try
            {
                await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = settings.Readers, CancellationToken = ct }, async (path, token) =>
                {
                    var stamp = SourceStamp.Read(path);
                    if (contexts.GetValueOrDefault(path) is { } captured && captured.SourceStamp != stamp)
                        throw new IOException($"Original modifié depuis la capture du contexte nominatif : {path}");
                    if (detectedSources is not null && stamp != detectedSources[path])
                        throw new IOException($"Image modifiée depuis la détection : {path}");
                    await stateGate.WaitAsync(token);
                    bool cached;
                    try { cached = state.Photos.TryGetValue(path, out var value) && value.Stamp == stamp && value.ConfirmedContextKey == contexts.GetValueOrDefault(path)?.DependencyKey && (references == null ? value.References == null && value.Initial?.ExifData is not null : value.References != null) && IsUsable(value.Initial); }
                    finally { stateGate.Release(); }
                    if (cached)
                    {
                        if (references != null) Interlocked.Increment(ref references.Report.ReusedInitial);
                        Report(AnalysisPhase.Analyze, 0, files.Count, path, advance: true);
                        return;
                    }
                    if (references is { Consolidation.Only: true })
                        throw new InvalidDataException($"Observation indisponible pour la consolidation de {path}.");
                    await BeginWorkAsync(token);
                    log?.Invoke($"Lecture : {path}");
                    
                    if (references != null)
                    {
                        var frame = await references.PreviewAsync(path, token);
                        VerifySource(path, stamp);
                        await queue.Writer.WriteAsync((path, stamp, frame.Bytes, new(), frame), token);
                        return;
                    }
                    // Read EXIF metadata before generating preview
                    var image = factory.Open(path);
                    ExifData exif;
                    try
                    {
                        exif = await image.ReadExifAsync(token);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
                    {
                        log?.Invoke($"EXIF illisible : {path} ({ex.Message})");
                        exif = new ExifData();
                    }
                    log?.Invoke($"  EXIF : Date={exif.DateTimeOriginal}, Focale={exif.FocalLength}, Aperture={exif.Aperture}, ISO={exif.IsoSpeed}");

                    // Generate preview and store EXIF for AI analysis
                    var bytes = await image.OpenPreviewAsync(token);
                    if (SourceStamp.Read(path) != stamp) throw new IOException($"Image modifiée pendant la lecture : {path}");
                    await queue.Writer.WriteAsync((path, stamp, bytes, exif, null), token);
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
                    ConversationScope.Current.Value = new(item.Path);

                    if (references != null)
                    {
                        await Checkpoint(item.Path, await references.AnalyzeAsync(item.Path, item.Frame!, settings.Instruction, ct));
                        Report(AnalysisPhase.Analyze, 0, files.Count, item.Path, advance: true);
                        continue;
                    }
                    var photoText = await fixture!.AnalyzeAsync(item.Preview, settings.Instruction + annotations.GetValueOrDefault(item.Path), ct);
                    if (!photoText.Validate(out var problem)) throw new InvalidDataException(problem);
                    // Store EXIF data in the checkpoint
                    photoText.ExifData = item.Exif;
                    var cachedPhoto = new CachedPhoto(item.Stamp, photoText, null, string.Empty, ConfirmedContextKey: contexts.GetValueOrDefault(item.Path)?.DependencyKey);
                    await Checkpoint(item.Path, cachedPhoto);
                    Report(AnalysisPhase.Analyze, 0, files.Count, item.Path, advance: true);
                }
            }
            catch(Exception ex) {
                Console.WriteLine($"[{ex.GetType().Name}] {ex.Source} : {ex.Message}");
                linked.Cancel(); throw;
            }
        }, ct)).ToArray();
        var workers = Task.WhenAll(consumers.Append(producer));
        try { await workers; }
        catch
        {
            // Await propagates only one failure. Preserve its type and stack for existing callers.
            if (workers.Exception is { InnerExceptions.Count: > 1 } failures)
                parallelFailures?.Invoke(failures);
            throw;
        }
        // Barrier: every image has been read and analyzed before context/revision/writes.
        var timing = System.Diagnostics.Stopwatch.StartNew();
        if (references != null && references.Report.Analyzed != 0) await references.BarrierAsync(ct);
        if (references is { Consolidation.Enabled: false })
        {
            foreach (var path in files)
            {
                var photo = state.Photos[path];
                if (photo.Revised == null)
                    await Checkpoint(path, photo with { Revised = photo.Initial, ContextKey = "", Sidecar = null });
            }
        }
        else
        {
            var observations = files.Select(f => references != null ? references.Observation(f, state.Photos[f]) : annotations.TryGetValue(f, out var names)
                ? JsonSerializer.Serialize(new { observation = state.Photos[f].Initial, confirmed_names = JsonSerializer.Deserialize<string[]>(names) })
                : JsonSerializer.Serialize(state.Photos[f].Initial)).ToList();
            if (references != null) references.Report.ObservationsMs = timing.Elapsed.TotalMilliseconds;
            timing.Restart();
            var contextKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", observations))));
            if (annotations.Count > 0)
                contextKey += Hash(JsonSerializer.Serialize(files.Select(path => contexts.GetValueOrDefault(path)?.DependencyKey)));
            if (references != null)
            {
                if (references.ConsolidationKey.Length != 0)
                    contextKey = Hash(contextKey + references.ConsolidationKey);
                contextKey += Hash(JsonSerializer.Serialize(new
                {
                    profile = "IC-aliases/5-leaf-facts/1-documentary/1", references.Collective, settings.ContextBatchChars, scope = files.Select(f => new { Path = f, state.Photos[f].References })
                }));
                if (state.ContextInputKey != contextKey && references.RestoreSummary(contextKey, state) is { } restored)
                {
                    state.Context = restored;
                    state.ContextInputKey = contextKey;
                }
                if (state.ContextInputKey == contextKey && state.Context != null)
                {
                    state.Context = ReferenceSummary.Validate(state.Context, [], true);
                    references.CheckLinks(state.Context);
                }
            }
            log?.Invoke("Synthèse du contexte de la série");
            completed = 0;
            var cachedContext = state.ContextInputKey == contextKey && state.Context is not null;
            if (cachedContext && references != null) references.Report.ReusedSummaries++;
            Report(AnalysisPhase.Summarize, 1, 0, indeterminate: !cachedContext);
            if (!cachedContext) await BeginWorkAsync(ct);
            if (!cachedContext && state.SummaryInputKey != contextKey)
            {
                state.SummaryInputKey = contextKey;
                state.SummaryBatches.Clear();
            }
            if (!cachedContext && references != null) state.LocalFacts = new();
            var context = cachedContext
                ? state.Context! : references is { Collective: false } ? """{"context":"Observation locale uniquement"}""" : await SummarizeTree(observations, settings, state, store, ct);
            if (references != null && !cachedContext) await references.BarrierAsync(ct);
            if (!cachedContext)
            {
                state.ContextInputKey = contextKey;
                state.Context = context;
                state.SummaryBatches.Clear();
                await store.SaveAsync(state, ct);
            }
            if (references != null) references.Report.SummaryMs = timing.Elapsed.TotalMilliseconds;
            // Include actual synthesis output so cached revisions are reused only for the same context.
            contextKey += Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context)));
            // The global summary key fences the reduction. Each revision consumes only its own inputs.
            var localContexts = references == null ? null : files.Select((path, i) =>
                (path, text: references.Local(path, state, observations[i]),
                 key: Hash(observations[i] + references.ConsolidationKey) + Hash(JsonSerializer.Serialize(state.Photos[path].References))))
                .ToDictionary(x => x.path);
            Report(AnalysisPhase.Revise, 2, files.Count);
            await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = settings.AiWorkers, CancellationToken = ct }, async (path, token) =>
            {
                CachedPhoto item;
                await stateGate.WaitAsync(token);
                try { item = state.Photos[path]; } finally { stateGate.Release(); }
                var revisionKey = localContexts == null ? contextKey : localContexts[path].key + Hash(localContexts[path].text);
                if (item.ContextKey == revisionKey && IsUsable(item.Revised))
                {
                    if (references != null) Interlocked.Increment(ref references.Report.ReusedRevisions);
                    Report(AnalysisPhase.Revise, 2, files.Count, path, advance: true);
                    return;
                }
                await BeginWorkAsync(token);
                log?.Invoke($"Révision : {path}");
                ConversationScope.Current.Value = new(path);
                if (references != null)
                {
                    var result = await references.ReviseAsync(path, item, localContexts![path].text, settings.Instruction, token);
                    await Checkpoint(path, item with { Revised = result, ContextKey = revisionKey, Sidecar = null });
                    Report(AnalysisPhase.Revise, 2, files.Count, path, advance: true);
                    return;
                }
                var revised = await fixture!.ReviseAsync(item.Initial, context, settings.Instruction, token);
                if (!revised.Validate(out var problem)) throw new InvalidDataException(problem);
                await Checkpoint(path, item with { Revised = revised, ContextKey = contextKey, Sidecar = null });
                Report(AnalysisPhase.Revise, 2, files.Count, path, advance: true);
            });
        }
        // Fail before any write if a source changed during inference.
        completed = 0;
        Report(AnalysisPhase.Verify, 3, files.Count);
        foreach (var path in files)
        {
            ct.ThrowIfCancellationRequested();
            VerifySource(path, state.Photos[path].Stamp);
            if (references != null)
            {
                await references.VerifyAsync(path, ct);
                if (dryRun) await references.PublishAsync(path, state.Photos[path], state, true, ct);
            }
            if (!dryRun) VerifyContext(path);
            Report(AnalysisPhase.Verify, 3, files.Count, path, advance: true);
        }
        if (dryRun)
        {
            log?.Invoke("Simulation terminée : aucun XMP écrit.");
        }
        else
        {
            completed = 0;
            timing.Restart();
            int publicationIndex = 0;
            Report(AnalysisPhase.Write, 4, files.Count);
            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                if (references != null && publicationIndex > 0 && publicationIndex % ((files.Count + 3) / 4) == 0 &&
                    (references.Report.Analyzed + references.Report.Summaries + references.Report.Revised +
                     references.Report.Created + references.Report.Modified > 0))
                    await references.BarrierAsync(ct);
                publicationIndex++;
                var photo = state.Photos[path];
                var sidecar = Path.GetFullPath(factory.SidecarPath(path));
                var revisionHash = Hash(JsonSerializer.Serialize(photo.Revised));

                VerifySource(path, photo.Stamp);
                VerifyContext(path);
                if (references == null && photo.Sidecar is { } saved && saved.Path == sidecar && saved.RevisionHash == revisionHash &&
                    await MatchesSidecarAsync(sidecar, saved.ContentHash, ct))
                {
                    VerifySource(path, photo.Stamp);
                    reusedWrites++;
                    Report(AnalysisPhase.Write, 4, files.Count, path, advance: true, fileChanged: false);
                    continue;
                }

                await BeginWorkAsync(ct);
                log?.Invoke($"XMP : {sidecar}");
                VerifySource(path, photo.Stamp);
                VerifyContext(path);
                var result = references != null ? await references.PublishAsync(path, photo, state, false, ct)
                    : await factory.Open(path).EnsureMetadataAsync(photo.Revised!, photo.Initial.ExifData, ct);
                if (!result.Changed) reusedWrites++;
                Report(AnalysisPhase.Write, 4, files.Count, path, advance: true, fileChanged: result.Changed);
                VerifySource(path, photo.Stamp);
                if (result.ContentHash is { } hash)
                {
                    if (references != null && !result.Changed && photo.Sidecar == null && references.Report.Analyzed == 0 &&
                        references.Report.Revised == 0 && references.Report.Summaries == 0) continue;
                    state.Photos[path] = photo with { Sidecar = new(sidecar, revisionHash, hash) };
                    await store.SaveAsync(state, ct);
                }
                if (sidecarPublished is not null && (references == null || result.Changed))
                    await sidecarPublished(path, ct);
                if (references != null && result.Changed) await references.VerifyAsync(path, ct);
            }

            if (references != null) references.Report.PublicationMs = timing.Elapsed.TotalMilliseconds;
            // Recheck earlier sources after later sidecars have been published.
            completed = 0;
            Report(AnalysisPhase.VerifyFinal, 5, files.Count);
            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                VerifySource(path, state.Photos[path].Stamp);
                VerifyContext(path);
                if (references != null) await references.VerifyAsync(path, ct);
                Report(AnalysisPhase.VerifyFinal, 5, files.Count, path, advance: true);
            }
        }
        ct.ThrowIfCancellationRequested();
        if (references != null)
        {
            references.Report.SerializedBytes = references.Report.WrittenBytes = store.Bytes;
            references.Report.MaxBytes = store.MaxBytes;
            references.Report.SerializationMs = store.SerializationMs;
            references.Report.WriteMs = store.WriteMs;
            references.Report.LockMs = store.LockMs;
            references.Report.Checkpoints = store.Saves;
            references.Report.CheckpointMs = store.SaveMilliseconds;
        }
        completed = files.Count;
        if (reportCompletion) Report(AnalysisPhase.Complete, plannedStages, files.Count);
    }
    /// <summary>Validates cached results without mutating records while a checkpoint may serialize them.</summary>
    private static bool IsUsable(PhotoText? text) =>
        text is { Keywords.Length: > 0 } && text.Validate(out _, requireKeywords: false) &&
        text.Keywords.All(keyword => !string.IsNullOrWhiteSpace(keyword));

    /// <summary>Verifies the source again immediately before or after a sidecar operation.</summary>
    private static void VerifySource(string path, SourceStamp stamp)
    {
        if (SourceStamp.Read(path) != stamp) throw new IOException($"Image modifiée : {path}");
    }

    /// <summary>Tests the identity of an existing sidecar, treating a missing file as a cache miss.</summary>
    private static async Task<bool> MatchesSidecarAsync(string path, string expected, CancellationToken ct)
    {
        try
        {
            // Hash the sidecar stream without retaining a second in-memory copy.
            await using var input = File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(input, ct)) == expected;
        }
        catch (FileNotFoundException) { return false; }
    }

    /// <summary>Hashes a UTF-8 checkpoint dependency.</summary>
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// Recursively summarizes image observations by grouping them into batches and generating AI summaries.
    /// Continues summarizing until a single context string is produced or the limit is exceeded.
    /// </summary>
    /// <param name="items">List of observation text strings to summarize</param>
    /// <param name="settings">Pipeline settings including context batch character limit</param>
    /// <param name="ct">CancellationToken to cancel the operation</param>
    /// <returns>A single consolidated context string</returns>
    /// <exception cref="InvalidDataException">When observations exceed context limits or summaries don't shrink</exception>
    private async Task<string> SummarizeTree(List<string> items, RunSettings settings, RunState state, StateStore store, CancellationToken ct)
    {
        var filesByObservation = references?.ObservationPaths;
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
            foreach (var group in batches)
            {
                ct.ThrowIfCancellationRequested();
                var key = Hash(JsonSerializer.Serialize(group));
                if (!state.SummaryBatches.TryGetValue(key, out var summary))
                {
                    if (references != null) references.Report.Summaries++;
                    ConversationScope.Current.Value = new($"Lot {depth + 1}.{summaries.Count + 1} · {group.Count} éléments");
                    summary = references == null ? await fixture!.SummarizeAsync(group, settings.Instruction, ct)
                        : await references.Model.SummarizeReferencesAsync(group, settings.Instruction, false, ct);
                    if (references != null)
                    {
                        summary = ReferenceSummary.Validate(summary, group, false);
                        references.CheckLinks(summary);
                        if (depth == 0)
                            foreach (var item in group)
                                await references.VerifyAsync(filesByObservation![item], ct);
                    }
                    if (batches.Count > 1 && summary.Length <= settings.ContextBatchChars &&
                        state.SummaryBatches.Count < 1024)
                    {
                        state.SummaryBatches[key] = summary;
                        await store.SaveAsync(state, ct);
                    }
                }
                else if (references != null) references.Report.ReusedSummaries++;
                if (references != null)
                {
                    summary = ReferenceSummary.Validate(summary, group, false);
                    references.CheckLinks(summary);
                    if (depth == 0) ReferenceSummary.Collect(summary, state.LocalFacts!);
                    if (batches.Count == 1) summary = ReferenceSummary.Validate(summary, group, true);
                }
                summaries.Add(summary);
            }
            if (summaries.Count == 1) return summaries[0];
            if (summaries.Count >= items.Count && summaries.Sum(x => x.Length) >= items.Sum(x => x.Length))
                throw new InvalidDataException("La synthèse ne réduit pas les textes ; augmenter --context-batch-chars.");
            items = summaries;
        }
        throw new InvalidDataException("Trop de niveaux de synthèse.");
    }
}
