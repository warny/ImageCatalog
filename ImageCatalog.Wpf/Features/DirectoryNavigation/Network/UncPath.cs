namespace ImageCatalog.Wpf.Features.DirectoryNavigation.Network;

/// <summary>Parses Windows UNC paths independently of the host operating system.</summary>
public sealed record UncPath(string Server, string? Share, IReadOnlyList<string> Directories)
{
    public string ServerPath => @"\\" + Server;
    public string? SharePath => Share is null ? null : ServerPath + "\\" + Share;

    /// <summary>Recognizes standard UNC paths, allowing an incomplete server or share for suggestions.</summary>
    public static bool TryParse(string text, out UncPath path)
    {
        path = null!;
        var normalized = text.Replace('/', '\\');
        if (!normalized.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        normalized = normalized[2..].TrimEnd('\\');
        var parts = normalized.Length == 0 ? [] : normalized.Split('\\');
        if (parts.Any(part => part.Length == 0 || part.IndexOfAny(['?', '*', ':', '"', '<', '>', '|']) >= 0 ||
            part is "." or "..")) return false;
        path = new(parts.FirstOrDefault() ?? "", parts.ElementAtOrDefault(1), parts.Skip(2).ToArray());
        return true;
    }

    /// <summary>Returns the last Windows path component, including on non-Windows test hosts.</summary>
    public static string Leaf(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        return trimmed[(trimmed.LastIndexOfAny(['\\', '/']) + 1)..];
    }

    /// <summary>Provides a case-insensitive lookup key without a trailing separator.</summary>
    public static string Identity(string path) => path.Replace('/', '\\').TrimEnd('\\');
}
