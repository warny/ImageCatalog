using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace ImageCatalog.Ollama;

/// <summary>Decodes a bounded sequence of UTF-8 JSON records. A complete final record is mandatory.</summary>
internal sealed class OllamaResponseReader(string think)
{
    private const int MaximumStream = 4 * 1024 * 1024, MaximumLine = 524288;

    /// <summary>Reads the body until the final record, yielding one update per record.</summary>
    public async IAsyncEnumerable<ChatResponseUpdate> ReadAsync(Stream body, [EnumeratorCancellation] CancellationToken token)
    {
        byte[] chunk = new byte[8192];
        using var line = new MemoryStream();
        int total = 0;
        while (true)
        {
            int read = await body.ReadAsync(chunk, token);
            if ((total += read) > MaximumStream) throw new InvalidDataException("Flux Ollama trop volumineux.");
            if (read == 0)
            {
                // The last record may omit its line feed.
                if (line.Length == 0) throw Interrupted();
                var last = ReadRecord(line, out bool complete);
                yield return last;
                if (!complete) throw Interrupted();
                yield break;
            }
            // Split on ASCII LF before decoding, retaining incomplete multi-byte characters across reads.
            for (int i = 0; i < read; i++)
            {
                if (chunk[i] != (byte)'\n')
                {
                    if (line.Length >= MaximumLine) throw new InvalidDataException("Ligne Ollama trop longue.");
                    line.WriteByte(chunk[i]);
                }
                else if (line.Length > 0)
                {
                    var update = ReadRecord(line, out bool done);
                    yield return update;
                    if (done) yield break;
                }
            }
        }
    }

    /// <summary>Reports a stream closed before its final record.</summary>
    private static InvalidDataException Interrupted() => new("Flux interrompu avant done=true.");

    /// <summary>Parses the buffered line and clears it.</summary>
    private ChatResponseUpdate ReadRecord(MemoryStream line, out bool done)
    {
        using var doc = JsonDocument.Parse(line.GetBuffer().AsMemory(0, (int)line.Length),
            new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
        line.SetLength(0);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var error)) throw CreateError(error.GetString());
        if (!root.TryGetProperty("done", out var end) || end.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Marqueur done absent ou invalide.");
        done = end.GetBoolean();
        List<AIContent> contents = [];
        if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object) contents = ReadMessage(message);
        else if (!done) throw new InvalidDataException("Fragment Ollama invalide.");
        bool truncated = root.TryGetProperty("done_reason", out var reason) && reason.GetString() == "length";
        return new(ChatRole.Assistant, contents)
        {
            FinishReason = truncated ? ChatFinishReason.Length : done ? ChatFinishReason.Stop : null
        };
    }

    /// <summary>Separates the reflection from the answer.</summary>
    private static List<AIContent> ReadMessage(JsonElement message)
    {
        List<AIContent> contents = [];
        if (message.TryGetProperty("thinking", out var thought) && thought.ValueKind != JsonValueKind.Null)
        {
            if (thought.ValueKind != JsonValueKind.String) throw new InvalidDataException("Réflexion Ollama invalide.");
            contents.Add(new TextReasoningContent(thought.GetString()));
        }
        if (message.TryGetProperty("content", out var part) && part.ValueKind != JsonValueKind.Null)
        {
            if (part.ValueKind != JsonValueKind.String) throw new InvalidDataException("Fragment Ollama invalide.");
            contents.Add(new TextContent(part.GetString()));
        }
        return contents;
    }

    /// <summary>Distinguishes an unsupported reflection level from other server errors.</summary>
    private Exception CreateError(string? message) =>
        message?.Contains("think", StringComparison.OrdinalIgnoreCase) == true
            ? new InvalidOperationException($"Ollama refuse la réflexion demandée ({think}). Vérifiez les capacités du modèle.")
            : new InvalidDataException("Ollama : " + message);
}
