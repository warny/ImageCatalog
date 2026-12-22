using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Ollama;

namespace ImageCatalog.Tests;

/// <summary>Exercises the actual HTTP client with split UTF-8 lines and deterministic asynchronous gates.</summary>
internal static class ConversationTests
{
    /// <summary>Returns a fresh, potentially incomplete response stream per request.</summary>
    private sealed class Transport(Func<int, string, Stream> response, HttpStatusCode status = HttpStatusCode.OK, int prediction = 2048) : HttpMessageHandler
    {
        private int attempts;

        /// <summary>Inspects real serialized requests before supplying a response body.</summary>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (doc.RootElement.GetProperty("options").GetProperty("num_predict").GetInt32() != prediction)
                throw new Exception("Incorrect output token limit");
            if (!doc.RootElement.GetProperty("stream").GetBoolean() || doc.RootElement.GetProperty("think").GetBoolean())
                throw new Exception("Invalid generation options");
            string prompt = doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
            return new(status) { Content = new StreamContent(response(Interlocked.Increment(ref attempts), prompt)) };
        }
    }

    /// <summary>Splits the first line at every byte and blocks the next line until explicitly released.</summary>
    private sealed class SplitStream(string first, string last) : MemoryStream(Encoding.UTF8.GetBytes(first + last))
    {
        private readonly int boundary = Encoding.UTF8.GetByteCount(first);
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Forces reads across UTF-8 boundaries and honors body cancellation.</summary>
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position == boundary)
            {
                Blocked.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            return await base.ReadAsync(buffer[..1], token);
        }
    }

    /// <summary>Encodes one Ollama record without escaping multibyte characters.</summary>
    private static string Line(string content, bool done = true) => JsonSerializer.Serialize(new { done, message = new { content } },
        new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";

    /// <summary>Builds a short photo response.</summary>
    private static string Caption(string title) => JsonSerializer.Serialize(new { title, description = "Une randonnée", keywords = new[] { "été", "lac", "montagne" } });

    /// <summary>Encodes a complete test body.</summary>
    private static Stream Body(string value) => new MemoryStream(Encoding.UTF8.GetBytes(value));

    /// <summary>Creates a simulated local transport with no real network activity.</summary>
    private static HttpClient Http(Func<int, string, Stream> response) => new(new Transport(response)) { BaseAddress = new("http://localhost/") };

    /// <summary>Records the actual wire type and provides controlled show and chat responses.</summary>
    private sealed class ThinkingServer(Func<Stream> body) : HttpMessageHandler
    {
        public List<string> Values { get; } = [];

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = json.RootElement;
            if (request.RequestUri!.AbsolutePath == "/api/show")
                Values.Add(root.GetProperty("model").GetString()!);
            else
            {
                if (!root.GetProperty("stream").GetBoolean()) throw new Exception("Streaming required");
                Values.Add(root.TryGetProperty("think", out var think) ? think.GetRawText() : "omitted");
            }
            return new(HttpStatusCode.OK) { Content = new StreamContent(body()) };
        }
    }

    /// <summary>Exercises discovery, independent stream fields, display limits and cancellation.</summary>
    private static async Task CheckThinkingAsync(Action<bool, string> assert)
    {
        string metadata = """{"thinking":{"values":["low","medium","high","Custom"],"default":"medium"}}""";
        var server = new ThinkingServer(() => Body(metadata));
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://localhost/") };
        var catalog = new ThinkingCatalog();
        var levels = await catalog.GetAsync(http, "one", false, default);
        assert(levels.Detailed && levels.Default == "medium" && levels.Values.SequenceEqual(["low", "medium", "high", "Custom", "default"]),
            "Only declared levels plus model default");
        metadata = """{"capabilities":["thinking"]}""";
        await catalog.GetAsync(http, "one", false, default);
        var legacy = await catalog.GetAsync(http, "two", false, default);
        assert(!legacy.Detailed && legacy.Advertised && legacy.Values.SequenceEqual(["false", "true", "default"]) &&
            server.Values.SequenceEqual(["one", "two"]), "Legacy discovery, model changes and cache");
        metadata = """{"thinking":{"values":[false],"default":false}}""";
        var refreshed = await catalog.GetAsync(http, "one", true, default);
        assert(refreshed.Detailed && !refreshed.Advertised && refreshed.Values.SequenceEqual(["false", "default"]),
            "Explicit refresh discovers a model without thinking");
        var refs = new PersonReferences(1, 1, [], []);
        string start = """{"done":false,"message":{"thinking":"Été 🐈"}}""" + "\n";
        string answer = JsonSerializer.Serialize(new { done = true, message = new { thinking = " fin", content = Caption("Lac") } });
        metadata = start + """{"done":false,"message":{}}""" + "\n" + answer;
        foreach (var level in (string[])["false", "true", "default", "low", "medium", "high", "Custom"])
        {
            var history = new Conversation();
            string diagnostic = "";
            var model = new OllamaClient(http, "model", history: history, think: level, thinkingDiagnostic: text => diagnostic = text);
            await model.AnalyzeReferencedAsync([1], refs, "", default);
            var entry = history.Snapshot().Single().Read();
            string expected = level switch { "default" => "omitted", "true" or "false" => level, _ => JsonSerializer.Serialize(level) };
            assert(server.Values.Last() == expected && entry.RequestedThink == level && entry.Thinking == "Été 🐈 fin" &&
                entry.Raw == Caption("Lac") && !entry.Validated.Contains("fin") && diagnostic.Contains("Été 🐈 fin"),
                "Wire and stream separation for " + level);
        }
        var retained = new Conversation();
        metadata = JsonSerializer.Serialize(new { done = false, message = new { thinking = new string('x', 90000) } }) + "\n" + answer;
        await new OllamaClient(http, "test", history: retained).AnalyzeReferencedAsync([], refs, "", default);
        var limited = retained.Snapshot().Single().Read();
        assert(limited.ThinkingTruncated && limited.Thinking.Length < 33000 && limited.Thinking.Contains("tronquée") &&
            limited.State == ExchangeState.Accepted, "Display cap leaves the validated content intact");
        var split = new SplitStream(start, answer);
        using var slow = Http((_, _) => split);
        using var stop = new CancellationTokenSource();
        var pending = new OllamaClient(slow, "test", history: retained).AnalyzeReferencedAsync([], refs, "", stop.Token);
        await split.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        assert(retained.Snapshot().Last().Read() is { Thinking: "Été 🐈", Raw: "", State: ExchangeState.Receiving },
            "Split UTF-8 thinking is available before content");
        stop.Cancel();
        try { await pending; throw new Exception("Thinking cancellation ignored"); }
        catch (OperationCanceledException)
        {
            assert(retained.Snapshot().Last().Read().State == ExchangeState.Cancelled, "Cancelled during thinking");
        }
        var left = new SplitStream(start, answer);
        var right = new SplitStream(start.Replace("Été", "Hiver"), answer);
        using var parallel = Http((number, _) => number == 1 ? left : right);
        var concurrent = new Conversation();
        var engine = new OllamaClient(parallel, "test", history: concurrent);
        var first = engine.AnalyzeReferencedAsync([], refs, "A", default);
        await left.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = engine.AnalyzeReferencedAsync([], refs, "B", default);
        await right.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var rows = concurrent.Snapshot();
        assert(rows[0].Read(false).Thinking.Length == 0 && rows[0].Read(true).Thinking == "Été 🐈" &&
            rows[1].Read().Thinking == "Hiver 🐈", "Visibility does not erase or mix active traces");
        right.Release.SetResult();
        await second;
        left.Release.SetResult();
        await first;
        assert(rows[0].Read().Thinking == "Été 🐈 fin" && rows[1].Read().Thinking == "Hiver 🐈 fin",
            "Interleaved exchanges retain independent traces after completion");
        metadata = start + """{"done":true,"done_reason":"length"}""";
        int calls = server.Values.Count;
        try { await new OllamaClient(http, "test", think: "high").AnalyzeReferencedAsync([], refs, "", default); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("num_predict"))
        {
            assert(server.Values.Count == calls + 1, "No repeated costly generation on budget exhaustion");
            return;
        }
        throw new Exception("Truncated thinking accepted");
    }

    /// <summary>Checks streaming, isolation, corrective retries, disclosure, closure and retention.</summary>
    internal static async Task RunAsync(Action<bool, string> assert)
    {
        await CheckThinkingAsync(assert);
        var history = new Conversation();
        var empty = new PersonReferences(1, 1, [], []);
        foreach (var budget in new[] { 4096, -1 })
        {
            using var server = new HttpClient(new Transport((_, _) => Body(Line(Caption("Lac"))), prediction: budget))
                { BaseAddress = new("http://localhost/") };
            await new OllamaClient(server, "test", generationLimit: budget).AnalyzeReferencedAsync([1], empty, "", default);
            assert(true, "Configured generation limit sent to Ollama: " + budget);
        }
        var split = new SplitStream(Line("{\"title\":\"Été", false), Line("\",\"description\":\"Lac\",\"keywords\":[\"eau\",\"lac\",\"été\"]}"));
        using var http = Http((n, _) => n == 1 ? split : Body(Line(Caption("Autre"))));
        var client = new OllamaClient(http, "test", history: history);
        var first = client.AnalyzeReferencedAsync([1, 2, 3], empty, "A", default);
        await split.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        assert(!first.IsCompleted && history.Snapshot().Single().Read() is { State: ExchangeState.Receiving } partial &&
            partial.Raw.EndsWith("Été") && !partial.Prompt.Contains("AQID"), "Partial UTF-8 content visible before done");
        var second = await client.AnalyzeReferencedAsync([1], empty, "B", default);
        split.Release.SetResult();
        var completed = await first;
        var rows = history.Snapshot().Select(e => e.Read()).ToArray();
        assert(empty.Resolve(completed.Title) == "Été" && empty.Resolve(second.Title) == "Autre" && rows[0].Id != rows[1].Id &&
            rows.All(e => e.State == ExchangeState.Accepted) && !rows[0].Raw.Contains("Autre"), "Independent concurrent replies");
        var invalidHistory = new Conversation();
        string? sent = null;
        using var invalidReply = Http((_, prompt) =>
        {
            sent = prompt;
            return Body(Line("{incorrect"));
        });
        try
        {
            await new OllamaClient(invalidReply, "test", history: invalidHistory).AnalyzeReferencedAsync([1, 2, 3], empty, "journal", default);
            throw new Exception("Invalid response accepted");
        }
        catch (JsonException ex)
        {
            assert(sent != null && Equals(ex.Data["Demande Ollama"], sent) && Equals(ex.Data["Réponse Ollama"], "{incorrect") &&
                !sent.Contains("AQID"), "Failure captures the exact final request and rejected model response without image bytes");
        }
        using var missing = new HttpClient(new Transport((_, _) => Body("""{"error":"Modèle absent"}"""), HttpStatusCode.NotFound))
            { BaseAddress = new("http://localhost/") };
        try
        {
            await new OllamaClient(missing, "test", history: invalidHistory).AnalyzeReferencedAsync([1], empty, "journal", default);
            throw new Exception("HTTP failure ignored");
        }
        catch (HttpRequestException ex)
        {
            assert(ex.StatusCode == HttpStatusCode.NotFound && Equals(ex.Data["Réponse HTTP Ollama"], "Modèle absent"),
                "HTTP diagnostic retains the Ollama error body and status");
        }
        var summaries = new Conversation();
        using var truncated = Http((n, prompt) =>
        {
            if (n == 1) return Body("""{"done":true,"done_reason":"length","message":{"content":"fin partielle"}}""");
            if (!prompt.Contains("Condense les observations")) throw new Exception("Repeated truncated prompt");
            return Body(Line("""{"context":"Randonnée"}"""));
        });
        var summary = await new OllamaClient(truncated, "test", history: summaries).SummarizeReferencesAsync([], "", true, default);
        assert(summary.Contains("context") && summaries.Snapshot().Length == 2 &&
            summaries.Snapshot()[0].Read() is { Raw: "fin partielle", State: ExchangeState.Rejected },
            "Truncated summary retains its final fragment and retries with a shorter requested output");
        foreach (var broken in new[] { Line(Caption("A"), false), Line("a", false) + "{\"error\":\"failure\"}\n",
            "{bad", Line(new string('x', 65537)), "{\"done\":true,\"done_reason\":\"length\"}", Line("invalid") })
        {
            using var bad = Http((_, _) => Body(broken));
            try { await new OllamaClient(bad, "test").AnalyzeReferencedAsync([1], empty, "test", default); throw new Exception("Bad stream accepted"); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException) { assert(true, "Rejected incomplete or invalid stream"); }
        }
        foreach (bool cancel in new[] { true, false })
        {
            var stalled = new SplitStream(Line("partial", false), "");
            using var paused = Http((_, _) => stalled);
            if (!cancel) paused.Timeout = TimeSpan.FromMilliseconds(300);
            using var stop = new CancellationTokenSource();
            var task = new OllamaClient(paused, "test", history: history).AnalyzeReferencedAsync([1], empty, "", stop.Token);
            await stalled.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancel) stop.Cancel();
            try { await task.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("Blocked response accepted"); }
            catch (OperationCanceledException ex)
            {
                assert(Equals(ex.Data["Réponse Ollama partielle"], "partial"), "Interrupted stream retains partial reply in failure details");
                assert(history.Snapshot().Last().Read().State == (cancel ? ExchangeState.Cancelled : ExchangeState.Failed), "Timeout distinct from user cancellation");
            }
        }
        const string name = "Élise d’Or";
        var refs = new PersonReferences(100, 100, [new("urn:person:1", name)], [new("urn:face:1", "urn:person:1", new(.2f, .2f, .5f, .5f))]);
        foreach (bool disclose in new[] { false, true })
        {
            var run = new Conversation();
            using var server = Http((n, prompt) =>
            {
                if (prompt.Contains(name) != disclose || prompt.Contains("urn:person") || n % 2 == 0 && !prompt.Contains("Correction requise"))
                    throw new Exception("Incorrect projection or retry");
                return Body(Line(Caption(n % 2 == 1 ? "Une personne" : disclose ? $"[{name}]" : "[IC_P1]")));
            });
            var model = new OllamaClient(server, "test", history: run, sendNames: disclose);
            var result = await model.AnalyzeReferencedAsync([1], refs, "Tournette", default);
            var revision = await model.ReviseReferencesAsync(new("[IC_P1]", "Lac", ["été", "lac", "montagne"]), refs, "{}", "", default);
            var events = run.Snapshot().Select(e => e.Read()).ToArray();
            assert(result == revision || result.Title == revision.Title, "Persistent target remains identical");
            assert(events.Length == 4 && events[0].State == ExchangeState.Rejected && events[2].State == ExchangeState.Rejected &&
                events[3].Resolved.Contains(name) && events[3].Validated.Contains("urn:person:1"), "Reject generic portrait and lost revision reference");
        }
        var nonPortrait = new PersonReferences(1, 1, [new("urn:person:2", "Mamie")], []);
        nonPortrait.CheckCoverage(new(nonPortrait.PersistResponse("Lac"), nonPortrait.PersistResponse("Vue"), []), null);
        assert(!nonPortrait.Json.Contains("Mamie"), "Unlocalized identity does not force a mention");
        var plain = new OllamaClient(http, "test");
        var baseline = Stopwatch.StartNew();
        for (int i = 0; i < 500; i++) await plain.AnalyzeReferencedAsync([1], empty, "test", default);
        Console.WriteLine($"Conversation disabled 500 calls: {baseline.ElapsedMilliseconds} ms");
        var concurrent = new Conversation();
        var parallel = new OllamaClient(http, "test", history: concurrent);
        baseline.Restart();
        await Parallel.ForEachAsync(Enumerable.Range(0, 500), new ParallelOptions { MaxDegreeOfParallelism = 4 },
            async (index, token) => { await parallel.AnalyzeReferencedAsync([1], empty, index.ToString(), token); });
        Console.WriteLine($"Conversation 4 workers 500 calls: {baseline.ElapsedMilliseconds} ms");
        assert(concurrent.Snapshot().Length == 64 && concurrent.Removed == 436, "Concurrent history eviction");
        var collision = new PersonReferences(100, 100, [new("urn:a", "Pierre"), new("urn:b", "IC_P1")], []);
        try { collision.PersistResponse("[IC_P1]"); throw new Exception("Alias collision"); }
        catch (InvalidDataException) { assert(true, "Reserved alias collision refused"); }
        assert(collision.Resolve(collision.PersistResponse("[IC_P2]")) == "Pierre", "Unlocalized collision has a usable alias");
        SemanticPerson[] reserved = [new("urn:a", "IC_F1"), new("urn:b", "IC_P1"), new("urn:c", "IC_I1IC_F1")];
        SemanticFace[] faces = [new("urn:f", "urn:a", new(.1f, .1f, .2f, .2f))];
        var local = new PersonReferences(100, 100, reserved, faces);
        var group = new PersonReferences(100, 100, reserved, faces, photograph: "IC_I1");
        assert(local.Resolve(local.PersistResponse("[IC_F2]")) == "IC_F1" &&
            group.Resolve(group.PersistResponse("[IC_I1IC_F2]")) == "IC_F1" &&
            group.Json == new PersonReferences(100, 100, reserved.Reverse().ToArray(), faces, photograph: "IC_I1").Json,
            "Stable scoped aliases skip simultaneous collisions");
        var supplied = new PersonReferences(1, 1, [new("urn:a", "Pierre Marty"), new("urn:b", "Anne"), new("urn:c", "Pierre")], []);
        var attempts = new List<string>();
        using var repair = Http((n, prompt) =>
        {
            attempts.Add(prompt);
            return Body(Line(n switch
            {
                1 => "{}",
                2 => """{"title":"Vue"}""",
                _ => """{"title":"[Pierre]","description":"Mur de pierre","keywords":["pierre"," #randonnée ","RANDONNÉE",""]}"""
            }));
        });
        var fixedCaption = await new OllamaClient(repair, "test", sendNames: true)
            .AnalyzeReferencedAsync([1], supplied, "", default);
        assert(fixedCaption.Keywords.SequenceEqual(["pierre", "randonnée"]) &&
            attempts[1].StartsWith("Correction requise : Fournis un titre") &&
            attempts[2].StartsWith("Correction requise : Fournis une description"), "Corrective feedback and benign keyword normalization");
        var renamed = new PersonReferences(1, 1, [new("urn:a", "Paul"), new("urn:b", "Anne"), new("urn:c", "Pierre")], []);
        using var bare = Http((n, _) => Body(Line(Caption(n == 1 ? "Pierre et [Anne]" : "Pierre Marty contemple le lac avec [Anne]"))));
        var trace = new Conversation();
        var corrected = await new OllamaClient(bare, "test", history: trace, sendNames: true).AnalyzeReferencedAsync([1], supplied, "", default);
        assert(trace.Snapshot().Length == 2 && renamed.Resolve(corrected.Title) == "Paul contemple le lac avec Anne",
            "Mixed bare first name retried and longest exact subject converted for offline rename");
        assert(supplied.GuardMentions("Un mur de pierre borde le sentier de Pierrette.") == "Un mur de pierre borde le sentier de Pierrette.",
            "Lowercase common noun and embedded name are not people");
        var twins = new PersonReferences(1, 1, [new("urn:a", "Jean D’Arcy"), new("urn:b", "Jean D’Arcy")], []);
        try { twins.GuardMentions("Jean D’Arcy marche"); throw new Exception("Homonym"); }
        catch (InvalidDataException) { assert(true, "Unmarked homonyms rejected"); }
        try { supplied.GuardMentions("Pierre Marty", true); throw new Exception("Keyword"); }
        catch (InvalidDataException) { assert(true, "Known keyword rejected"); }
        foreach (float size in new[] { .6f, .18f, .08f, .03f })
        {
            var portrait = new PersonReferences(1, 1, [new("urn:p", "Anne")], [new("urn:f", "urn:p", new(0, 0, size, size))]);
            bool refused = false;
            try { portrait.CheckCoverage(new(portrait.PersistResponse("Vue"), portrait.PersistResponse("Lac"), []), null); }
            catch (InvalidDataException) { refused = true; }
            assert(refused == (size == .6f), "Geometric omission check " + size);
        }
        var publications = new Conversation();
        await Task.WhenAll(new[] { "a/photo.jpg", "b/photo.jpg" }.Select(path => Task.Run(() =>
            publications.RecordResult(path, new(true, null) { SemanticResult = path }, path.StartsWith('b')))));
        assert(publications.Results().All(r => r.Text.EndsWith(r.Path) && r.Text.StartsWith(r.Path.StartsWith('b') ? "Simulation" : "Publié")),
            "Separate successful and simulated publications by full path");
        var brackets = new PersonReferences(100, 100, [new("urn:a", "Léo [Jr]")], []);
        assert(brackets.Resolve(brackets.PersistResponse("[IC_P1]")) == "Léo [Jr]", "Alias for unrepresentable name");
        using var generic = Http((n, _) => Body(Line(Caption("Portrait"))));
        var rejected = new Conversation();
        try { await new OllamaClient(generic, "test", history: rejected).AnalyzeReferencedAsync([1], refs, "", default); throw new Exception("Portrait omitted"); }
        catch (InvalidDataException)
        {
            assert(rejected.Snapshot().Length == 3 && rejected.Snapshot().Last().Read().State == ExchangeState.Failed, "Omission retry limit");
        }
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 500; i++) await client.AnalyzeReferencedAsync([1], empty, "test", default);
        var kept = history.Snapshot();
        assert(kept.Length == 64 && history.Removed == 440, "History bounded over long runs");
        Console.WriteLine($"Conversation 500 calls: {watch.ElapsedMilliseconds} ms, retained UTF16 payload bytes: {kept.Select(e => e.Read()).Sum(r => 2 * (r.Raw.Length + r.Prompt.Length + r.Validated.Length))}");
        history.Clear();
        assert(history.Snapshot().Length == 0, "Manual history clearing");
    }
}
