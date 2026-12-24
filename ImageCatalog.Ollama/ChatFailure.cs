namespace ImageCatalog.Ollama;

/// <summary>Carries the server's explanation and retry hint along a transport exception, without changing its type.</summary>
internal static class ChatFailure
{
    private const string DetailKey = "ImageCatalog.ServerMessage", DelayKey = "ImageCatalog.RetryAfter";

    /// <summary>Attaches what the server said about a refused request.</summary>
    public static void Attach(Exception error, string? detail, TimeSpan? delay)
    {
        if (detail != null) error.Data[DetailKey] = detail;
        if (delay != null) error.Data[DelayKey] = delay;
    }

    /// <summary>Reads the attached values and removes them, so that they never reach the error reports.</summary>
    public static (string? Detail, TimeSpan? Delay) Take(Exception error)
    {
        var values = (error.Data[DetailKey] as string, error.Data[DelayKey] as TimeSpan?);
        error.Data.Remove(DetailKey);
        error.Data.Remove(DelayKey);
        return values;
    }
}
