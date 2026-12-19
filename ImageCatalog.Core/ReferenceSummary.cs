using System.Text.Json;
using System.Text.Json.Serialization;

namespace ImageCatalog.Core;

/// <summary>Validates reductions against the actual input batch, including each photo-person-occurrence triple.</summary>
public static class ReferenceSummary
{
    /// <summary>A scoped observation that may flow through intermediate reductions only.</summary>
    private sealed record Fact(string Image, string Person, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Face, string Observation);

    /// <summary>Separates uncertain information from the common scene and isolated observations.</summary>
    private sealed record Summary(string Context, string? Places = null, string? Activities = null,
        string? Objects = null, string? Uncertain = null, Fact[]? Facts = null);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 6,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Indexes qualified evidence once, before higher reductions can omit it.</summary>
    internal static void Collect(string json, Dictionary<string, string> index)
    {
        foreach (var group in (JsonSerializer.Deserialize<Summary>(json, Options)!.Facts ?? []).GroupBy(f => f.Image))
            index[group.Key] = JsonSerializer.Serialize(group, Options);
    }

    /// <summary>Revalidates local evidence against its original projection on every resume.</summary>
    internal static string Local(string common, string? facts, string observation)
    {
        return facts == null ? common : Validate(Combine(common, facts), [observation], false);
    }

    /// <summary>Reconstructs the exact local revision payload for integrity checks.</summary>
    public static string Combine(string common, string? facts)
    {
        if (facts == null) return common;
        var local = JsonSerializer.Deserialize<Summary>(common, Options)! with
        {
            Facts = JsonSerializer.Deserialize<Fact[]>(facts, Options) ?? throw new InvalidDataException("Faits absents.")
        };
        return JsonSerializer.Serialize(local, Options);
    }

    /// <summary>Accepts a single pair of delimiters around a structured alias before checking the batch scope.</summary>
    private static string Unwrap(string value) =>
        value is ['[', .., ']'] ? value[1..^1] : value;

    /// <summary>Checks model and checkpoint content. The final cross-photo context cannot carry individual facts.</summary>
    public static string Validate(string json, IReadOnlyList<string> batch, bool final)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 16000) throw new InvalidDataException("Synthèse hors limites.");
        var result = JsonSerializer.Deserialize<Summary>(json, Options);
        if (result == null || string.IsNullOrWhiteSpace(result.Context) || result.Facts?.Length > 128)
            throw new InvalidDataException("Synthèse invalide.");
        foreach (var value in new[] { result.Context, result.Places, result.Activities, result.Objects, result.Uncertain })
            if (value != null) PersonReferences.ValidatePlain(value);
        if (result.Facts is { Length: > 0 } facts)
        {
            var allowed = new HashSet<(string, string, string?)>();
            foreach (var item in batch)
            {
                using var document = JsonDocument.Parse(item);
                var root = document.RootElement;
                if (root.TryGetProperty("image", out var image))
                {
                    foreach (var person in root.GetProperty("projection").GetProperty("persons").EnumerateArray())
                    {
                        string id = person.GetProperty("id").GetString()!;
                        allowed.Add((image.GetString()!, id, null));
                        foreach (var face in person.GetProperty("faces").EnumerateArray())
                            allowed.Add((image.GetString()!, id, face.GetString()));
                    }
                }
                else
                    foreach (var fact in JsonSerializer.Deserialize<Summary>(item, Options)!.Facts ?? [])
                        allowed.Add((fact.Image, fact.Person, fact.Face));
            }
            for (int i = 0; i < facts.Length; i++)
            {
                var value = facts[i] ?? throw new InvalidDataException("Observation absente.");
                var fact = value with { Image = Unwrap(value.Image), Person = Unwrap(value.Person),
                    Face = value.Face == null ? null : Unwrap(value.Face) };
                if (!allowed.Contains((fact.Image, fact.Person, fact.Face)) ||
                    string.IsNullOrWhiteSpace(fact.Observation))
                    throw new InvalidDataException("Observation hors du lot de synthèse.");
                PersonReferences.ValidatePlain(fact.Observation);
                facts[i] = fact;
            }
        }
        return JsonSerializer.Serialize(final ? result with { Facts = null } : result, Options);
    }
}
