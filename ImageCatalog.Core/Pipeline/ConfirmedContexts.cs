using System.Text.Json;

namespace ImageCatalog.Core;

/// <summary>Captures confirmed catalog names and detects their changes during processing.</summary>
internal sealed class ConfirmedContexts(Func<string, ConfirmedPhotographContext?>? read)
{
    private readonly Dictionary<string, ConfirmedPhotographContext?> captured = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> annotations = new(StringComparer.Ordinal);

    /// <summary>Indicates whether at least one photograph has confirmed names.</summary>
    public bool HasAnnotations => annotations.Count > 0;

    /// <summary>Captures the whole series before inference.</summary>
    public void Capture(IReadOnlyList<string> files, CancellationToken token)
    {
        if (read is null) return;
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            var context = read(path);
            captured[path] = context;
            if (context is { Names.Count: > 0 })
                annotations[path] = JsonSerializer.Serialize(context.Names);
        }
    }

    /// <summary>Returns the serialized confirmed names of a photograph.</summary>
    public string? Annotation(string path) => annotations.GetValueOrDefault(path);

    /// <summary>Returns the cache dependency of the captured names.</summary>
    public string? DependencyKey(string path) => captured.GetValueOrDefault(path)?.DependencyKey;

    /// <summary>Refuses an original replaced since the names were captured.</summary>
    public void VerifyStamp(string path, SourceStamp stamp)
    {
        if (captured.GetValueOrDefault(path) is { } context && context.SourceStamp != stamp)
            throw new IOException($"Original modifié depuis la capture du contexte nominatif : {path}");
    }

    /// <summary>Refuses semantic publication when its catalog dependency changed during processing.</summary>
    public void Verify(string path)
    {
        if (read is null) return;
        if (!IsSameDependency(captured.GetValueOrDefault(path), read(path)))
            throw new IOException($"Contexte nominatif modifié pour {path}. Reprendre l’analyse.");
    }

    /// <summary>Compares the names, location and source of two observations.</summary>
    private static bool IsSameDependency(ConfirmedPhotographContext? expected, ConfirmedPhotographContext? current) =>
        expected?.DependencyKey == current?.DependencyKey &&
        expected?.PhotographId == current?.PhotographId &&
        expected?.StorageRootId == current?.StorageRootId &&
        expected?.RelativePath == current?.RelativePath &&
        (expected is null || current is null || expected.SourceStamp == current.SourceStamp);
}
