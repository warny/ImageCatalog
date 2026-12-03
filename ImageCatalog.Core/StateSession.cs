namespace ImageCatalog.Core;

/// <summary>Owns a checkpoint store and its exclusive per-file lease.</summary>
public sealed class StateSession : IDisposable
{
    private readonly FileStream lease;
    private FileStream? selectionLease;

    /// <summary>Transfers ownership of the opened store and lock.</summary>
    private StateSession(string path, FileStream lease, StateStore store, RunState state)
    {
        Path = path;
        this.lease = lease;
        Store = store;
        State = state;
    }

    public string Path { get; }
    public StateStore Store { get; }
    public RunState State { get; }

    /// <summary>Normalizes an artifact path and rejects reserved names before any filesystem change.</summary>
    public static string Resolve(string path, string directory, IEnumerable<string> imageExtensions)
    {
        return Validate(System.IO.Path.GetFullPath(path, System.IO.Path.GetFullPath(directory)), imageExtensions, isState: true);
    }

    /// <summary>Acquires the checkpoint lease, checks the configuration key and releases resources on failure.</summary>
    public static async Task<StateSession> OpenAsync(string path, string key, IImageFileFactory factory,
        IReadOnlyList<string> files, IEnumerable<string> imageExtensions, CancellationToken token)
    {
        path = Validate(System.IO.Path.GetFullPath(path), imageExtensions, isState: true);
        var lockPath = Validate(path + ".lock", imageExtensions);
        ValidateCollisions([path, lockPath], factory, files, token);

        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        RejectLink(path);
        RejectLink(lockPath);
        var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = new StateStore(path);
        try
        {
            var state = await store.LoadAsync(key, token);
            return new(path, lease, store, state);
        }
        catch
        {
            store.Dispose();
            lease.Dispose();
            throw;
        }
    }

    /// <summary>Finds the latest active generation for this series and configuration and acquires its lease.</summary>
    public static async Task<StateSession> OpenActiveAsync(string configuredPath, string key, bool force,
        IImageFileFactory factory, IReadOnlyList<string> files, IEnumerable<string> extensions, CancellationToken token)
    {
        configuredPath = Validate(System.IO.Path.GetFullPath(configuredPath), extensions, isState: true);
        var guardPath = Validate(configuredPath + ".selection.lock", extensions);
        ValidateCollisions([guardPath], factory, files, token);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(configuredPath)!);
        RejectLink(guardPath);
        var guard = new FileStream(guardPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var session = await SelectAsync(configuredPath, key, force, factory, files, extensions, token);
            session.selectionLease = guard;
            return session;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    /// <summary>Selects a generation while the configured path's selection lease is held.</summary>
    private static async Task<StateSession> SelectAsync(string configuredPath, string key, bool force,
        IImageFileFactory factory, IReadOnlyList<string> files, IEnumerable<string> extensions, CancellationToken token)
    {
        var folder = System.IO.Path.GetDirectoryName(configuredPath)!;
        var prefix = $"{System.IO.Path.GetFileName(configuredPath)}.reanalyse-{key}-";
        if (!force)
        {
            if (Directory.Exists(folder))
            {
                var legacyPrefix = $"{System.IO.Path.GetFileNameWithoutExtension(configuredPath)}.reanalyse-";
                var candidates = Directory.EnumerateFiles(folder)
                    .Select(path => (Path: path, Rank: GenerationRank(path, prefix, legacyPrefix)))
                    .Where(candidate => candidate.Rank is not null)
                    .OrderByDescending(candidate => candidate.Rank, StringComparer.Ordinal)
                    .ThenByDescending(candidate => candidate.Path, StringComparer.Ordinal);
                foreach (var candidate in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    try { return await StateSession.OpenAsync(candidate.Path, key, factory, files, extensions, token); }
                    catch (StateConfigurationMismatchException) { }
                }
            }

            try { return await OpenAndReserveAsync(configuredPath, key, factory, files, extensions, token); }
            catch (StateConfigurationMismatchException)
            {
                // A shared absolute preference may already belong to another series or configuration.
            }
        }

        var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfffffff", System.Globalization.CultureInfo.InvariantCulture);
        var path = System.IO.Path.Combine(folder, $"{prefix}{timestamp}-{Guid.NewGuid():N}.json");
        return await OpenAndReserveAsync(path, key, factory, files, extensions, token);
    }

    /// <summary>Persists a newly allocated generation before the first analysis starts.</summary>
    private static async Task<StateSession> OpenAndReserveAsync(string path, string key, IImageFileFactory factory,
        IReadOnlyList<string> files, IEnumerable<string> extensions, CancellationToken token)
    {
        var session = await OpenAsync(path, key, factory, files, extensions, token);
        try
        {
            if (!File.Exists(path)) await session.Store.SaveAsync(session.State, token);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>Extracts a sortable timestamp from a current or legacy reanalysis filename.</summary>
    private static string? GenerationRank(string path, string prefix, string legacyPrefix)
    {
        if (!path.EndsWith(".json", StringComparison.Ordinal)) return null;
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        if (name.StartsWith(prefix, StringComparison.Ordinal) &&
            name.Length == prefix.Length + 54 && name[prefix.Length + 21] == '-' &&
            DateTime.TryParseExact(name.AsSpan(prefix.Length, 21), "yyyyMMddHHmmssfffffff",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _) &&
            Guid.TryParseExact(name[(prefix.Length + 22)..], "N", out _))
            return name.Substring(prefix.Length, 21);

        if (!name.StartsWith(legacyPrefix, StringComparison.Ordinal) || name.Length != legacyPrefix.Length + 48 ||
            name[legacyPrefix.Length + 8] != '-' || name[legacyPrefix.Length + 15] != '-' ||
            !Guid.TryParseExact(name[(legacyPrefix.Length + 16)..], "N", out _))
            return null;

        var time = name.Substring(legacyPrefix.Length, 15);
        return DateTime.TryParseExact(time, "yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var legacy)
            ? legacy.ToString("yyyyMMddHHmmssfffffff", System.Globalization.CultureInfo.InvariantCulture)
            : null;
    }

    /// <summary>Runs the pipeline and finalizes a successful real run while its lease is still held.</summary>
    public async Task<RunCompletion> ExecuteAsync(CatalogPipeline pipeline, IReadOnlyList<string> files,
        RunSettings settings, bool dryRun, CancellationToken token, IProgress<AnalysisProgress>? progress = null)
    {
        if (files.Count == 0) return RunCompletion.NothingToDo;

        try
        {
            await pipeline.RunAsync(files, settings, Store, State, dryRun, token, progress, reportCompletion: false);
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            if (State.Lifecycle != RunLifecycle.Finalized && File.Exists(Path))
            {
                try
                {
                    var saved = await Store.LoadAsync(State.ConfigurationKey, CancellationToken.None);
                    if (saved.Lifecycle != RunLifecycle.Finalized)
                    {
                        saved.Lifecycle = RunLifecycle.Interrupted;
                        await Store.SaveAsync(saved, CancellationToken.None);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or StateConfigurationMismatchException)
                {
                    System.Diagnostics.Trace.TraceWarning("Impossible de marquer l’interruption de {0} : {1}", Path, ex.Message);
                }
            }
            throw;
        }

        if (dryRun) return RunCompletion.Simulated;

        return await FinalizeAsync();
    }

    /// <summary>Records terminal success and removes its checkpoint without releasing the lease.</summary>
    private async Task<RunCompletion> FinalizeAsync()
    {
        // Finish the terminal transition even if cancellation arrives during the checkpoint or deletion.
        try
        {
            RejectLink(Path);
            State.Lifecycle = RunLifecycle.Finalized;
            await Store.SaveAsync(State, CancellationToken.None);
            RejectLink(Path);
            File.Delete(Path);
            return RunCompletion.StateRemoved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, $"Écritures XMP terminées. Nettoyage de l’état incomplet : {Path} ({ex.Message})");
        }
    }

    /// <summary>Disposes the store before releasing its exclusive lock.</summary>
    public void Dispose()
    {
        Store.Dispose();
        lease.Dispose();
        selectionLease?.Dispose();
    }

    /// <summary>Rejects image, XMP, device, and ambiguous Windows artifact names.</summary>
    private static string Validate(string path, IEnumerable<string> imageExtensions, bool isState = false)
    {
        var name = System.IO.Path.GetFileName(path);
        if (name.Length == 0 || name != name.TrimEnd('.', ' ') ||
            (OperatingSystem.IsWindows() && (path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                path[System.IO.Path.GetPathRoot(path)!.Length..].Contains(':'))))
            throw new ArgumentException("Chemin d’état ou de verrou invalide.");
        var extension = System.IO.Path.GetExtension(name).TrimStart('.');
        if ((isState && extension.Equals("lock", StringComparison.OrdinalIgnoreCase)) ||
            extension.Equals("xmp", StringComparison.OrdinalIgnoreCase) ||
            imageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("L’état et son verrou doivent être distincts des images et des XMP.");
        return path;
    }

    /// <summary>Rejects symbolic links and reparse points at either artifact name.</summary>
    private static void RejectLink(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Les liens ne sont pas autorisés pour l’état ou son verrou.");
        }
        catch (FileNotFoundException) { }
    }

    /// <summary>Checks potential artifact aliases against the selected source and sidecar paths.</summary>
    private static void ValidateCollisions(string[] artifacts, IImageFileFactory factory,
        IReadOnlyList<string> files, CancellationToken token)
    {
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var source = System.IO.Path.GetFullPath(file);
            var sidecar = System.IO.Path.GetFullPath(factory.SidecarPath(file));
            if (artifacts.Any(artifact => Collides(artifact, source, sidecar)))
                throw new ArgumentException("L’état et ses verrous doivent être distincts des images et des XMP.");
        }
    }

    /// <summary>Compares an artifact path with the original and its sidecar using catalog path rules.</summary>
    private static bool Collides(string artifact, string image, string sidecar) =>
        string.Equals(artifact, image, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(artifact, sidecar, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Describes the outcome after the session has completed its persistence work.</summary>
public sealed record RunCompletion(bool StateDeleted, string? CleanupWarning = null)
{
    internal static RunCompletion NothingToDo { get; } = new(false);
    internal static RunCompletion Simulated { get; } = new(false);
    internal static RunCompletion StateRemoved { get; } = new(true);
}
