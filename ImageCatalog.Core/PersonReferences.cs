using System.Text.RegularExpressions;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace ImageCatalog.Core;

/// <summary>A public identity declared by a single photograph.</summary>
public sealed record SemanticPerson(string Uri, string Name);

/// <summary>An occurrence qualified by its photograph and localized on the oriented full frame.</summary>
public sealed record SemanticFace(string Uri, string PersonUri, FaceRectangle Region);

/// <summary>Maps one immutable photograph context to local aliases and validates the limited TEI profile.</summary>
public sealed class PersonReferences
{
    private static readonly XNamespace Tei = "http://www.tei-c.org/ns/1.0";
    private readonly Dictionary<string, string> targets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Type, string Name)> bindings = new(StringComparer.Ordinal);
    private readonly List<KeyValuePair<string, string?>> names;
    public string Json { get; }

    /// <summary>Builds a deterministic, name-free prompt payload. No partial list is allowed.</summary>
    public PersonReferences(int width, int height, IReadOnlyList<SemanticPerson> people, IReadOnlyList<SemanticFace> faces,
        IReadOnlyDictionary<string, string>? collective = null, string photograph = "")
    {
        if (width <= 0 || height <= 0 || people.Count > 128 || faces.Count > 256)
            throw new InvalidDataException("Dimensions ou taille du contexte hors limites.");
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var person in people.OrderBy(p => p.Uri, StringComparer.Ordinal))
        {
            string id = collective?[person.Uri] ?? FormattableString.Invariant($"IC_P{aliases.Count + 1}");
            Register(person.Uri, id, "person", person.Name);
            aliases.Add(person.Uri, id);
        }
        names = people.GroupBy(p => p.Name.Trim().Normalize(), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Key.Length)
            .Select(group => new KeyValuePair<string, string?>(group.Key, group.Count() == 1 ? group.First().Uri : null)).ToList();
        var entries = faces.OrderBy(f => f.Uri, StringComparer.Ordinal).Select((face, index) =>
        {
            if (!aliases.TryGetValue(face.PersonUri, out var person) || face.Region is not { } r)
                throw new InvalidDataException("Occurrence sans personne ou sans région.");
            string id = photograph + FormattableString.Invariant($"IC_F{index + 1}");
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
        if (Json.Length > 32768) throw new InvalidDataException("Contexte JSON trop volumineux.");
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
        if (keywords is not { Length: >= 3 and <= 8 }) throw new InvalidDataException("Mots-clés invalides.");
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
        ValidateKeywords(keywords);
        if (keywords.Any(word => bindings.Keys.Any(uri => word.Contains(uri, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("Identifiant humain dans un mot-clé.");
    }

    /// <summary>Re-encodes persistent targets as scoped aliases without including EXIF or names.</summary>
    internal PhotoText Aliased(PhotoText text)
    {
        ValidateLocalKeywords(text.Keywords);
        return new(Fragment(text.Title), Fragment(text.Description), text.Keywords);
    }

    /// <summary>Serializes the validated inner fragment without its persistent namespace wrapper.</summary>
    private string Fragment(string value) => string.Concat(Parse(value, false, true).Nodes()
        .Select(n => n.ToString(SaveOptions.DisableFormatting)));

    /// <summary>Finds whole public names in prose only, preferring the longest local match.</summary>
    private IEnumerable<(int Start, int Length, string Uri)> Mentions(string text)
    {
        if (names.Count == 0) yield break;
        int consumed = 0;
        // Never reinterpret parts of web addresses or email addresses as person references.
        foreach (Match token in Regex.Matches(text, @"\S+", RegexOptions.None, TimeSpan.FromSeconds(1)))
        {
            if (token.Value.Contains("://") || token.Value.Contains('@') || token.Value.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                continue;
            for (int i = token.Index; i < token.Index + token.Length; i++)
            {
                if (i < consumed || i > 0 && Word(text[i - 1])) continue;
                foreach (var name in names)
                {
                    int end = i + name.Key.Length;
                    if (end > text.Length || end < text.Length && Word(text[end]) ||
                        !text.AsSpan(i).StartsWith(name.Key, StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Value == null) throw new InvalidDataException("Nom ambigu. Utiliser un pointeur de personne.");
                    yield return (i, name.Key.Length, name.Value);
                    consumed = end;
                    break;
                }
            }
        }

        /// <summary>Protects accented words, identifiers and compound names.</summary>
        static bool Word(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' || char.IsSurrogate(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark;
    }

    /// <summary>Converts literal names to person pointers without inferring which face was intended.</summary>
    private void AppendNames(XElement result, string value, bool alias, ref int count)
    {
        string text = value.Normalize();
        int start = 0;
        foreach (var (index, length, uri) in Mentions(text))
        {
            if (++count > 128) throw new InvalidDataException("Trop de références dans le texte.");
            if (index > start) result.Add(text[start..index]);
            result.Add(new XElement(alias ? XName.Get("ptr") : Tei + "ptr", new XAttribute("type", "person"),
                new XAttribute("target", alias ? targets.Single(p => p.Value == uri).Key : uri)));
            start = index + length;
        }
        result.Add(start == 0 ? value : text[start..]);
    }

    /// <summary>Rejects explicit names in generated keywords, where the format forbids pointers.</summary>
    public void ValidateGeneratedKeywords(string[] keywords)
    {
        ValidateLocalKeywords(keywords);
        if (keywords.Any(word => Mentions(word.Normalize()).Any()))
            throw new InvalidDataException("Nom de personne interdit dans les mots-clés.");
    }

    /// <summary>Converts model output into a self-contained TEI fragment with persistent targets.</summary>
    public string Persist(string fragment) => Parse(fragment, true).ToString(SaveOptions.DisableFormatting);

    /// <summary>Resolves persistent pointers using current names as plain text, never as markup.</summary>
    public string Resolve(string template) => Parse(template, false).Value;

    /// <summary>Accepts only text and empty typed pointers. Reads sequentially to reject nesting immediately.</summary>
    private XElement Parse(string input, bool local, bool alias = false)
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
                ValidatePlain(reader.Value);
                CheckIdentifiers(reader.Value, bindings.Keys);
                if (local || alias) AppendNames(result, reader.Value, alias, ref count);
                else result.Add(reader.Value);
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
            else if (alias) result.Add(new XElement("ptr", new XAttribute("type", type),
                new XAttribute("target", targets.Single(p => p.Value == target).Key)));
            else
            {
                // Limit French elision to the immediately preceding preposition at a pointer boundary.
                if (result.LastNode is XText previous && previous.Value.EndsWith(" de ", StringComparison.Ordinal) &&
                    "AEIOUYÀÂÄÉÈÊËÎÏÔÖÙÛÜŒ".Contains(char.ToUpperInvariant(binding.Name[0])))
                    previous.Value = previous.Value[..^3] + "d'";
                result.Add(new XText(binding.Name));
            }
        }
        if (count == 0 && string.IsNullOrWhiteSpace(result.Value)) throw new InvalidDataException("Texte vide.");
        return result;
    }
}

/// <summary>Holds only persistent TEI fragments and plain keywords.</summary>
public sealed record ReferencedText(string Title, string Description, string[] Keywords);

/// <summary>Analyzes a full-frame PNG using only aliases of this photograph.</summary>
public interface IReferencedIntelligence
{
    /// <summary>Validates the model response before returning persistent references.</summary>
    Task<ReferencedText> AnalyzeReferencedAsync(byte[] png, PersonReferences references, string instruction, CancellationToken token);
}
