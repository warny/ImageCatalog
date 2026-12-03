using System.IO;

namespace ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Providers;

/// <summary>Resolves the NAS convention without changing the original basename or extension.</summary>
public sealed class NasThumbnailIndex
{
    private readonly Dictionary<string, string> exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> folded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Indexes the immediate names and records ambiguous case-insensitive matches.</summary>
    public NasThumbnailIndex(IEnumerable<string> files)
    {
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
        var name = Path.GetFileName(original) + ".jpg";
        return exact.TryGetValue(name, out var path) ? path : folded.GetValueOrDefault(name);
    }
}
