using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Ollama;
using Microsoft.Extensions.AI;

namespace ImageCatalog.Tests;

/// <summary>Checks that the analysis depends on the standard chat interface only, and that Ollama honors its contract.</summary>
internal static class ChatClientTests
{
    /// <summary>Stands for another provider, with no HTTP transport.</summary>
    private sealed class FakeChat(params Func<ChatResponseUpdate[]>[] replies) : IChatClient
    {
        public List<(ChatMessage Message, ChatOptions Options)> Requests { get; } = [];

        /// <inheritdoc />
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add((messages.Single(), options!));
            await Task.Yield();
            foreach (var update in replies[int.Min(Requests.Count, replies.Length) - 1]()) yield return update;
        }

        /// <inheritdoc />
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        /// <inheritdoc />
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        /// <inheritdoc />
        public void Dispose() { }
    }

    /// <summary>Records the exact request body and address before answering.</summary>
    private sealed class Server(Func<int, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<(string Path, string Body)> Requests { get; } = [];

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Content == null ? "" : await request.Content.ReadAsStringAsync(token)));
            return reply(Requests.Count);
        }
    }

    private const string Caption = """{"title":"Lac","description":"Une randonnée","keywords":["été"]}""";
    private static readonly PersonReferences NoPeople = new(1, 1, [], []);

    /// <summary>Encodes an HTTP answer.</summary>
    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>Encodes a complete Ollama record.</summary>
    private static string Record(string content) => JsonSerializer.Serialize(new { done = true, message = new { content } });

    /// <summary>Runs all the contract checks.</summary>
    internal static async Task RunAsync(Action<bool, string> assert)
    {
        await CheckOtherProviderAsync(assert);
        await CheckReasoningAsync(assert);
        await CheckTruncationAsync(assert);
        await CheckWireAsync(assert);
        await CheckRefusalAsync(assert);
        await CheckModelsAsync(assert);
    }

    /// <summary>Runs a visual analysis through a provider unknown to the application.</summary>
    private static async Task CheckOtherProviderAsync(Action<bool, string> assert)
    {
        var history = new Conversation();
        var chat = new FakeChat(() =>
        [
            new(ChatRole.Assistant, [new TextReasoningContent("Je regarde")]),
            new(ChatRole.Assistant, Caption[..20]), new(ChatRole.Assistant, Caption[20..])
        ]);
        var text = await new ChatReferenceModel(chat, "autre", history: history, generationLimit: -1).AnalyzeReferencedAsync([1, 2], NoPeople, "", default);
        var (message, options) = chat.Requests.Single();
        var entry = history.Snapshot().Single().Read();
        assert(NoPeople.Resolve(text.Title) == "Lac" && entry is { State: ExchangeState.Accepted, Raw: Caption, Thinking: "Je regarde" },
            "Any chat client can supply the analysis and its reflection");
        assert(message.Role == ChatRole.User && message.Contents.OfType<DataContent>().Single() is { MediaType: "image/png" } image &&
            image.Data.Span.SequenceEqual((byte[])[1, 2]), "The preview is sent as standard image content");
        assert(options is { ModelId: "autre", Temperature: 0, MaxOutputTokens: null, ResponseFormat: ChatResponseFormatJson },
            "Deterministic JSON is requested, and an unlimited answer has no explicit limit");
    }

    /// <summary>Uses the standard efforts and keeps the levels known to a single provider.</summary>
    private static async Task CheckReasoningAsync(Action<bool, string> assert)
    {
        foreach (var (level, effort, named) in ((string, ReasoningEffort?, object?)[])
            [("false", ReasoningEffort.None, null), ("low", ReasoningEffort.Low, null), ("high", ReasoningEffort.High, null),
             ("default", null, null), ("true", null, true), ("Custom", null, "Custom")])
        {
            var chat = new FakeChat(() => [new(ChatRole.Assistant, Caption)]);
            await new ChatReferenceModel(chat, "test", think: level).AnalyzeReferencedAsync([1], NoPeople, "", default);
            var options = chat.Requests.Single().Options;
            object? property = null;
            options.AdditionalProperties?.TryGetValue("think", out property);
            assert(options.Reasoning?.Effort == effort && Equals(property, named), "Standard reflection option for " + level);
        }
    }

    /// <summary>Recognizes the standard length limit whatever the provider.</summary>
    private static async Task CheckTruncationAsync(Action<bool, string> assert)
    {
        var chat = new FakeChat(() => [new(ChatRole.Assistant, "{") { FinishReason = ChatFinishReason.Length }],
            () => [new(ChatRole.Assistant, Caption) { FinishReason = ChatFinishReason.Stop }]);
        await new ChatReferenceModel(chat, "test").AnalyzeReferencedAsync([1], NoPeople, "", default);
        assert(chat.Requests.Count == 2 && !ReferenceEquals(chat.Requests[0].Options, chat.Requests[1].Options),
            "A truncated answer is requested again, with independent options");
    }

    /// <summary>Freezes the request sent to Ollama and the non-streaming contract.</summary>
    private static async Task CheckWireAsync(Action<bool, string> assert)
    {
        var server = new Server(_ => Json(Record("Bonjour")));
        using var http = new HttpClient(server) { BaseAddress = new("http://localhost/") };
        using IChatClient chat = new OllamaChatClient(http, 4096, "initial");
        var options = new ChatOptions
        {
            ModelId = "vision", Temperature = 0, MaxOutputTokens = 2048, ResponseFormat = ChatResponseFormat.Json,
            Reasoning = new() { Effort = ReasoningEffort.None }
        };
        var response = await chat.GetResponseAsync([new(ChatRole.User, [new TextContent("Décris"), new DataContent(new byte[] { 1 }, "image/png")])], options);
        assert(response.Text == "Bonjour" && response.FinishReason == ChatFinishReason.Stop, "A complete answer is available without streaming");
        assert(server.Requests.Single() == ("http://localhost/api/chat",
            """{"model":"vision","stream":true,"format":"json","think":false,"options":{"temperature":0,"num_ctx":4096,"num_predict":2048},"messages":[{"role":"user","content":"D\u00E9cris","images":["AQ=="]}]}"""),
            "The Ollama request is unchanged");
        await chat.GetResponseAsync("Texte");
        assert(server.Requests[1].Body == """{"model":"initial","stream":true,"options":{"num_ctx":4096,"num_predict":-1},"messages":[{"role":"user","content":"Texte","images":null}]}""",
            "Absent options leave the server defaults");
        assert(chat.GetService(typeof(ChatClientMetadata)) is ChatClientMetadata { ProviderName: "ollama", DefaultModelId: "initial" },
            "The provider identifies itself");
        try { await chat.GetResponseAsync("Texte", new() { Tools = [new HostedWebSearchTool()] }); }
        catch (NotSupportedException) { assert(server.Requests.Count == 2, "Unsupported tools are refused before any request"); return; }
        throw new Exception("Tools silently ignored");
    }

    /// <summary>Retries a busy server, showing its message without leaking the internal details.</summary>
    private static async Task CheckRefusalAsync(Action<bool, string> assert)
    {
        var captured = new List<Exception>();
        var recording = new Conversation { CaptureError = (error, _, _) => { captured.Add(error); return ""; } };
        var server = new Server(n =>
        {
            if (n > 1) return Json(Record(Caption));
            var busy = Json("""{"error":"Serveur occupé"}""", HttpStatusCode.ServiceUnavailable);
            busy.Headers.RetryAfter = new(TimeSpan.Zero);
            return busy;
        });
        using var http = new HttpClient(server) { BaseAddress = new("http://localhost/") };
        await new ChatReferenceModel(new OllamaChatClient(http), "test", history: recording).AnalyzeReferencedAsync([1], NoPeople, "", default);
        var rows = recording.Snapshot().Select(entry => entry.Read()).ToArray();
        assert(rows.Length == 2 && rows[0] is { State: ExchangeState.Retrying, Raw: "Serveur occupé" } && rows[1].State == ExchangeState.Accepted,
            "A busy server is retried and its message is kept");
        assert(captured.Single() is HttpRequestException error && !error.Data.Keys.Cast<string>().Any(key => key.StartsWith("ImageCatalog.")),
            "Internal retry details never reach the error reports");
    }

    /// <summary>Reads models and reflection levels through the discovery interface.</summary>
    private static async Task CheckModelsAsync(Action<bool, string> assert)
    {
        IModelCatalog models = new OllamaModelCatalog(() => new Server(_ => Json(
            """{"models":[{"name":"b"},{"name":"a"}],"thinking":{"values":["low"]}}""")));
        var tags = await models.ListAsync(" http://localhost ", default);
        var levels = await models.GetThinkingAsync("http://localhost", "a", false, default);
        assert(tags.SequenceEqual(["a", "b"]) && levels.Values.SequenceEqual(["low", "default"]) &&
            ReferenceEquals(levels, await models.GetThinkingAsync("http://localhost/", "a", false, default)),
            "Models and cached reflection levels are discovered through an interface");
    }
}
