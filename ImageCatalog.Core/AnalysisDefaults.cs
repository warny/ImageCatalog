namespace ImageCatalog.Core;

/// <summary>Defines defaults and input validation shared by both catalog entry points.</summary>
public static class AnalysisDefaults
{
    public const string Model = "qwen3.5:4b";
    public const string Url = "http://localhost:11434/";
    public const int Readers = 2;
    public const int AiWorkers = 1;
    public const int QueueCapacity = 4;
    public const int ContextBatchChars = 12000;
    public const int GenerationLimit = 2048;
    public const int ContextWindow = 16384;
    public const int TimeoutSeconds = 300;
    public const string State = "imagecatalog-state.json";
    public const string Naming = "stem";

    /// <summary>Trusts only literal loopback addresses and localhost without network lookup.</summary>
    public static bool LocalNames(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.UserInfo.Length == 0 && (uri.Host == "localhost" ||
        System.Net.IPAddress.TryParse(uri.IdnHost, out var ip) && System.Net.IPAddress.IsLoopback(ip));

    /// <summary>Accepts a positive generation budget or Ollama's unbounded sentinel.</summary>
    public static int ValidateGenerationLimit(int value) => value == -1 || value > 0 ? value :
        throw new ArgumentOutOfRangeException(nameof(value), "La limite de réponse doit être positive ou égale à -1.");

    /// <summary>Validates service settings and normalizes the endpoint's trailing slash.</summary>
    public static Uri ValidateEndpoint(string url, string naming, int timeout, int contextWindow)
    {
        if (naming is not ("stem" or "append")) throw new ArgumentException("Nommage XMP attendu : stem ou append.");
        if (timeout < 1 || contextWindow < 2048) throw new ArgumentException("Délai ou fenêtre de contexte invalide.");
        if (!Uri.TryCreate(url?.TrimEnd('/') + "/", UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
            throw new ArgumentException("URL Ollama HTTP(S) requise.");
        return address;
    }

    /// <summary>Validates pipeline capacity and batch settings.</summary>
    public static void ValidateWorkers(RunSettings settings)
    {
        if (settings.Readers < 1 || settings.AiWorkers < 1 || settings.QueueCapacity < 1 || settings.ContextBatchChars < 2000)
            throw new ArgumentOutOfRangeException(nameof(settings), "Lecteurs, traitements IA et capacité doivent être positifs. Taille de lot minimale : 2 000 caractères.");
    }
}
