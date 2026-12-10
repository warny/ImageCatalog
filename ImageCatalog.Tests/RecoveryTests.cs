using System.Diagnostics;
using System.Security.Cryptography;
using System.Xml.Linq;
using ImageCatalog.Core;
using ImageCatalog.Formats;

namespace ImageCatalog.Tests;

/// <summary>Exercises the shared session with real sidecars and deterministic intelligence.</summary>
internal static class RecoveryTests
{
    /// <summary>Exercises interruption, restart, external changes and terminal cleanup.</summary>
    internal static async Task RunAsync(string root, string sample, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "recovery")).FullName;
        var files = CopyPhotos(folder, sample, 4);
        var writer = new XmpSidecarWriter();
        var factory = new ImageFileFactory(writer);
        var ai = new FixedIntelligence();
        var pipeline = new CatalogPipeline(factory, ai);
        var path = Path.Combine(folder, "state.json");
        var settings = new RunSettings(Readers: 1, AiWorkers: 1);
        var unrelated = Path.Combine(folder, "foreign.json");
        var orphan = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllTextAsync(unrelated, "foreign");
        await File.WriteAllTextAsync(orphan, "orphan");
        using var cancel = new CancellationTokenSource();

        using (var session = await OpenAsync())
        {
            await session.ExecuteAsync(pipeline, files, settings, true, default);
            try
            {
                using var second = await OpenAsync(force: true);
                assert(false, "Concurrent selection should reject a forced generation");
            }
            catch (IOException) { }
            var writes = new Observer(update =>
            {
                // The third sidecar has been published, but its checkpoint has not begun.
                if (update is { Phase: AnalysisPhase.Write, Completed: 3 }) cancel.Cancel();
            });
            try
            {
                await session.ExecuteAsync(pipeline, files, settings, false, cancel.Token, writes);
                assert(false, "Cancellation during the write phase must interrupt the session");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }

        assert(files.Take(3).All(file => File.Exists(writer.GetPath(file))) &&
            !File.Exists(writer.GetPath(files[3])), "An interrupted run leaves the published sidecars");
        var originalThird = await File.ReadAllBytesAsync(writer.GetPath(files[2]));
        File.Delete(writer.GetPath(files[0]));
        var changed = writer.GetPath(files[1]);
        var external = XDocument.Load(changed);
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace thirdParty = "https://example.test/metadata/";
        external.Descendants(dc + "title").Descendants(rdf + "li").Single().Value = "Autre titre";
        external.Descendants(rdf + "Description").Single().SetAttributeValue(thirdParty + "rating", "4");
        external.Save(changed);
        var requestsBeforeResume = ai.Requests;
        var updates = new List<AnalysisProgress>();
        using (var session = await OpenAsync())
        {
            assert(session.State.Lifecycle == RunLifecycle.Interrupted &&
                session.State.Photos[files[0]].Sidecar is not null &&
                session.State.Photos[files[2]].Sidecar is null, "Only durable write checkpoints survive cancellation");
            var outcome = await session.ExecuteAsync(pipeline, files, settings, false, default, new Observer(updates.Add));
            assert(outcome.StateDeleted && !File.Exists(path), "A successful real run removes only its own state");
        }

        assert(ai.Requests == requestsBeforeResume, "Restart with valid AI results makes no new AI requests");
        assert(updates.Count(update => update.FileChanged == true) == 3 &&
            updates.Single(update => update is { Phase: AnalysisPhase.Write, Completed: 3 }).FileChanged == false,
            "Missing and externally changed sidecars are written, while the uncheckpointed compliant one is reused");
        assert((await File.ReadAllBytesAsync(writer.GetPath(files[2]))).SequenceEqual(originalThird),
            "An idempotent retry leaves existing sidecar bytes untouched");
        assert(XDocument.Load(changed).Descendants().Attributes(thirdParty + "rating").Single().Value == "4" &&
            Directory.GetFiles(folder, "*.bak").Length == 1, "An external edit is merged and backed up exactly once");
        assert(File.Exists(unrelated) && File.Exists(orphan) && File.Exists(path + ".lock"),
            "Finalization preserves unrelated files, orphaned checkpoints and the stable lock");

        await File.WriteAllTextAsync(path, "{");
        try
        {
            using var invalid = await OpenAsync();
            assert(false, "Malformed JSON should fail explicitly");
        }
        catch (InvalidDataException ex)
        {
            assert(ex.Message.Contains(path) && File.Exists(path), "Malformed JSON is diagnosed and retained");
        }

        /// <summary>Opens a fresh session through the shared CLI and WPF selector.</summary>
        Task<StateSession> OpenAsync(bool force = false) =>
            StateSession.OpenActiveAsync(path, "recovery", force, factory, files, ["jpg"], default);
    }

    /// <summary>Exercises finalized-state retry and recovery after a failed atomic replacement.</summary>
    internal static async Task CheckFinalizationAsync(string root, string sample, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "terminal")).FullName;
        var files = CopyPhotos(folder, sample, 1);
        var factory = new ImageFileFactory(new XmpSidecarWriter());
        var ai = new FixedIntelligence();
        var pipeline = new CatalogPipeline(factory, ai);
        var path = Path.Combine(folder, "state.json");
        var settings = new RunSettings();

        using (var session = await OpenAsync())
        {
            await pipeline.RunAsync(files, settings, session.Store, session.State, false, default);
            session.State.Lifecycle = RunLifecycle.Finalized;
            await session.Store.SaveAsync(session.State, default);
            // Model a terminal checkpoint left behind after the successful XMP phase.
        }
        var requests = ai.Requests;
        using (var session = await OpenAsync())
        {
            var progress = new List<AnalysisProgress>();
            assert(session.State.Lifecycle == RunLifecycle.Finalized &&
                (await session.ExecuteAsync(pipeline, files, settings, false, default, new Observer(progress.Add))).StateDeleted &&
                progress.All(update => update.FileChanged != true) && ai.Requests == requests,
                "A finalized state retries cleanup without new AI calls or sidecar writes");
        }

        using var store = new StateStore(path);
        Directory.CreateDirectory(path);
        try
        {
            await store.SaveAsync(new RunState { ConfigurationKey = "terminal" }, default);
            assert(false, "Replacement of a directory should fail");
        }
        // Windows reports replacement of a directory as access denied.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Directory.Delete(path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await store.SaveAsync(new RunState { ConfigurationKey = "terminal" }, timeout.Token);
        assert(File.Exists(path) && Directory.GetFiles(folder, "*.tmp").Length == 0,
            "The state semaphore and owned temporary file are released after a failed replacement");

        /// <summary>Reopens the same terminal checkpoint with its exclusive lease.</summary>
        Task<StateSession> OpenAsync() => StateSession.OpenActiveAsync(path, "terminal", false, factory, files,
            ["jpg"], default);
    }

    /// <summary>Checks restart after the process exits without unwinding its session.</summary>
    internal static async Task CheckAbruptExitAsync(string root, string sample, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "abrupt")).FullName;
        var files = CopyPhotos(folder, sample, 2);
        var executable = Environment.ProcessPath!;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable) == "dotnet")
            start.ArgumentList.Add(typeof(RecoveryTests).Assembly.Location);
        start.ArgumentList.Add("--exit-during-write");
        start.ArgumentList.Add(folder);
        using var child = Process.Start(start)!;
        await child.WaitForExitAsync();
        assert(child.ExitCode == 73, "The child process exited before disposing its active session");

        var writer = new XmpSidecarWriter();
        var factory = new ImageFileFactory(writer);
        using var session = await StateSession.OpenActiveAsync(Path.Combine(folder, "state.json"), "abrupt", false,
            factory, files, ["jpg"], default);
        assert(session.State.Lifecycle == RunLifecycle.Incomplete &&
            session.State.Photos[files[0]].Sidecar is not null &&
            session.State.Photos[files[1]].Sidecar is null, "Abrupt exit leaves the last complete JSON resumable");

        var ai = new FixedIntelligence();
        var updates = new List<AnalysisProgress>();
        var outcome = await session.ExecuteAsync(new CatalogPipeline(factory, ai), files, new RunSettings(),
            false, default, new Observer(updates.Add));
        assert(outcome.StateDeleted && ai.Requests == 0 && updates.All(update => update.FileChanged != true) &&
            updates.Last().ReusedWrites == 2, "Restart after abrupt exit verifies both sidecars without rewriting");
    }

    /// <summary>Runs a child process that exits after publication and before writing the last checkpoint.</summary>
    internal static async Task ExitDuringWriteAsync(string folder)
    {
        var files = Directory.GetFiles(folder, "*.jpg").Order(StringComparer.Ordinal).ToArray();
        var factory = new ImageFileFactory(new XmpSidecarWriter());
        using var session = await StateSession.OpenActiveAsync(Path.Combine(folder, "state.json"), "abrupt", false,
            factory, files, ["jpg"], default);
        await session.ExecuteAsync(new CatalogPipeline(factory, new FixedIntelligence()), files, new RunSettings(),
            false, default, new Observer(update =>
            {
                if (update is { Phase: AnalysisPhase.Write, Completed: 2 }) Environment.Exit(73);
            }));
    }

    /// <summary>Checks that intermediate summaries survive a failure and depend on the selected observations.</summary>
    internal static async Task CheckIntermediateAsync(string root, string sample, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "summary")).FullName;
        var files = CopyPhotos(folder, sample, 4);
        var factory = new ImageFileFactory(new XmpSidecarWriter());
        var path = Path.Combine(folder, "state.json");
        var settings = new RunSettings(Readers: 1, AiWorkers: 1, ContextBatchChars: 2000);
        var ai = new FixedIntelligence(failSummaryAt: 2, longObservations: true);
        using (var session = await StateSession.OpenActiveAsync(path, "summary", false, factory, files, ["jpg"], default))
        {
            try
            {
                await session.ExecuteAsync(new CatalogPipeline(factory, ai), files, settings, true, default);
                assert(false, "The second intermediate synthesis must fail");
            }
            catch (IOException) { }
        }

        using (var session = await StateSession.OpenActiveAsync(path, "summary", false, factory, files, ["jpg"], default))
        {
            assert(session.State.SummaryBatches.Count == 1, "The first synthesis batch survives a failed later batch");
            var resumed = new FixedIntelligence();
            await session.ExecuteAsync(new CatalogPipeline(factory, resumed), files, settings, true, default);
            assert(resumed.Summaries == 4 && session.State.SummaryBatches.Count == 0,
                "The resumed tree reuses its first batch and frees intermediate results after global synthesis");
            var subset = files.Skip(1).ToArray();
            await session.ExecuteAsync(new CatalogPipeline(factory, resumed), subset, settings, true, default);
            assert(resumed.Summaries == 8,
                "Changing the selection invalidates the synthesis even when the remaining sources are unchanged");
        }
    }

    /// <summary>Exercises supersession across configured, current and legacy paths and interruptions.</summary>
    internal static async Task CheckSupersessionAsync(string root, string sample, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "generations")).FullName;
        var files = CopyPhotos(folder, sample, 1);
        var writer = new XmpSidecarWriter();
        var factory = new ImageFileFactory(writer);
        const string key = "generations";
        var path = Path.Combine(folder, "state.json");
        var settings = new RunSettings();
        var old = new FixedIntelligence(titlePrefix: "A");
        using (var session = await OpenAsync())
        {
            using var cancel = new CancellationTokenSource();
            await ExpectCancellationAsync(() => session.ExecuteAsync(new CatalogPipeline(factory, old), files, settings,
                true, cancel.Token, new Observer(update =>
                {
                    if (update is { Phase: AnalysisPhase.Analyze, Completed: 1 }) cancel.Cancel();
                })), assert);
        }
        using (var session = await OpenAsync())
        {
            assert(session.Path == path && session.State.Lifecycle == RunLifecycle.Interrupted,
                "The interrupted ordinary generation remains eligible before Force");
            await session.ExecuteAsync(new CatalogPipeline(factory, old), files, settings, true, default);
        }

        var legacy = Path.Combine(folder, $"state.reanalyse-20260101-000000-{Guid.NewGuid():N}.json");
        var ranked = Path.Combine(folder, $"state.json.reanalyse-{key}-202601010000000000000-{Guid.NewGuid():N}.json");
        var foreign = Path.Combine(folder, $"state.reanalyse-20260102-000000-{Guid.NewGuid():N}.json");
        File.Copy(path, legacy);
        File.Copy(path, ranked);
        using (var foreignStore = new StateStore(foreign))
            await foreignStore.SaveAsync(new RunState { ConfigurationKey = "other" }, default);
        var foreignBytes = await File.ReadAllBytesAsync(foreign);

        // A separate lease interrupts supersession after the older named generations have been replaced.
        using (var lease = await StateSession.OpenAsync(path, key, factory, files, ["jpg"], default))
        {
            try { using var blocked = await OpenAsync(force: true); assert(false, "Supersession must respect the prior lease"); }
            catch (IOException) { }
        }
        using (var store = new StateStore(legacy))
            assert((await store.LoadAsync(key, default)).Lifecycle == RunLifecycle.Superseded,
                "Partial supersession was persisted before the configured checkpoint became available");

        string replacementPath;
        var replacement = new FixedIntelligence(titlePrefix: "B");
        using (var session = await OpenAsync())
        {
            replacementPath = session.Path;
            assert(replacementPath != path && replacementPath != ranked && session.State.Photos.Count == 0 &&
                !session.State.SupersessionPending, "Ordinary reopen completes supersession and selects the empty replacement");
            try { using var concurrent = await OpenAsync(); assert(false, "Concurrent selection must fail"); }
            catch (IOException) { }
            using var cancel = new CancellationTokenSource();
            await ExpectCancellationAsync(() => session.ExecuteAsync(new CatalogPipeline(factory, replacement), files,
                settings, false, cancel.Token, new Observer(update =>
                {
                    if (update is { Phase: AnalysisPhase.Analyze, Completed: 1 }) cancel.Cancel();
                })), assert);
        }
        using (var session = await OpenAsync())
        {
            assert(session.Path == replacementPath && session.State.Photos[files[0]].Initial.Title.StartsWith("B "),
                "The interrupted forced generation resumes with its own results");
            var outcome = await session.ExecuteAsync(new CatalogPipeline(factory, replacement), files, settings, false, default);
            assert(outcome.StateDeleted && !File.Exists(replacementPath) &&
                (await File.ReadAllTextAsync(writer.GetPath(files[0]))).Contains("B "),
                "Completing the replacement publishes B and removes its JSON");
        }

        foreach (var previous in (string[])[path, legacy, ranked])
        {
            using var store = new StateStore(previous);
            var saved = await store.LoadAsync(key, default);
            assert(saved.Lifecycle == RunLifecycle.Superseded && saved.Photos[files[0]].Initial.Title.StartsWith("A "),
                "Superseded generations still contain their original data");
        }
        assert((await File.ReadAllBytesAsync(foreign)).SequenceEqual(foreignBytes), "Another configuration is unchanged");
        using (var next = await OpenAsync())
        {
            assert(next.State.Photos.Count == 0, "The next ordinary analysis starts fresh");
            await next.ExecuteAsync(new CatalogPipeline(factory, new FixedIntelligence(titlePrefix: "C")), files,
                settings, false, default);
            assert((await File.ReadAllTextAsync(writer.GetPath(files[0]))).Contains("C "), "Old results cannot overwrite the replacement");
        }

        /// <summary>Opens the generation family using the shared selection lease.</summary>
        Task<StateSession> OpenAsync(bool force = false) =>
            StateSession.OpenActiveAsync(path, key, force, factory, files, ["jpg"], default);
    }

    /// <summary>Checks the terminal branches with deterministic checkpoint and deletion failures.</summary>
    internal static async Task CheckTerminalFailuresAsync(string root, string sample, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "terminal-failures")).FullName;
        var files = CopyPhotos(folder, sample, 1);
        var writer = new XmpSidecarWriter();
        var factory = new ImageFileFactory(writer);
        var path = Path.Combine(folder, "state.json");
        var sidecar = writer.GetPath(files[0]);
        await writer.WriteAsync(files[0], new PhotoText("Ancien titre", "Ancienne description", ["mer", "lac", "arbre"]), null, default);
        var original = await File.ReadAllBytesAsync(files[0]);
        var ai = new FixedIntelligence();
        var pipeline = new CatalogPipeline(factory, ai);
        var settings = new RunSettings();

        using (var session = await OpenAsync())
        {
            var outcome = await session.ExecuteAsync(pipeline, files, settings, false, default, null,
                (_, _) => throw new IOException("terminal save failed"),
                _ => throw new InvalidOperationException("deletion must not follow a failed save"));
            var saved = await session.Store.LoadAsync("terminal", default);
            assert(!outcome.StateDeleted && outcome.CleanupWarning?.Contains("terminal save failed") == true &&
                saved.Lifecycle == RunLifecycle.Incomplete && saved.Photos[files[0]].Sidecar is not null,
                "Failed terminal save preserves the last AI and write checkpoint and returns a warning");
        }

        var afterWrites = ai.Requests;
        var published = await File.ReadAllBytesAsync(sidecar);
        var backup = Directory.GetFiles(folder, "*.bak").Single();
        var backupBytes = await File.ReadAllBytesAsync(backup);
        using (var session = await OpenAsync())
        {
            var outcome = await session.ExecuteAsync(pipeline, files, settings, false, default, null,
                session.Store.SaveAsync, _ => throw new UnauthorizedAccessException("deletion refused"));
            var saved = await session.Store.LoadAsync("terminal", default);
            assert(!outcome.StateDeleted && outcome.CleanupWarning?.Contains("deletion refused") == true &&
                saved.Lifecycle == RunLifecycle.Finalized && saved.Photos[files[0]].Sidecar is not null,
                "Failed deletion leaves a durable terminal checkpoint and returns the specific warning");
        }
        using (var session = await OpenAsync())
        {
            await session.ExecuteAsync(pipeline, files, settings, true, default);
            assert(session.State.Lifecycle == RunLifecycle.Finalized && File.Exists(path),
                "A simulation that finds no new work retains the terminal checkpoint");
            var outcome = await session.ExecuteAsync(pipeline, files, settings, false, default);
            assert(outcome.StateDeleted && ai.Requests == afterWrites && !File.Exists(path),
                "After both failures the locks can be reacquired and cleanup succeeds without new inference");
        }
        assert((await File.ReadAllBytesAsync(sidecar)).SequenceEqual(published) &&
            (await File.ReadAllBytesAsync(files[0])).SequenceEqual(original) &&
            Directory.GetFiles(folder, "*.bak").Single() == backup &&
            (await File.ReadAllBytesAsync(backup)).SequenceEqual(backupBytes), "Retries preserve XMP, backups and originals");

        /// <summary>Opens a fresh session to prove the previous locks were disposed.</summary>
        Task<StateSession> OpenAsync() => StateSession.OpenActiveAsync(path, "terminal", false, factory, files,
            ["jpg"], default);
    }

    /// <summary>Checks failures and final verification after resuming an existing checkpoint.</summary>
    internal static async Task CheckRevalidationAsync(string root, string sample, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "revalidation")).FullName;
        var files = CopyPhotos(folder, sample, 2);
        var writer = new XmpSidecarWriter();
        var factory = new ImageFileFactory(writer);
        var path = Path.Combine(folder, "state.json");
        var ai = new FixedIntelligence();
        var pipeline = new CatalogPipeline(factory, ai);
        var settings = new RunSettings();
        using (var session = await OpenAsync())
        {
            try
            {
                await session.ExecuteAsync(pipeline, files, settings, false, default, new Observer(update =>
                {
                    if (update is { Phase: AnalysisPhase.Write, Completed: 2 })
                        File.SetLastWriteTimeUtc(files[0], File.GetLastWriteTimeUtc(files[0]).AddMinutes(1));
                }));
                assert(false, "Final verification must catch changes to an earlier source");
            }
            catch (IOException ex)
            {
                assert(ex.Message.Contains(files[0]) && File.Exists(path),
                    "A late source change identifies the file and prevents deletion");
            }
        }

        using (var session = await OpenAsync())
        {
            using var cancel = new CancellationTokenSource();
            await ExpectCancellationAsync(() => session.ExecuteAsync(pipeline, files, settings, false, cancel.Token,
                new Observer(update => { if (update.Phase == AnalysisPhase.VerifyFinal) cancel.Cancel(); })), assert);
            var saved = await session.Store.LoadAsync("revalidation", default);
            assert(saved.Lifecycle == RunLifecycle.Interrupted && saved.Photos.Values.All(photo => photo.Sidecar is not null),
                "Cancellation in final verification retains every write checkpoint");
            var outcome = await session.ExecuteAsync(pipeline, files, settings, false, default, null,
                session.Store.SaveAsync, _ => throw new IOException("retain terminal"));
            assert(outcome.CleanupWarning is not null, "A terminal checkpoint is left for dependency revalidation");
        }

        File.SetLastWriteTimeUtc(files[0], File.GetLastWriteTimeUtc(files[0]).AddMinutes(1));
        using (var session = await OpenAsync())
        {
            using var cancel = new CancellationTokenSource();
            await ExpectCancellationAsync(() => session.ExecuteAsync(pipeline, files, settings, true, cancel.Token,
                new Observer(update =>
                {
                    if (update is { Phase: AnalysisPhase.Analyze, File: { } file } && file == files[0])
                    {
                        using var store = new StateStore(path);
                        assert(store.LoadAsync("revalidation", default).GetAwaiter().GetResult().Lifecycle == RunLifecycle.Incomplete,
                            "A changed source causes a terminal checkpoint to become incomplete before new checkpoints");
                        cancel.Cancel();
                    }
                })), assert);
            assert((await session.Store.LoadAsync("revalidation", default)).Lifecycle == RunLifecycle.Interrupted,
                "Interrupted new work on a terminal state is durably marked");
            await session.ExecuteAsync(pipeline, files, settings, false, default, null, session.Store.SaveAsync,
                _ => throw new IOException("retain terminal again"));
        }

        await File.WriteAllTextAsync(writer.GetPath(files[1]), "<malformed");
        using (var session = await OpenAsync())
        {
            try { await session.ExecuteAsync(pipeline, files, settings, false, default); assert(false, "Malformed XMP must fail"); }
            catch (System.Xml.XmlException) { }
            assert((await session.Store.LoadAsync("revalidation", default)).Lifecycle == RunLifecycle.Interrupted,
                "Sidecar failure after terminal revalidation marks the state interrupted");
            File.Delete(writer.GetPath(files[1]));
            assert((await session.ExecuteAsync(pipeline, files, settings, false, default)).StateDeleted,
                "Repairing the sidecar permits finalization");
        }

        /// <summary>Reopens the checkpoint family under both locks.</summary>
        Task<StateSession> OpenAsync() => StateSession.OpenActiveAsync(path, "revalidation", false, factory, files,
            ["jpg"], default);
    }

    /// <summary>Forces a secondary marking failure while the primary failure or cancellation unwinds.</summary>
    internal static async Task CheckPrimaryExceptionAsync(string root, string sample, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "primary-error")).FullName;
        var files = CopyPhotos(folder, sample, 1);
        var factory = new ImageFileFactory(new XmpSidecarWriter());
        foreach (var cancel in (bool[])[false, true])
        {
            var path = Path.Combine(folder, $"state-{cancel}.json");
            using var session = await StateSession.OpenActiveAsync(path, "primary", false, factory, files, ["jpg"], default);
            using var token = new CancellationTokenSource();
            Exception original = cancel ? new OperationCanceledException(token.Token) : new InvalidOperationException("original failure");
            try
            {
                await session.ExecuteAsync(new CatalogPipeline(factory, new FixedIntelligence()), files, new RunSettings(),
                    true, token.Token, new Observer(_ =>
                    {
                        File.WriteAllText(path, "{");
                        if (cancel) token.Cancel();
                        throw original;
                    }));
                assert(false, "Pipeline must propagate the primary exception");
            }
            catch (Exception ex) when (ReferenceEquals(ex, original))
            {
                assert(ex.StackTrace?.Contains(nameof(CheckPrimaryExceptionAsync)) == true &&
                    (await File.ReadAllTextAsync(path)) == "{",
                    "A malformed checkpoint during interruption marking preserves the original type, instance and stack");
            }
        }
    }

    /// <summary>Asserts that the operation terminates through cooperative cancellation.</summary>
    private static async Task ExpectCancellationAsync(Func<Task> run, Action<bool, string> assert)
    {
        try { await run(); assert(false, "Cancellation should have interrupted the run"); }
        catch (OperationCanceledException) { }
    }

    /// <summary>Measures the JSON serializer, replacement and restart for a prepared photo series.</summary>
    internal static async Task BenchmarkAsync(string root, string sample, int count, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, $"benchmark-{count}")).FullName;
        var files = CopyPhotos(folder, sample, count);
        var writer = new XmpSidecarWriter();
        var factory = new ImageFileFactory(writer);
        var path = Path.Combine(folder, "state.json");
        using var store = new StateStore(path);
        var state = new RunState { ConfigurationKey = new string('A', 64) };
        var ai = new FixedIntelligence();
        var pipeline = new CatalogPipeline(factory, ai);
        var settings = new RunSettings();
        await pipeline.RunAsync(files, settings, store, state, true, default);
        var initialRequests = ai.Requests;
        var withoutWrites = new FileInfo(path).Length;
        var timings = new List<double>(files.Length);
        long totalBytes = 0;
        foreach (var file in files)
        {
            var photo = state.Photos[file];
            var result = await writer.EnsureAsync(file, photo.Revised!, photo.Initial.ExifData, default);
            var revised = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(photo.Revised);
            state.Photos[file] = photo with
            {
                Sidecar = new(writer.GetPath(file), Convert.ToHexString(SHA256.HashData(revised)), result.ContentHash!)
            };
            var start = Stopwatch.GetTimestamp();
            await store.SaveAsync(state, default);
            timings.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            totalBytes += new FileInfo(path).Length;
        }

        var resumeStart = Stopwatch.GetTimestamp();
        var saved = await store.LoadAsync(state.ConfigurationKey, default);
        var reused = 0;
        await pipeline.RunAsync(files, settings, store, saved, false, default,
            new Observer(update => reused = update.ReusedWrites));
        var resumeMs = Stopwatch.GetElapsedTime(resumeStart).TotalMilliseconds;
        assert(saved.Photos.Count == count && saved.Photos.Values.All(photo => photo.Sidecar?.ContentHash.Length == 64) &&
            ai.Requests == initialRequests && reused == count, "The benchmark restart reuses all write and AI checkpoints");
        timings.Sort();
        var median = (timings[(count - 1) / 2] + timings[count / 2]) / 2;
        var p95 = timings[(count * 95 + 99) / 100 - 1];
        Console.WriteLine(FormattableString.Invariant(
            $"G14 | photos={count} initial_bytes={withoutWrites} final_bytes={new FileInfo(path).Length} cumulative_bytes={totalBytes} total_ms={timings.Sum():F1} median_ms={median:F2} p95_ms={p95:F2} resume_ms={resumeMs:F2} ai_skipped={initialRequests} xmp_skipped={reused}"));
    }

    /// <summary>Copies an actual JPEG fixture to individually named sources.</summary>
    private static string[] CopyPhotos(string folder, string sample, int count) =>
        Enumerable.Range(1, count).Select(i =>
        {
            var file = Path.Combine(folder, $"IMG_{i:D4}.jpg");
            File.Copy(sample, file);
            return file;
        }).ToArray();

    /// <summary>Forwards observations synchronously so interruption points are reproducible.</summary>
    private sealed class Observer(Action<AnalysisProgress> report) : IProgress<AnalysisProgress>
    {
        /// <inheritdoc />
        public void Report(AnalysisProgress value) => report(value);
    }

    /// <summary>Produces realistic text lengths without contacting a model.</summary>
    private sealed class FixedIntelligence(int failSummaryAt = 0, bool longObservations = false, string titlePrefix = "Promenade dans la vallée") : IPhotoIntelligence
    {
        private int requests;
        private int summaries;
        public int Requests => requests;
        public int Summaries => summaries;

        /// <inheritdoc />
        public Task<PhotoText> AnalyzeAsync(byte[] preview, string instruction, CancellationToken ct) =>
            RespondAsync(ct);

        /// <inheritdoc />
        public Task<PhotoText> ReviseAsync(PhotoText original, string context, string instruction, CancellationToken ct) =>
            RespondAsync(ct);

        /// <inheritdoc />
        public Task<string> SummarizeAsync(IReadOnlyList<string> analyses, string instruction, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref requests);
            if (Interlocked.Increment(ref summaries) == failSummaryAt) throw new IOException("Synthesis interrupted");
            return Task.FromResult("La série présente des paysages et des scènes de promenade, avec une lumière douce et des arrière-plans naturels.");
        }

        /// <summary>Returns a fresh validated response for each request.</summary>
        private Task<PhotoText> RespondAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var sequence = Interlocked.Increment(ref requests);
            const string description = "Un chemin longe une prairie bordée d’arbres. La lumière diffuse adoucit les reliefs et laisse deviner les contours des collines. Des herbes hautes au premier plan encadrent la vue et prolongent le chemin vers l’horizon.";
            var observations = longObservations ? string.Join(' ', Enumerable.Repeat(description, 4)) : description;
            return Task.FromResult(new PhotoText($"{titlePrefix} {sequence:D4}", observations,
                ["paysage", "prairie", "collines", "promenade", "lumière"]));
        }
    }
}
