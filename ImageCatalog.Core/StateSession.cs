namespace ImageCatalog.Core;

/// <summary>Owns a checkpoint store and its exclusive per-file lease.</summary>
public sealed class StateSession : IDisposable
{
    private readonly FileStream lease;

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
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var source = System.IO.Path.GetFullPath(file);
            var sidecar = System.IO.Path.GetFullPath(factory.SidecarPath(file));
            if (Collides(path, source, sidecar) || Collides(lockPath, source, sidecar))
                throw new ArgumentException("L’état et son verrou doivent être distincts des images et des XMP.");
        }

        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        RejectLink(path);
        RejectLink(lockPath);
        var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = new StateStore(path);
        try
        {
            return new(path, lease, store, await store.LoadAsync(key, token));
        }
        catch
        {
            store.Dispose();
            lease.Dispose();
            throw;
        }
    }

    /// <summary>Disposes the store before releasing its exclusive lock.</summary>
    public void Dispose()
    {
        Store.Dispose();
        lease.Dispose();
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

    /// <summary>Compares an artifact path with the original and its sidecar using catalog path rules.</summary>
    private static bool Collides(string artifact, string image, string sidecar) =>
        string.Equals(artifact, image, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(artifact, sidecar, StringComparison.OrdinalIgnoreCase);
}
