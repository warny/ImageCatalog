using System.Text.Json;
using System.Xml;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ImageCatalog.Core;

/// <summary>A public identity declared by a single photograph.</summary>
public sealed record SemanticPerson(string Uri, string Name)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FaceRectangle[]? ManualRegions { get; init; }
}

/// <summary>An occurrence qualified by its photograph and localized on the oriented full frame.</summary>
public sealed record SemanticFace(string Uri, string PersonUri, FaceRectangle Region);

/// <summary>Maps one immutable photograph context to local aliases and validates the limited TEI profile.</summary>
public sealed class PersonReferences
{
    private static readonly XNamespace Tei = "http://www.tei-c.org/ns/1.0";
    private readonly Dictionary<string, string> targets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Type, string Name)> bindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> owners = new(StringComparer.Ordinal);
    private readonly bool portrait;

    /// <summary>Adds exact labels only to an explicitly authorized per-photo projection.</summary>
    public string Projection(bool disclose)
    {
        if (!disclose) return Json;
        var data = System.Text.Json.Nodes.JsonNode.Parse(Json)!;
        foreach (var person in data["persons"]!.AsArray())
        {
            string key = "#" + person!["id"]!.GetValue<string>();
            var name = bindings[targets[key]].Name;
            person["name"] = name;
            if (names[name] == null || name.IndexOfAny(['[', ']']) >= 0 || name.Contains("IC_", StringComparison.OrdinalIgnoreCase))
                person["aliasRequired"] = true;
        }
        return data.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>Rejects missing prominent subjects and lost identities, retaining occurrence precision.</summary>
    public void CheckCoverage(ReferencedText result, PhotoText? prior)
    {
        var actual = Targets(result.Title, result.Description);
        if (portrait && actual.Count == 0)
            throw new InvalidDataException("Le sujet identifié de ce portrait doit être cité entre crochets.");
        if (prior == null) return;
        var required = Targets(PersistResponse(prior.Title), PersistResponse(prior.Description));
        foreach (var id in required)
            if (!actual.Contains(id) && (owners.ContainsKey(id) || !actual.Any(a => owners.GetValueOrDefault(a) == id)))
                throw new InvalidDataException("La révision a perdu une personne ou une occurrence. Conserve les références de l’observation.");

        /// <summary>Reads validated TEI targets without matching ordinary words.</summary>
        static HashSet<string> Targets(string title, string description) =>
            new[] { title, description }.SelectMany(s => XElement.Parse(s).Elements(Tei + "ptr"))
                .Select(p => p.Attribute("target")!.Value).ToHashSet(StringComparer.Ordinal);
    }
    public string Json { get; }

    /// <summary>Builds a deterministic, name-free prompt payload. No partial list is allowed.</summary>
    public PersonReferences(int width, int height, IReadOnlyList<SemanticPerson> people, IReadOnlyList<SemanticFace> faces,
        IReadOnlyDictionary<string, string>? collective = null, string photograph = "", IReadOnlySet<string>? reserved = null)
    {
        if (width <= 0 || height <= 0 || people.Count > 128 || faces.Count > 256)
            throw new InvalidDataException("Dimensions ou taille du contexte hors limites.");
        portrait = people.Count == 1 && faces.Count == 1 && faces[0].Region is { } region &&
            region.Width * region.Height >= .12f;
        reserved ??= people.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int nextPerson = 0, nextFace = 0;
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var person in people.OrderBy(p => p.Uri, StringComparer.Ordinal))
        {
            string id = collective?[person.Uri] ?? NextAlias("IC_P", ref nextPerson, reserved);
            Register(person.Uri, id, "person", person.Name);
            aliases.Add(person.Uri, id);
            if (!names.TryAdd(person.Name, person.Uri)) names[person.Name] = null;
        }
        var entries = faces.OrderBy(f => f.Uri, StringComparer.Ordinal).Select((face, index) =>
        {
            if (!aliases.TryGetValue(face.PersonUri, out var person) || face.Region is not { } r)
                throw new InvalidDataException("Occurrence sans personne ou sans région.");
            string id = NextAlias(photograph + "IC_F", ref nextFace, reserved);
            owners.Add(face.Uri, face.PersonUri);
            Register(face.Uri, id, "face", bindings[face.PersonUri].Name);
            return new { id, person, region = new { x = r.X, y = r.Y, w = r.Width, h = r.Height } };
        }).ToArray();
        Json = JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            image = new { width, height, coordinates = "normalized-top-left" },
            persons = aliases.Values.Select(id => new { id, faces = entries.Where(f => f.person == id).Select(f => f.id) }),
            faces = entries
        });
        if (people.Any(p => p.ManualRegions != null))
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(Json)!;
            foreach (var item in json["persons"]!.AsArray())
            {
                var person = people.Single(p => aliases[p.Uri] == item!["id"]!.GetValue<string>());
                if (person.ManualRegions is { } regions)
                    item!["manualRegions"] = JsonSerializer.SerializeToNode(regions.Select(r =>
                        new { x = r.X, y = r.Y, w = r.Width, h = r.Height, kind = "manual-person" }));
            }
            Json = json.ToJsonString();
        }
        if (Json.Length > 32768) throw new InvalidDataException("Contexte JSON trop volumineux.");
    }

    /// <summary>Skips reserved designations without changing persistent URI targets.</summary>
    internal static string NextAlias(string prefix, ref int index, IReadOnlySet<string> reserved)
    {
        string alias;
        do alias = prefix + (++index).ToString(System.Globalization.CultureInfo.InvariantCulture);
        while (reserved.Contains(alias));
        return alias;
    }

    /// <summary>Checks only new nominative output, leaving bracketed tokens and old templates intact.</summary>
    public string GuardMentions(string text, bool keyword = false)
    {
        if (names.Count == 0) return text;
        var choices = string.Join("|", names.Keys.OrderByDescending(n => n.Length).Select(Regex.Escape));
        // Match whole Unicode designations. A single word can also denote an object or place.
        return Regex.Replace(text, @"\[[^\[\]]*\]|(?<![\p{L}\p{M}\p{N}_-])(?<name>(?i:" + choices +
            @"))(?![\p{L}\p{M}\p{N}_'’-])", match =>
        {
            if (!match.Groups["name"].Success) return match.Value;
            string label = match.Value;
            if (!label.Contains(' ') && label.All(char.IsLower) && (keyword || !names.ContainsKey(label)))
                return label;
            // Do not infer identity merely from title case (e.g. a place named Mont Blanc).
            bool subject = match.Index == 0 && Regex.IsMatch(text[match.Length..],
                @"^ (?:contemple|marche|regarde|sourit|pose|se tient|porte|fait|observe|court)\b", RegexOptions.CultureInvariant);
            if (!subject || keyword || !names.TryGetValue(label, out var uri) || uri == null ||
                !Regex.IsMatch(label, @"^\p{Lu}[\p{L}\p{M}’'-]+(?: \p{Lu}[\p{L}\p{M}’'-]+)+$") ||
                names.Keys.Any(other => other != label && other.Contains(label, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Désignation possible sans crochets. Utiliser un alias ou reformuler le mot ordinaire.");
            return "[" + label + "]";
        }, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    /// <summary>Stores opaque identifiers without ever dereferencing a URI.</summary>
    private void Register(string uri, string alias, string type, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 1024 || uri is not { Length: <= 2048 } ||
            !Uri.IsWellFormedUriString(uri, UriKind.Absolute) || !bindings.TryAdd(uri, (type, name)))
            throw new InvalidDataException("Identifiant ou nom invalide ou ambigu.");
        targets.Add("#" + alias, uri);
    }

    /// <summary>Rejects bare model aliases, escaped markup and persistent identity targets outside pointers.</summary>
    public static void ValidatePlain(string value)
    {
        if (System.Text.RegularExpressions.Regex.IsMatch(value,
            @"(?i)(?:IC_[IPF]\d+|(?:urn:|file:|mailto:)|<\s*ptr\b|\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b)",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            throw new InvalidDataException("Identifiant en texte libre interdit.");
    }

    /// <summary>Accepts only plain editorial keywords.</summary>
    public static void ValidateKeywords(string[] keywords)
    {
        if (keywords is not { Length: > 0 }) throw new InvalidDataException("Mots-clés invalides.");
        foreach (var keyword in keywords)
        {
            if (string.IsNullOrWhiteSpace(keyword) || keyword.Contains('<') || keyword.Contains('#'))
                throw new InvalidDataException("Référence interdite dans les mots-clés.");
            ValidatePlain(keyword);
            XmlConvert.VerifyXmlChars(keyword);
        }
    }

    /// <summary>Blocks known persistent targets without banning unrelated web addresses.</summary>
    internal static void CheckIdentifiers(string text, IEnumerable<string> identifiers)
    {
        if (text.Contains(':') && identifiers.Any(uri => text.Contains(uri, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Identifiant humain en texte libre.");
    }

    /// <summary>Rejects known opaque identifiers even when they use ordinary web schemes.</summary>
    public void ValidateLocalKeywords(string[] keywords)
    {
        if (keywords is not { Length: > 0 }) throw new InvalidDataException("Mots-clés invalides.");
        var literals = keywords.Where(word => !IsKeywordTemplate(word)).ToArray();
        if (literals.Length > 0) ValidateKeywords(literals);
        foreach (var template in keywords.Where(IsKeywordTemplate)) _ = Resolve(template);
        if (literals.Any(word => bindings.Keys.Any(uri => word.Contains(uri, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("Identifiant humain dans un mot-clé.");
    }

    /// <summary>Re-encodes persistent targets as scoped aliases without including EXIF or names.</summary>
    internal PhotoText Aliased(PhotoText text)
    {
        ValidateLocalKeywords(text.Keywords);
        return new(Fragment(text.Title), Fragment(text.Description), text.Keywords.Select(word => IsKeywordTemplate(word) ? Fragment(word) : word).ToArray());
    }

    /// <summary>Serializes the validated inner fragment without its persistent namespace wrapper.</summary>
    private string Fragment(string value) => Parse(value, false, true).Value;

    /// <summary>Parses plain model text, resolving only explicit designations in the current photograph.</summary>
    public string PersistResponse(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768)
            throw new InvalidDataException("Réponse vide ou trop longue.");
        XmlConvert.VerifyXmlChars(text);
        var segment = new XElement(Tei + "seg");
        int count = 0;
        for (int start = 0; start < text.Length;)
        {
            int open = text.IndexOfAny(['[', ']'], start);
            string literal = open < 0 ? text[start..] : text[start..open];
            ValidatePlain(literal);
            CheckIdentifiers(literal, bindings.Keys);
            segment.Add(literal);
            if (open < 0) break;
            int close = text.IndexOfAny(['[', ']'], open + 1);
            if (text[open] != '[' || close <= open + 1 || text[close] != ']' || ++count > 128)
                throw new InvalidDataException("Référence entre crochets invalide.");
            string label = text[(open + 1)..close];
            if (targets.TryGetValue("#" + label, out var uri))
            {
                if (names.TryGetValue(label, out var named) && named != owners.GetValueOrDefault(uri, uri))
                    throw new InvalidDataException("Collision entre désignation et alias. Utiliser un autre alias local.");
            }
            else
            {
                ValidatePlain(label);
                CheckIdentifiers(label, bindings.Keys);
                if (!names.TryGetValue(label, out uri))
                {
                    if (label != label.Trim() || names.Keys.Contains(label, StringComparer.OrdinalIgnoreCase) ||
                        !Regex.IsMatch(label, @"^\p{L}[\p{L}\p{M}\p{N} '’.-]*$", RegexOptions.CultureInvariant))
                        throw new InvalidDataException("Désignation entre crochets invalide.");
                    segment.Add(label);
                    start = close + 1;
                    continue;
                }
                if (uri == null) throw new InvalidDataException("Homonymes. Utiliser un alias unique entre crochets.");
            }
            segment.Add(new XElement(Tei + "ptr", new XAttribute("type", bindings[uri].Type), new XAttribute("target", uri)));
            start = close + 1;
        }
        var result = segment.ToString(SaveOptions.DisableFormatting);
        if (result.Length > 600000) throw new InvalidDataException("Modèle de texte trop long.");
        return result;
    }

    /// <summary>Distinguishes validated templates from ordinary historical keyword strings.</summary>
    internal static bool IsKeywordTemplate(string word) => word?.StartsWith("<seg ", StringComparison.Ordinal) == true;

    /// <summary>Renders stored keywords against the current local identities.</summary>
    public string[] ResolveKeywords(string[] words)
    {
        ValidateLocalKeywords(words);
        return words.Select(word => IsKeywordTemplate(word) ? Resolve(word) : word).ToArray();
    }

    /// <summary>Converts model keyword designations with the same scoped parser used for captions.</summary>
    public string[] PersistKeywords(string[] words)
    {
        var result = new List<string>();
        foreach (var word in words)
        {
            if (word.Contains('#') || word.Contains('<')) throw new InvalidDataException("Balise dans un mot-clé.");
            if (word.IndexOfAny(['[', ']']) < 0)
            {
                result.Add(word);
                continue;
            }
            var template = PersistResponse(word);
            result.Add(template.Contains("<ptr ", StringComparison.Ordinal) ? template : Resolve(template));
        }
        ValidateLocalKeywords(result.ToArray());
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Converts model output into a self-contained TEI fragment with persistent targets.</summary>
    public string Persist(string fragment) => Parse(fragment, true).ToString(SaveOptions.DisableFormatting);

    /// <summary>Resolves persistent pointers using current names as plain text, never as markup.</summary>
    public string Resolve(string template) => Parse(template, false).Value;

    /// <summary>Accepts only text and empty typed pointers. Reads sequentially to reject nesting immediately.</summary>
    public string ResolveManual(string template) => Parse(template, false, manual: true).Value;

    /// <summary>Shares the strict TEI grammar while allowing free manual literals and empty fields.</summary>
    private XElement Parse(string input, bool local, bool alias = false, bool manual = false)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > (local ? 32768 : 600000))
            throw new InvalidDataException("Fragment vide ou trop long.");
        var result = new XElement(Tei + "seg");
        using var source = new StringReader(local ? $"<seg xmlns=\"{Tei}\">{input}</seg>" : input);
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 600000
        });
        int count = 0;
        while (reader.Read())
        {
            if (reader.Depth == 0 && reader.Name == "seg" && reader.NamespaceURI == Tei.NamespaceName &&
                (reader.NodeType == XmlNodeType.EndElement || reader.NodeType == XmlNodeType.Element &&
                reader.AttributeCount == 1 && reader["xmlns"] == Tei.NamespaceName)) continue;
            if (reader.Depth == 1 && reader.NodeType is XmlNodeType.Text or XmlNodeType.Whitespace)
            {
                if (!manual)
                {
                    ValidatePlain(reader.Value);
                    CheckIdentifiers(reader.Value, bindings.Keys);
                }
                result.Add(reader.Value);
                continue;
            }
            if (reader.Depth != 1 || reader.NodeType != XmlNodeType.Element || reader.Name != "ptr" ||
                reader.NamespaceURI != Tei.NamespaceName || !reader.IsEmptyElement || reader.AttributeCount != 2 ||
                reader["target"] is not string target || reader["type"] is not string type || ++count > 128)
                throw new InvalidDataException("Fragment hors profil TEI.");
            if (local) target = targets.GetValueOrDefault(target) ??
                throw new InvalidDataException("Alias inconnu.");
            if (!bindings.TryGetValue(target, out var binding) || binding.Type != type)
                throw new InvalidDataException("Référence indisponible ou type incompatible.");
            if (local) result.Add(new XElement(Tei + "ptr", new XAttribute("type", type), new XAttribute("target", target)));
            else if (alias) result.Add("[" + targets.Single(p => p.Value == target).Key[1..] + "]");
            else
            {
                // Limit French elision to the immediately preceding preposition at a pointer boundary.
                if (!manual && result.LastNode is XText previous && previous.Value.EndsWith(" de ", StringComparison.Ordinal) &&
                    "AEIOUYÀÂÄÉÈÊËÎÏÔÖÙÛÜŒ".Contains(char.ToUpperInvariant(binding.Name[0])))
                    previous.Value = previous.Value[..^3] + "d'";
                result.Add(new XText(binding.Name));
            }
        }
        if (!manual && count == 0 && string.IsNullOrWhiteSpace(result.Value)) throw new InvalidDataException("Texte vide.");
        return result;
    }
}

/// <summary>Holds caption templates and keywords, including scoped keyword templates.</summary>
public sealed record ReferencedText(string Title, string Description, string[] Keywords);

/// <summary>Analyzes a full-frame PNG using only aliases of this photograph.</summary>
public interface IReferencedIntelligence
{
    /// <summary>Identifies customized model instructions for cache reuse.</summary>
    string? PromptKey => null;
    string? ObservationPromptKey => PromptKey;
    string? SummaryPromptKey => PromptKey;
    string? RevisionPromptKey => PromptKey;
    string Think => "false";
    int GenerationLimit => AnalysisDefaults.GenerationLimit;
    bool SendNames => false;
    /// <summary>Validates the model response before returning persistent references.</summary>
    Task<ReferencedText> AnalyzeReferencedAsync(byte[] png, PersonReferences references, string instruction, CancellationToken token);
}
