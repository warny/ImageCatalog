using System.Text;
using System.Text.RegularExpressions;
using ImageCatalog.Core;

namespace ImageCatalog.Ollama;

/// <summary>Lifecycle of one HTTP attempt, independently of pipeline progress.</summary>
public enum ExchangeState { Preparing, Sent, Waiting, Receiving, Validating, Accepted, Rejected, Retrying, Failed, Cancelled }

/// <summary>Immutable UI-neutral snapshot, with no request headers or image payload.</summary>
public sealed record Exchange(Guid Session, Guid Id, string Phase, string Subject, int Attempt, string Model,
    DateTimeOffset Start, DateTimeOffset? End, ExchangeState State, string Prompt, string Images,
    string Raw, string Validated, string Resolved, string Reason, object? Diagnostic, long Revision,
    string RequestedThink = "false", [property: System.Text.Json.Serialization.JsonIgnore] string Thinking = "",
    bool ThinkingTruncated = false);

/// <summary>Bounded per-run history. Consumers poll at display frequency, never at token frequency.</summary>
public sealed class Conversation
{
    private readonly Queue<(string Path, string Text)> results = new();

    /// <summary>Captures a successful writer return under the session and exact source path.</summary>
    public void RecordResult(string path, SidecarWriteResult result, bool simulate)
    {
        if (result.SemanticResult == null) return;
        string status = simulate ? "Simulation · aucune écriture" : result.Changed ? "Publié" : "Inchangé · aucune écriture";
        var text = Clean(status + "\n" + result.SemanticResult);
        lock (entries)
        {
            if (results.Count == 64) results.Dequeue();
            results.Enqueue((path, text));
        }
    }

    /// <summary>Returns bounded publication summaries, including offline operations.</summary>
    public (string Path, string Text)[] Results() { lock (entries) return results.ToArray(); }

    private readonly Queue<Entry> entries = new();
    public Guid Session { get; } = Guid.NewGuid();
    public int Removed { get; private set; }
    public Func<Exception, string, string, object>? CaptureError { get; init; }

    /// <summary>Returns stable handles in start order, leaving large text in the selected entry only.</summary>
    public Entry[] Snapshot() { lock (entries) return entries.ToArray(); }

    /// <summary>Discards prior exchanges without affecting any request in progress.</summary>
    public void Clear() { lock (entries) { entries.Clear(); results.Clear(); Removed = 0; } }

    /// <summary>Starts a correlated request and evicts old entries independently of active workers.</summary>
    internal Entry Begin(string phase, int attempt, string model, string prompt, string images, string think)
    {
        var scope = ConversationScope.Current.Value;
        var item = new Entry(this, new(Session, Guid.NewGuid(), phase, scope?.Subject ?? "Appel direct",
            attempt, Clean(model), DateTimeOffset.Now, null, ExchangeState.Preparing, Clean(prompt), images, "", "", "", "", null, 0, think));
        lock (entries)
        {
            if (entries.Count == 64) { entries.Dequeue(); Removed++; }
            entries.Enqueue(item);
        }
        return item;
    }

    /// <summary>Redacts common credentials and caps each displayed field independently.</summary>
    private static string Clean(string value)
    {
        try
        {
            string safe = Regex.Replace(value, @"(?i)(?:\b(?:authorization|cookie|mot de passe|password|passwd|secret|(?:access[-_]?|refresh[-_]?)?token|api[-_]?key)[""']*\s*[:=]\s*|\bbearer\s+)[^\r\n]*|(?<=://)[^/\s]+:[^/\s]+@", "[masqué]",
                RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150));
            return safe.Length <= 65536 ? safe : safe[..65536] + "… [limite d’affichage]";
        }
        catch (RegexMatchTimeoutException) { return "[contenu masqué]"; }
    }

    /// <summary>Accumulates one stream under its own lock, without retaining a raw exception graph.</summary>
    public sealed class Entry
    {
        private readonly Conversation owner;
        private Exchange data;
        private readonly StringBuilder buffer = new();
        private readonly StringBuilder thoughts = new();
        private const int ThinkingLimit = 32768;
        private long revision;

        /// <summary>Captures initial request metadata.</summary>
        internal Entry(Conversation history, Exchange initial) => (owner, data) = (history, initial);
        public Guid Id => data.Id;
        public long Revision => Interlocked.Read(ref revision);

        /// <summary>Materializes text on demand, outside the writer's critical section.</summary>
        public Exchange Read() => Read(true);

        /// <summary>Skips materializing sensitive text when the consumer has no use for it.</summary>
        public Exchange Read(bool includeThinking)
        {
            Exchange copy;
            lock (buffer) copy = data with { Raw = buffer.ToString(), Thinking = includeThinking ? thoughts.ToString() : "", Revision = revision };
            return copy with { Raw = Clean(copy.Raw), Thinking = Clean(copy.Thinking) +
                (includeThinking && copy.ThinkingTruncated ? "… [réflexion tronquée pour l’affichage]" : "") };
        }

        /// <summary>Caps retained thinking independently, never interrupting the response stream.</summary>
        internal void AppendThinking(string fragment)
        {
            lock (buffer)
            {
                if (data.ThinkingTruncated || fragment.Length == 0) return;
                int take = int.Min(ThinkingLimit - thoughts.Length, fragment.Length);
                if (take > 0 && char.IsHighSurrogate(fragment[take - 1])) take--;
                thoughts.Append(fragment, 0, take);
                data = data with { State = ExchangeState.Receiving, ThinkingTruncated = take < fragment.Length };
                Interlocked.Increment(ref revision);
            }
        }

        /// <summary>Appends only decoded assistant content.</summary>
        internal void Append(string fragment)
        {
            lock (buffer)
            {
                if (data.State != ExchangeState.Receiving) data = data with { State = ExchangeState.Receiving };
                buffer.Append(fragment);
                Interlocked.Increment(ref revision);
            }
        }

        /// <summary>Records state changes and freezes validation results or error details.</summary>
        internal void Set(ExchangeState state, string validated = "", string resolved = "", Exception? error = null)
        {
            object? detail = null;
            if (error != null)
            {
                try
                {
                    var exchange = Read(false);
                    error.Data["Demande Ollama"] = exchange.Prompt;
                    string label = error is HttpRequestException { StatusCode: not null } ? "Réponse HTTP Ollama" :
                        exchange.State == ExchangeState.Validating ? "Réponse Ollama" : "Réponse Ollama partielle";
                    error.Data[label] = exchange.Raw.Length == 0 ? "(aucun texte reçu)" : exchange.Raw;
                    detail = owner.CaptureError?.Invoke(error, exchange.Phase, exchange.Subject);
                }
                catch (Exception) { /* Observers must not change the result of an inference. */ }
            }
            lock (buffer)
            {
                data = data with { State = state, Validated = Clean(validated), Resolved = Clean(resolved),
                    Reason = Clean(error?.Message ?? ""), Diagnostic = detail,
                    End = state >= ExchangeState.Accepted ? DateTimeOffset.Now : null };
                Interlocked.Increment(ref revision);
            }
        }
    }
}
