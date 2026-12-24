using System.Text;
using Microsoft.Extensions.AI;

namespace ImageCatalog.Ollama;

/// <summary>Assembles one bounded answer from standard updates, and records the exchange as it arrives.</summary>
internal sealed class ChatAnswer(Conversation.Entry? entry, string think, int generationLimit, int contextWindow)
{
    /// <summary>Identifies a truncated answer so that the caller can ask for a shorter one.</summary>
    internal const string Truncated = "Réponse tronquée par Ollama.";

    private const int MaximumText = 65536;
    private readonly StringBuilder result = new();

    /// <summary>Consumes the updates until the end and returns the assembled text.</summary>
    public async Task<string> ReadAsync(IAsyncEnumerable<ChatResponseUpdate> updates, CancellationToken token)
    {
        await using var stream = updates.GetAsyncEnumerator(token);
        entry?.Set(ExchangeState.Sent);
        var pending = stream.MoveNextAsync();
        entry?.Set(ExchangeState.Waiting);
        while (await pending)
        {
            Append(stream.Current);
            pending = stream.MoveNextAsync();
        }
        return result.Length == 0 ? throw new InvalidDataException("Réponse Ollama vide.") : result.ToString();
    }

    /// <summary>Keeps the reflection in the conversation only, and the content in the bounded answer.</summary>
    private void Append(ChatResponseUpdate update)
    {
        foreach (var content in update.Contents)
        {
            if (content is TextReasoningContent thought) entry?.AppendThinking(thought.Text);
            else if (content is TextContent { Text: var fragment })
            {
                if (result.Length + fragment.Length > MaximumText) throw new InvalidDataException("Réponse trop longue.");
                result.Append(fragment);
                entry?.Append(fragment);
            }
        }
        if (update.FinishReason == ChatFinishReason.Length) throw CreateTruncation();
    }

    /// <summary>Allows a retry only when the reflection did not consume the generation budget.</summary>
    private Exception CreateTruncation() => think == "false" ? new InvalidDataException(Truncated) :
        new InvalidOperationException($"Réponse tronquée par Ollama (think={think}, num_predict={generationLimit}, num_ctx={contextWindow}). Réduisez la réflexion ou ajustez les budgets.");
}
