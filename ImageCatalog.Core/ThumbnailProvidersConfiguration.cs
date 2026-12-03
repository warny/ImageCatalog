using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ImageCatalog.Core;

/// <summary>Defines one read-only directory and its original-to-thumbnail naming rule.</summary>
public sealed record ThumbnailSubDirectory(string Name, string FileNamePattern)
{
    private static readonly Regex Variables = new(@"{(?:FileName|FileNameWithoutExtension|Extension)}",
        RegexOptions.CultureInvariant);

    /// <summary>Substitutes known tokens in one pass so braces in original filenames remain literal.</summary>
    public string ResolveFileName(string original) => Variables.Replace(FileNamePattern, match => match.Value switch
    {
        "{FileName}" => Path.GetFileName(original),
        "{FileNameWithoutExtension}" => Path.GetFileNameWithoutExtension(original),
        _ => Path.GetExtension(original)
    });

    /// <summary>Returns the computed filename only if it is a safe, nonempty portable segment.</summary>
    public string? ResolveSafeFileName(string original)
    {
        var name = ResolveFileName(original);
        return ThumbnailProvidersConfiguration.IsSafeSegment(name) ? name : null;
    }

    /// <summary>Validates literal characters, recognized tokens, and the resulting filename shape.</summary>
    internal bool IsValid() =>
        ThumbnailProvidersConfiguration.IsSafeSegment(Name) &&
        !string.IsNullOrWhiteSpace(FileNamePattern) &&
        Variables.Replace(FileNamePattern, "x").IndexOfAny(['{', '}']) < 0 &&
        ThumbnailProvidersConfiguration.IsSafeSegment(ResolveFileName("photo.JPG")) &&
        ThumbnailProvidersConfiguration.IsSafeSegment(ResolveFileName("photo"));
}

/// <summary>Stores an immutable ordered snapshot shared by both application entry points.</summary>
public sealed class ThumbnailProvidersConfiguration
{
    private static readonly Lazy<ThumbnailProvidersConfiguration> Installed = new(() =>
        Load(Path.Combine(AppContext.BaseDirectory, "thumbnail-providers.json")));
    public static ThumbnailProvidersConfiguration Current => Installed.Value;
    public static ThumbnailProvidersConfiguration Default { get; } = new([new(".thumb", "{FileName}.jpg")]);

    public IReadOnlyList<ThumbnailSubDirectory> SubDirectories { get; }

    /// <summary>Owns validated definitions and exposes them in lookup order.</summary>
    private ThumbnailProvidersConfiguration(ThumbnailSubDirectory[] definitions) =>
        SubDirectories = Array.AsReadOnly(definitions);

    /// <summary>Reads the installed JSON once, treating only an absent file as the default configuration.</summary>
    public static ThumbnailProvidersConfiguration Load(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            return Parse(input);
        }
        catch (FileNotFoundException) { return Default; }
        catch (DirectoryNotFoundException) { return Default; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            throw new InvalidDataException($"Configuration des miniatures invalide ou inaccessible : {path}. {ex.Message}", ex);
        }
    }

    /// <summary>Deserializes and validates the whole configuration before exposing any rule.</summary>
    private static ThumbnailProvidersConfiguration Parse(Stream input)
    {
        var data = JsonSerializer.Deserialize<ConfigurationData>(input, new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false
        });
        if (data?.SubDirectories is not { } definitions ||
            definitions.Any(definition => definition is null || !definition.IsValid()))
            throw new InvalidDataException("SubDirectories doit contenir des noms et des motifs de fichier valides.");
        if (definitions.Select(definition => definition.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != definitions.Length)
            throw new InvalidDataException("Un sous-répertoire de miniatures est déclaré plusieurs fois.");
        return new(definitions);
    }

    /// <summary>Matches a complete segment using the same case-insensitive policy on all volumes.</summary>
    public bool IsDirectory(ReadOnlySpan<char> name)
    {
        foreach (var definition in SubDirectories)
            if (name.Equals(definition.Name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Checks an absolute path for declared cache segments.</summary>
    public bool ContainsDirectory(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(name => IsDirectory(name));

    /// <summary>Rejects unsafe portable names, Win32 aliases, alternate streams and traversal.</summary>
    internal static bool IsSafeSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || value[^1] is ' ' or '.' ||
            value.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c))) return false;
        var stem = value.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[^1]));
    }

    /// <summary>Represents the configuration document before validation.</summary>
    private sealed record ConfigurationData(ThumbnailSubDirectory[]? SubDirectories);
}
