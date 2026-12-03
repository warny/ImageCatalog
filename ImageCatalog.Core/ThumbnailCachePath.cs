namespace ImageCatalog.Core;

/// <summary>Defines the reserved read-only thumbnail cache segment shared by selection and persistence.</summary>
public static class ThumbnailCachePath
{
    public const string DirectoryName = ".thumb";

    /// <summary>Recognizes the reserved directory on local and network paths.</summary>
    public static bool IsDirectory(ReadOnlySpan<char> name) =>
        name.Equals(DirectoryName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks path segments, including when a cache directory is selected directly.</summary>
    public static bool ContainsDirectory(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(name => IsDirectory(name));
}
