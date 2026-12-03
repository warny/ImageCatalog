using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace ImageCatalog.Formats;

/// <summary>Enumerates catalog images using the same filters for desktop and command-line clients.</summary>
public static class ImageSelection
{
    public const string SupportedExtensions = "jpg;jpeg;png;gif;bmp";
    public static IReadOnlyList<string> ExtensionsForStateValidation { get; } = Array.AsReadOnly(SupportedExtensions.Split(';'));

    /// <summary>Validates filters and returns sorted paths from the requested directory.</summary>
    public static string[] Enumerate(string directory, CancellationToken token, bool recursive = false,
        string includeExtensions = SupportedExtensions, string excludeExtensions = "",
        string includePattern = "*", string excludePattern = "")
    {
        var include = Extensions(includeExtensions);
        var exclude = Extensions(excludeExtensions);
        if (include.Count == 0 || !include.IsSubsetOf(Extensions(SupportedExtensions)))
            throw new ArgumentException("Extensions acceptées : jpg, jpeg, png, gif, bmp.");
        var patterns = Split(includePattern);
        var regex = string.IsNullOrEmpty(excludePattern) ? null :
            new Regex(excludePattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        var paths = new List<string>();
        foreach (var path in Directory.EnumerateFiles(Path.GetFullPath(directory), "*",
                     recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
        {
            token.ThrowIfCancellationRequested();
            var extension = Path.GetExtension(path);
            if (!include.Contains(extension) || exclude.Contains(extension)) continue;
            var name = Path.GetFileName(path);
            if (patterns.Length > 0 && !patterns.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, name, true))) continue;
            if (regex?.IsMatch(name) == true) continue;
            paths.Add(path);
        }
        paths.Sort(StringComparer.Ordinal);
        return [.. paths];
    }

    /// <summary>Splits semicolon-delimited filters.</summary>
    private static string[] Split(string value) =>
        value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Normalizes common extension patterns to leading-dot form.</summary>
    private static HashSet<string> Extensions(string value) =>
        Split(value).Select(x => "." + x.TrimStart('*', '.')).ToHashSet(StringComparer.OrdinalIgnoreCase);
}
