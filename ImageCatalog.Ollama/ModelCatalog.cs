using ImageCatalog.Core;

namespace ImageCatalog.Ollama;

/// <summary>Discovers the models of an AI server. The standard chat interface has no equivalent.</summary>
public interface IModelCatalog
{
    /// <summary>Lists the distinct models available at an address typed by the user.</summary>
    Task<string[]> ListAsync(string endpoint, CancellationToken token);

    /// <summary>Reads the reflection levels of a model, from the cache unless a refresh is requested.</summary>
    Task<ThinkingCapabilities> GetThinkingAsync(string endpoint, string model, bool refresh, CancellationToken token);
}

/// <summary>Queries an Ollama server with short-lived connections and without following redirections.</summary>
public sealed class OllamaModelCatalog(Func<HttpMessageHandler>? handler = null) : IModelCatalog
{
    private readonly ThinkingCatalog capabilities = new();

    /// <inheritdoc />
    public async Task<string[]> ListAsync(string endpoint, CancellationToken token)
    {
        using var client = Connect(endpoint);
        return await OllamaModels.ListAsync(client, token);
    }

    /// <inheritdoc />
    public async Task<ThinkingCapabilities> GetThinkingAsync(string endpoint, string model, bool refresh, CancellationToken token)
    {
        using var client = Connect(endpoint);
        return await capabilities.GetAsync(client, model, refresh, token);
    }

    /// <summary>Validates the address before opening a connection.</summary>
    private HttpClient Connect(string endpoint)
    {
        var address = AnalysisDefaults.ValidateEndpoint(endpoint.Trim(), AnalysisDefaults.Naming,
            AnalysisDefaults.TimeoutSeconds, AnalysisDefaults.ContextWindow);
        return new(handler?.Invoke() ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = address, Timeout = TimeSpan.FromSeconds(10)
        };
    }
}
