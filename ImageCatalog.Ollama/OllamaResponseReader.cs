using System.Text;
using System.Text.Json;
using ImageCatalog.Core;

namespace ImageCatalog.Ollama;

/// <summary>Decodes a bounded sequence of UTF-8 JSON records. A complete final record is mandatory.</summary>
internal sealed class OllamaResponseReader(Conversation.Entry? entry, string think, int generationLimit, int contextWindow)
{
    /// <summary>Identifies a truncated answer so that the caller can ask for a shorter one.</summary>
    internal const string Truncated = "Réponse tronquée par Ollama.";

    private const int MaximumStream = 4 * 1024 * 1024, MaximumLine = 524288, MaximumText = 65536;
    private readonly StringBuilder result = new();

    /// <summary>Reads the body until the final record and returns the assembled text.</summary>
    public async Task<string> ReadAsync(Stream body, CancellationToken token)
    {
        byte[] chunk = new byte[8192];
        using var line = new MemoryStream();
        int total = 0;
        bool done = false;
        while (!done)
        {
            int read = await body.ReadAsync(chunk, token);
            if ((total += read) > MaximumStream) throw new InvalidDataException("Flux Ollama trop volumineux.");
            if (read == 0)
            {
                // The last record may omit its line feed.
                if (line.Length == 0 || !ReadRecord(line)) throw new InvalidDataException("Flux interrompu avant done=true.");
                break;
            }
            // Split on ASCII LF before decoding, retaining incomplete multi-byte characters across reads.
            for (int i = 0; i < read && !done; i++)
            {
                if (chunk[i] == (byte)'\n') done = line.Length > 0 && ReadRecord(line);
                else if (line.Length >= MaximumLine) throw new InvalidDataException("Ligne Ollama trop longue.");
                else line.WriteByte(chunk[i]);
            }
        }
        return result.Length == 0 ? throw new InvalidDataException("Réponse Ollama vide.") : result.ToString();
    }

    /// <summary>Parses the buffered line and clears it.</summary>
    /// <returns>True for the final record.</returns>
    private bool ReadRecord(MemoryStream line)
    {
        using var doc = JsonDocument.Parse(line.GetBuffer().AsMemory(0, (int)line.Length),
            new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
        line.SetLength(0);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var error)) throw CreateError(error.GetString());
        if (!root.TryGetProperty("done", out var end) || end.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Marqueur done absent ou invalide.");
        bool done = end.GetBoolean();
        if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object) AppendMessage(message);
        else if (!done) throw new InvalidDataException("Fragment Ollama invalide.");
        if (root.TryGetProperty("done_reason", out var reason) && reason.GetString() == "length") throw CreateTruncation();
        return done;
    }

    /// <summary>Keeps the reflection in the conversation only, and the content in the bounded answer.</summary>
    private void AppendMessage(JsonElement message)
    {
        if (message.TryGetProperty("thinking", out var thought) && thought.ValueKind != JsonValueKind.Null)
        {
            if (thought.ValueKind != JsonValueKind.String) throw new InvalidDataException("Réflexion Ollama invalide.");
            entry?.AppendThinking(thought.GetString()!);
        }
        if (!message.TryGetProperty("content", out var part) || part.ValueKind == JsonValueKind.Null) return;
        if (part.ValueKind != JsonValueKind.String) throw new InvalidDataException("Fragment Ollama invalide.");
        string fragment = part.GetString()!;
        if (result.Length + fragment.Length > MaximumText) throw new InvalidDataException("Réponse trop longue.");
        result.Append(fragment);
        entry?.Append(fragment);
    }

    /// <summary>Distinguishes an unsupported reflection level from other server errors.</summary>
    private Exception CreateError(string? message) =>
        message?.Contains("think", StringComparison.OrdinalIgnoreCase) == true
            ? new InvalidOperationException($"Ollama refuse la réflexion demandée ({think}). Vérifiez les capacités du modèle.")
            : new InvalidDataException("Ollama : " + message);

    /// <summary>Allows a retry only when the reflection did not consume the generation budget.</summary>
    private Exception CreateTruncation() => think == "false" ? new InvalidDataException(Truncated) :
        new InvalidOperationException($"Réponse tronquée par Ollama (think={think}, num_predict={generationLimit}, num_ctx={contextWindow}). Réduisez la réflexion ou ajustez les budgets.");
}
