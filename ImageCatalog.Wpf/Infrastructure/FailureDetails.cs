using System.Collections;
using System.Text;
using System.Text.RegularExpressions;

namespace ImageCatalog.Wpf.Infrastructure;

/// <summary>Immutable local diagnostic. No reference to the original exception graph is retained.</summary>
public sealed record FailureDetails(DateTimeOffset Time, string Operation, string? Path, string? Phase,
    string Summary, string Details)
{
    private static readonly Regex Secrets = new(
        @"(?im)(?:\b(?:authorization|cookie|mot de passe|password|passwd|secret|(?:access[-_]?|refresh[-_]?)?token|api[-_]?key)[""']*\s*[:=]\s*|\bbearer\s+)[^\r\n]*|(?<=://)[^/\s]+:[^/\s]+@",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>Isolates broken exception getters and unsafe string conversions.</summary>
    private static string Safe(Func<object?> read)
    {
        try { return Secrets.Replace(read()?.ToString() ?? "(indisponible)", "[masqué]"); }
        catch (Exception) { return "(illisible)"; }
    }

    /// <summary>Captures the original stack, all inner branches and contextual fields at the catch site.</summary>
    internal static FailureDetails Capture(Exception error, string operation, string? path, string? phase)
    {
        var time = DateTimeOffset.Now;
        operation = Safe(() => operation);
        if (path != null) path = Safe(() => path);
        if (phase != null) phase = Safe(() => phase);
        var text = new StringBuilder().AppendLine($"{time:O} · {operation}");
        if (path != null) text.AppendLine($"Chemin : {path}");
        if (phase != null) text.AppendLine($"Phase : {phase}");
        var pending = new Stack<Exception>();
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(error);
        while (pending.TryPop(out var item))
        {
            if (!seen.Add(item)) continue;
            text.AppendLine().AppendLine($"Exception {seen.Count} · {item.GetType().FullName}")
                .AppendLine(Safe(() => item.Message)).AppendLine($"HResult : 0x{item.HResult:X8}")
                .AppendLine($"Source : {Safe(() => item.Source)}")
                .AppendLine($"TargetSite : {Safe(() => item.TargetSite)}")
                .AppendLine("Pile d’appels").AppendLine(Safe(() => item.StackTrace));
            try
            {
                foreach (DictionaryEntry pair in item.Data)
                {
                    string key = Safe(() => pair.Key);
                    if (key is "Demande Ollama" or "Réponse Ollama" or "Réponse Ollama partielle" or "Réponse HTTP Ollama")
                    {
                        text.AppendLine().AppendLine(key).AppendLine(Safe(() => pair.Value));
                        continue;
                    }
                    string line = Safe(() => key + "=" + pair.Value);
                    text.AppendLine(line);
                }
            }
            catch (Exception) { text.AppendLine("Données supplémentaires illisibles."); }
            if (item is AggregateException aggregate)
                foreach (var inner in aggregate.InnerExceptions.Reverse()) pending.Push(inner);
            else if (item.InnerException != null) pending.Push(item.InnerException);
        }
        text.AppendLine().AppendLine("Exception.ToString()").AppendLine(Safe(() => error.ToString()));
        return new(time, operation, path, phase, Safe(() => error.Message), text.ToString());
    }

    /// <summary>Displays a concise history label without truncating the copyable details.</summary>
    public override string ToString() => $"{Time:HH:mm:ss} · {Operation} · {Summary}";
}

/// <summary>Maintains the most recent local failures independently of progress and informational messages.</summary>
public sealed class FailureHistory : ViewModel
{
    private readonly Queue<FailureDetails> entries = new();
    public static FailureHistory Shared { get; } = new();
    public FailureDetails? Latest { get { lock (entries) return entries.LastOrDefault(); } }

    /// <summary>Returns a stable snapshot so an incoming failure cannot change the selected diagnostic.</summary>
    public FailureDetails[] Snapshot()
    {
        lock (entries) return entries.Reverse().ToArray();
    }

    /// <summary>Publishes a captured error. Callers handle requested cancellation before reaching this boundary.</summary>
    public FailureDetails Report(Exception error, string operation, string? path = null, string? phase = null)
    {
        var entry = FailureDetails.Capture(error, operation, path, phase);
        lock (entries)
        {
            entries.Enqueue(entry);
            if (entries.Count > 16) entries.Dequeue();
        }
        // Only scalar properties are bound. WPF dispatches their refresh to the owning UI thread.
        Notify(nameof(Latest));
        return entry;
    }
}
