using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace ImageCatalog.Ollama;

/// <summary>
/// Exposes the Ollama <c>/api/chat</c> endpoint through the standard .NET chat interface.
/// Each call is a single HTTP attempt: retries belong to the caller, which also owns the HTTP client.
/// </summary>
public sealed class OllamaChatClient(HttpClient http, int contextWindow = 16384, string? defaultModel = null) : IChatClient
{
    private const int MaximumError = 16384;

    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    /// <summary>Streams the decoded records. The HTTP timeout covers the whole body, not only the headers.</summary>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        object? think = Thinking.Wire(options);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(http.Timeout);
        using var request = CreateRequest(messages, options, think);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        await EnsureAcceptedAsync(response, Thinking.Describe(think), timeout.Token, cancellationToken);
        using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        await foreach (var update in new OllamaResponseReader(Thinking.Describe(think)).ReadAsync(body, timeout.Token))
            yield return update;
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey != null) return null;
        if (serviceType == typeof(ChatClientMetadata)) return new ChatClientMetadata("ollama", http.BaseAddress, defaultModel);
        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    /// <summary>Leaves the shared HTTP client to its owner.</summary>
    public void Dispose() { }

    /// <summary>Translates the standard options to the Ollama wire format.</summary>
    private HttpRequestMessage CreateRequest(IEnumerable<ChatMessage> messages, ChatOptions? options, object? think)
    {
        if (options?.Tools is { Count: > 0 }) throw new NotSupportedException("Les outils ne sont pas pris en charge par ce client Ollama.");
        return new(HttpMethod.Post, "api/chat")
        {
            Content = JsonContent.Create(new
            {
                model = options?.ModelId ?? defaultModel ?? throw new ArgumentException("Modèle Ollama absent."),
                stream = true, format = Format(options?.ResponseFormat), think,
                // Ollama reads -1 as an unlimited answer, which the standard options express by an absent limit.
                options = new { temperature = options?.Temperature, num_ctx = contextWindow, num_predict = options?.MaxOutputTokens ?? -1 },
                messages = messages.Select(ToWire).ToArray()
            }, options: RequestJson)
        };
    }

    /// <summary>Requests free JSON or a schema when the caller expects a structured answer.</summary>
    private static object? Format(ChatResponseFormat? format) =>
        format is not ChatResponseFormatJson json ? null : json.Schema is { } schema ? schema : "json";

    /// <summary>Separates the text from the images, encoded as Base64.</summary>
    private static WireMessage ToWire(ChatMessage message)
    {
        string[] images = [.. message.Contents.OfType<DataContent>().Where(data => data.HasTopLevelMediaType("image"))
            .Select(data => Convert.ToBase64String(data.Data.Span))];
        return new(message.Role.Value, message.Text, images.Length == 0 ? null : images);
    }

    /// <summary>Turns a refused request into an exception carrying the server's message and retry hint.</summary>
    private static async Task EnsureAcceptedAsync(HttpResponseMessage response, string think, CancellationToken timeout, CancellationToken cancellation)
    {
        if (response.IsSuccessStatusCode) return;
        string? detail = await ReadErrorAsync(response.Content, timeout, cancellation);
        try
        {
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                throw new HttpRequestException($"Requête Ollama refusée ({(int)response.StatusCode}). Vérifiez le modèle et le niveau de réflexion demandé ({think}).", null, response.StatusCode);
            response.EnsureSuccessStatusCode();
        }
        catch (HttpRequestException ex)
        {
            ChatFailure.Attach(ex, detail, response.Headers.RetryAfter?.Delta);
            throw;
        }
    }

    /// <summary>Reads a bounded Ollama error message without retaining headers, binary payloads or proxy pages.</summary>
    private static async Task<string?> ReadErrorAsync(HttpContent content, CancellationToken timeout, CancellationToken cancellation)
    {
        try
        {
            using var stream = await content.ReadAsStreamAsync(timeout);
            var bytes = new byte[MaximumError + 1];
            int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, timeout);
            if (count is 0 or > MaximumError) return null;
            using var json = JsonDocument.Parse(bytes.AsMemory(0, count));
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("error", out var message) && message.ValueKind == JsonValueKind.String
                ? message.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or HttpRequestException ||
            ex is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            // Diagnostics must not replace the status code that determines transport retries.
            return null;
        }
    }

    /// <summary>Keeps the historical explicit null image field for text requests.</summary>
    private sealed record WireMessage(string Role, string Content,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string[]? Images);
}
