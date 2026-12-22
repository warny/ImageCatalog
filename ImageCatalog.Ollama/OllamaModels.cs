using System.Net.Http.Json;
using System.Text.Json;

namespace ImageCatalog.Ollama;

/// <summary>Queries the installed models without starting inference.</summary>
public static class OllamaModels
{
    /// <summary>Returns distinct tags including their version suffixes.</summary>
    public static async Task<string[]> ListAsync(HttpClient client, CancellationToken token)
    {
        var root = await client.GetFromJsonAsync<JsonElement>("api/tags", token);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("models", out var models)
            || models.ValueKind != JsonValueKind.Array)
            throw new JsonException("Liste de modèles Ollama invalide.");
        var tags = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in models.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object &&
                (item.TryGetProperty("name", out var name) || item.TryGetProperty("model", out name)) &&
                name.ValueKind == JsonValueKind.String && name.GetString()?.Trim() is { Length: > 0 } tag)
                tags.Add(tag);
        }
        return [.. tags];
    }
}
