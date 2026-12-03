using System.IO;
using ImageCatalog.Core;

namespace ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Providers;

/// <summary>Resolves configured thumbnail names with ordinal precedence and collision checks.</summary>
public sealed class SubDirectoryThumbnailIndex
{
    private readonly Dictionary<string, string> exact = new(StringComparer.Ordinal);
    private readonly ThumbnailSubDirectory definition;
    private readonly bool canEstablishExactMatch;
    private readonly HashSet<string> exactCollisions = new(StringComparer.Ordinal);
    private readonly HashSet<string> uniqueOriginals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> folded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Indexes the immediate names and records ambiguous case-insensitive matches.</summary>
    public SubDirectoryThumbnailIndex(IEnumerable<string> files, ThumbnailSubDirectory definition,
        IReadOnlyList<string>? originals)
    {
        this.definition = definition;
        canEstablishExactMatch = originals is not null || definition.FileNamePattern == "{FileName}.jpg";
        if (originals is not null)
        {
            var names = originals.Distinct(StringComparer.Ordinal).Select(definition.ResolveSafeFileName).OfType<string>().ToArray();
            foreach (var group in names.GroupBy(name => name, StringComparer.Ordinal))
                if (group.Count() > 1) exactCollisions.Add(group.Key);
            foreach (var group in names.GroupBy(name => name, StringComparer.OrdinalIgnoreCase))
                if (group.Count() == 1) uniqueOriginals.Add(group.Key);
        }

        foreach (var path in files)
        {
            var name = Path.GetFileName(path);
            if (!exact.TryAdd(name, path)) continue;
            if (!folded.TryAdd(name, path)) folded[name] = null;
        }
    }

    /// <summary>Finds the exact name first, then a unique case-insensitive match.</summary>
    public string? Find(string original)
    {
        var name = definition.ResolveSafeFileName(original);
        if (name is null || exactCollisions.Contains(name)) return null;
        if (canEstablishExactMatch && exact.TryGetValue(name, out var path)) return path;
        return uniqueOriginals.Contains(name) ? folded.GetValueOrDefault(name) : null;
    }
}
