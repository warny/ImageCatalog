namespace ImageCatalog.Core;

/// <summary>Associates one pipeline worker's logical request with its photo or batch across awaits.</summary>
public sealed record ConversationScope(string Subject, int Attempt = 1)
{
    public static AsyncLocal<ConversationScope?> Current { get; } = new();
}
