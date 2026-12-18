using System.IO;
using System.Text.Json;

namespace ImageCatalog.Wpf.Features.Settings;

/// <summary>Persists user preferences separately from analysis checkpoints.</summary>
public interface IPreferencesStore
{
    /// <summary>Reads saved preferences or returns defaults when the file is absent.</summary>
    Task<CatalogPreferences> LoadAsync();
    /// <summary>Atomically saves validated user preferences.</summary>
    Task SaveAsync(CatalogPreferences preferences);
}

/// <summary>Stores application preferences in the local user profile.</summary>
public sealed class PreferencesStore(string path) : IPreferencesStore
{
    /// <inheritdoc />
    public Task<CatalogPreferences> LoadAsync() => Task.Run(async () =>
    {
        try
        {
            await using var stream = File.OpenRead(path);
            return await ReadAsync(stream);
        }
        catch (FileNotFoundException) { return new CatalogPreferences(); }
        catch (DirectoryNotFoundException) { return new CatalogPreferences(); }
    });

    /// <summary>Deserializes and validates a preferences stream.</summary>
    private static async Task<CatalogPreferences> ReadAsync(Stream stream)
    {
        var preferences = await JsonSerializer.DeserializeAsync<CatalogPreferences>(stream) ??
            throw new InvalidDataException("Le fichier de préférences est vide.");
        preferences.Validate();
        return preferences with { AuthorizedNamesUrl = preferences.SendReferenceNames == true ? preferences.AuthorizedNamesUrl ?? preferences.Url : null, PeopleGallery = (preferences.PeopleGallery ?? new()).Normalize() };
    }

    /// <inheritdoc />
    public Task SaveAsync(CatalogPreferences preferences) => Task.Run(async () =>
    {
        preferences.Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, preferences, new JsonSerializerOptions { WriteIndented = true });
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    });
}
