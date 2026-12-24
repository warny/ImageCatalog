using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace ImageCatalog.Ollama;

/// <summary>Maps persisted choices to Ollama's typed controls, preserving arbitrary named levels.</summary>
public static class Thinking
{
    /// <summary>Rejects invalid preference and command line values.</summary>
    public static string Validate(string value) =>
        string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.Any(char.IsControl)
            ? throw new ArgumentException("Niveau de réflexion invalide.") : value;

    /// <summary>Leaves model defaults to the server.</summary>
    public static object? Wire(string value) => Validate(value) switch
    {
        "default" => null,
        "true" => true,
        "false" => false,
        _ => value.StartsWith("level:", StringComparison.Ordinal) ? value[6..] : value
    };

    private const string Property = "think";

    /// <summary>Uses the standard effort when one exists, and a named property for the other levels.</summary>
    internal static void Apply(ChatOptions options, string value)
    {
        ReasoningEffort? effort = value switch
        {
            "false" => ReasoningEffort.None, "low" => ReasoningEffort.Low,
            "medium" => ReasoningEffort.Medium, "high" => ReasoningEffort.High, _ => null
        };
        if (effort != null) options.Reasoning = new() { Effort = effort };
        else if (Wire(value) is { } level) (options.AdditionalProperties ??= [])[Property] = level;
    }

    /// <summary>Converts the standard options to Ollama's control, with the closest level when none matches.</summary>
    internal static object? Wire(ChatOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(Property, out object? level) == true ? level : options?.Reasoning?.Effort switch
        {
            ReasoningEffort.None => false, ReasoningEffort.Low => "low", ReasoningEffort.Medium => "medium",
            ReasoningEffort.High or ReasoningEffort.ExtraHigh => "high", _ => null
        };

    /// <summary>Names a wire value in error messages.</summary>
    internal static string Describe(object? wire) => wire switch { null => "default", true => "true", false => "false", _ => wire.ToString()! };

    /// <summary>Escapes string levels that would otherwise collide with reserved choices.</summary>
    internal static string? Read(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False) return element.GetRawText();
        if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } name) return null;
        if (name is "default" or "true" or "false" || name.StartsWith("level:", StringComparison.Ordinal))
            name = "level:" + name;
        return name.Length <= 256 && !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl) ? name : null;
    }

    /// <summary>Labels the requested value without claiming the server applied it.</summary>
    public static string Label(string value) => value switch
    {
        "default" => "Par défaut du modèle", "false" => "Désactivée", "true" => "Activée",
        "low" => "Faible", "medium" => "Moyenne", "high" => "Élevée", _ => value
    };
}

/// <summary>Describes advertised values separately from legacy fallback controls.</summary>
public sealed record ThinkingCapabilities(string[] Values, string? Default, bool Detailed, bool Advertised)
{
    public static ThinkingCapabilities Unknown => new(["false", "true", "default"], null, false, false);

    /// <summary>Reports incompatible or unverifiable inheritance without changing the requested wire value.</summary>
    public string ReductionWarning(string visual, string selected)
    {
        bool inherited = string.IsNullOrWhiteSpace(selected);
        string value = inherited ? visual : selected;
        if (value == "default") return "";
        if (!Detailed && inherited) return $"Niveau hérité ({Thinking.Label(value)}) non vérifié pour ce modèle.";
        if (Values.Contains(value)) return "";
        string origin = inherited ? "hérité" : "conservé";
        return $"Niveau {origin} ({Thinking.Label(value)}) non proposé par ce modèle. Choisissez un niveau compatible.";
    }

    /// <summary>Reads the optional thinking metadata without inferring support from model names.</summary>
    internal static ThinkingCapabilities Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return Unknown;
        bool advertised = root.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array &&
            caps.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.String && c.GetString() == "thinking");
        if (!root.TryGetProperty("thinking", out var info) || info.ValueKind != JsonValueKind.Object)
            return Unknown with { Advertised = advertised };
        string? initial = info.TryGetProperty("default", out var d) ? Thinking.Read(d) : null;
        if (!info.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array)
            return Unknown with { Default = initial, Advertised = advertised };
        var levels = values.EnumerateArray().Select(Thinking.Read).OfType<string>().Distinct().ToArray();
        return levels.Length == 0 ? Unknown with { Default = initial, Advertised = advertised }
            : new([.. levels, "default"], initial, true, levels.Any(v => v != "false"));
    }
}

/// <summary>Bounded cache keyed by the exact server base URI and model tag.</summary>
public sealed class ThinkingCatalog
{
    private readonly Dictionary<(Uri, string), ThinkingCapabilities> cache = new();

    /// <summary>Queries the selected model once, unless a refresh was requested.</summary>
    public async Task<ThinkingCapabilities> GetAsync(HttpClient client, string model, bool refresh, CancellationToken token)
    {
        var key = (client.BaseAddress ?? throw new ArgumentException("Adresse Ollama absente."), model);
        lock (cache)
        {
            if (!refresh && cache.TryGetValue(key, out var saved)) return saved;
        }
        using var response = await client.PostAsJsonAsync("api/show", new { model }, token);
        response.EnsureSuccessStatusCode();
        var result = ThinkingCapabilities.Parse(await response.Content.ReadFromJsonAsync<JsonElement>(token));
        token.ThrowIfCancellationRequested();
        lock (cache)
        {
            if (cache.Count >= 64) cache.Remove(cache.Keys.First());
            cache[key] = result;
        }
        return result;
    }
}
