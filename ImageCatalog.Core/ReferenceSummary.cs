using System.Text.Json;
using System.Text.Json.Serialization;

namespace ImageCatalog.Core;

/// <summary>Validates reductions against the actual input batch, including each photo-person-occurrence triple.</summary>
public static class ReferenceSummary
{
    /// <summary>A scoped observation that may flow through intermediate reductions only.</summary>
    private sealed record Fact(string Image, string? Person = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Face = null,
        [property: JsonRequired] string Observation = "");

    /// <summary>Separates uncertain information from the common scene and isolated observations.</summary>
    private sealed record Summary(string Context,
        [property: JsonConverter(typeof(DescriptorConverter))] string? Places = null,
        [property: JsonConverter(typeof(DescriptorConverter))] string? Activities = null,
        [property: JsonConverter(typeof(DescriptorConverter))] string? Objects = null,
        [property: JsonConverter(typeof(DescriptorConverter))] string? Uncertain = null, Fact[]? Facts = null);

    /// <summary>Accepts a list of descriptors from the model while keeping a single string in stored summaries.</summary>
    private sealed class DescriptorConverter : JsonConverter<string>
    {
        /// <summary>Reads one literal or a flat array of literals within the summary size limit.</summary>
        public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String) return reader.GetString();
            if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Texte ou liste de textes attendu.");
            var values = new List<string>();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                    return values.Count == 0 ? null : string.Join(", ", values);
                if (reader.TokenType != JsonTokenType.String) throw new JsonException("La liste doit contenir uniquement du texte.");
                var value = reader.GetString()!.Trim();
                if (value.Length > 0) values.Add(value);
            }
            throw new JsonException("Liste de textes incomplète.");
        }

        /// <summary>Retains the canonical representation used by checkpoints and XMP.</summary>
        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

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
        foreach (var value in new[] { result.Context, result.Places, result.Activities, result.Objects })
            if (value != null) PersonReferences.ValidatePlain(value);
        if (result.Facts is { Length: > 0 } || result.Uncertain?.Contains("[IC_", StringComparison.Ordinal) == true)
        {
            var allowed = ReadScope(batch);
            if (MentionsPerson(result.Uncertain, allowed)) result = result with { Uncertain = null };
            var facts = result.Facts ?? [];
            for (int i = 0; i < facts.Length; i++) facts[i] = CheckFact(facts[i], allowed);
        }
        if (result.Uncertain != null) PersonReferences.ValidatePlain(result.Uncertain);
        return JsonSerializer.Serialize(final ? result with { Facts = null } : result, Options);
    }

    /// <summary>Lists the photo, person and occurrence combinations present in the input batch.</summary>
    private static HashSet<(string Image, string? Person, string? Face)> ReadScope(IReadOnlyList<string> batch)
    {
        var allowed = new HashSet<(string Image, string? Person, string? Face)>();
        foreach (var item in batch)
        {
            using var document = JsonDocument.Parse(item);
            var root = document.RootElement;
            if (root.TryGetProperty("image", out var image))
                AddProjection(allowed, image.GetString()!, root.GetProperty("projection").GetProperty("persons"));
            else
                foreach (var fact in JsonSerializer.Deserialize<Summary>(item, Options)!.Facts ?? [])
                    allowed.Add((fact.Image, fact.Person, fact.Face));
        }
        return allowed;
    }

    /// <summary>Adds a photograph with each of its people and occurrences.</summary>
    private static void AddProjection(HashSet<(string Image, string? Person, string? Face)> allowed, string image, JsonElement persons)
    {
        allowed.Add((image, null, null));
        foreach (var person in persons.EnumerateArray())
        {
            string id = person.GetProperty("id").GetString()!;
            allowed.Add((image, id, null));
            foreach (var face in person.GetProperty("faces").EnumerateArray())
                allowed.Add((image, id, face.GetString()));
        }
    }

    /// <summary>Detects identity-specific uncertainty, which cannot be distributed as common series context.</summary>
    private static bool MentionsPerson(string? uncertainty, HashSet<(string Image, string? Person, string? Face)> allowed)
    {
        if (uncertainty?.Contains("[IC_", StringComparison.Ordinal) != true) return false;
        string remaining = uncertainty;
        foreach (var alias in allowed.Select(item => item.Person).Where(id => id != null).Distinct())
            remaining = remaining.Replace("[" + alias + "]", "", StringComparison.Ordinal);
        PersonReferences.ValidatePlain(remaining);
        return remaining != uncertainty;
    }

    /// <summary>Normalizes the aliases of one observation and requires it to belong to the batch.</summary>
    private static Fact CheckFact(Fact? value, HashSet<(string Image, string? Person, string? Face)> allowed)
    {
        if (value == null) throw new InvalidDataException("Observation absente.");
        var fact = value with
        {
            Image = Unwrap(value.Image),
            Person = value.Person == null ? null : Unwrap(value.Person),
            Face = value.Face == null ? null : Unwrap(value.Face)
        };
        if (!allowed.Contains((fact.Image, fact.Person, fact.Face)) || string.IsNullOrWhiteSpace(fact.Observation))
            throw new InvalidDataException("Observation hors du lot de synthèse.");
        string literal = fact.Observation;
        if (fact.Person != null) literal = literal.Replace("[" + fact.Person + "]", "", StringComparison.Ordinal);
        if (fact.Face != null) literal = literal.Replace("[" + fact.Face + "]", "", StringComparison.Ordinal);
        PersonReferences.ValidatePlain(literal);
        return fact;
    }
}
