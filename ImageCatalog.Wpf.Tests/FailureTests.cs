using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Tests;

internal static partial class Program
{
    /// <summary>Simulates a third-party data object that cannot be rendered.</summary>
    private sealed class BrokenValue
    {
        /// <inheritdoc />
        public override string ToString() => throw new InvalidOperationException();
    }

    /// <summary>Checks capture across async boundaries, redaction, bounded history and concurrent writers.</summary>
    private static async Task CheckFailuresAsync()
    {
        var history = new FailureHistory();
        const string signature = "Run(string path, CancellationToken token) in Runner.cs:line 72";
        var trace = history.Report(new IOException(signature + "\nAuthorization: Bearer secret-a\npassword=secret-b\nhttps://user:secret-c@example.org"), "HTTP");
        Assert(trace.Details.Contains(signature) && !trace.Details.Contains("secret-"), "Keep method signatures and hide credentials");
        Exception? original = null;
        try { await Task.Run(() => throw new IOException("fichier indisponible")); }
        catch (IOException error) { original = error; }
        original!.Data["identifiant"] = 42;
        original.Data["Authorization"] = "Bearer secret-value";
        original.Data["Demande Ollama"] = "Décris le lac";
        original.Data["Réponse Ollama"] = "Le lac\npassword=secret-d";
        original.Data["objet"] = new BrokenValue();
        var group = new AggregateException(new InvalidDataException("parent", original), new ArgumentException("seconde"));
        var entry = history.Report(group, "Analyse", "photo.jpg", "Lecture");
        Assert(entry.Details.Contains(original.StackTrace!) && entry.Details.Contains("seconde") &&
            entry.Details.Contains("identifiant=42") && entry.Details.Contains("photo.jpg") &&
            entry.Details.Contains("TargetSite") && entry.Details.Contains("Source") &&
            entry.Details.Contains("HResult") && !entry.Details.Contains("secret-value"), "Capture full async failure and redact credentials");
        Assert(entry.Details.Contains("Demande Ollama" + Environment.NewLine + "Décris le lac") &&
            entry.Details.Contains("Réponse Ollama" + Environment.NewLine + "Le lac") && !entry.Details.Contains("secret-d"),
            "Copied aggregate failure includes the request and redacted model reply in distinct sections");
        Assert(entry.Details.Contains("(illisible)") && entry.Details.Contains("(indisponible)"), "Missing stack and broken data remain readable");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var previous = FailureHistory.Shared.Latest;
        await UiTasks.RunAsync(() => Task.CompletedTask, null, stop.Token);
        await UiTasks.RunAsync(() => Task.CompletedTask, null);
        Assert(previous == FailureHistory.Shared.Latest, "Ordinary progress and requested cancellation do not replace errors");
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => history.Report(new IOException($"E{i}"), "Lecture"))));
        Assert(history.Snapshot().Length == 16 && history.Snapshot()[0] == history.Latest &&
            entry.Details.Contains("parent"), "Concurrent diagnostics retain a bounded history without mutating earlier snapshots");
    }
}
