using ImageCatalog.Core;

namespace ImageCatalog.Tests;

/// <summary>Checks the pipeline components independently of files, inference and persistence.</summary>
internal static class PipelineComponentTests
{
    /// <summary>Runs every component check.</summary>
    public static void Run(Action<bool, string> assert)
    {
        CheckProgress(assert);
        CheckContexts(assert);
    }

    /// <summary>Checks that the percentage follows the planned stages, never decreases and ends at 100.</summary>
    private static void CheckProgress(Action<bool, string> assert)
    {
        var recorder = new Recorder();
        var progress = new PipelineProgress(recorder, files: 2, dryRun: false, detectsFaces: false);
        progress.Begin(AnalysisPhase.Analyze, 2);
        progress.Advance(AnalysisPhase.Analyze, "a.jpg");
        progress.Advance(AnalysisPhase.Analyze, "b.jpg");
        progress.Begin(AnalysisPhase.Summarize, 0);
        progress.CountReusedWrite();
        progress.Begin(AnalysisPhase.VerifyFinal, 2);
        progress.Advance(AnalysisPhase.VerifyFinal, "a.jpg");
        progress.Advance(AnalysisPhase.VerifyFinal, "b.jpg");
        assert(recorder.Values.Select(value => value.Percent).SequenceEqual([0, 8, 16, 16, 83, 91, 99]),
            "Progress gives each planned stage an equal share and stays below completion.");
        assert(recorder.Values[^1].ReusedWrites == 1 && recorder.Values[^1].Completed == 2, "Progress reports reused companions and the stage counter.");
        progress.Complete();
        assert(recorder.Values[^1] is { Phase: AnalysisPhase.Complete, Percent: 100, Completed: 2 }, "Only completion reports 100%.");

        recorder = new Recorder();
        progress = new PipelineProgress(recorder, files: 1, dryRun: true, detectsFaces: true);
        progress.ReportDetection(1, "a.jpg");
        progress.Begin(AnalysisPhase.Analyze, 1);
        assert(recorder.Values.Select(value => value.Percent).SequenceEqual([20, 20]), "Detection precedes the four stages of a simulation.");
    }

    /// <summary>Checks the capture of confirmed names and the detection of their changes.</summary>
    private static void CheckContexts(Action<bool, string> assert)
    {
        var stamp = new SourceStamp(10, 20);
        var catalog = new Dictionary<string, ConfirmedPhotographContext?>
        {
            ["named"] = new(stamp, ["Alice"], "v1"), ["unnamed"] = new(stamp, [], "v1"), ["absent"] = null
        };
        var contexts = new ConfirmedContexts(path => catalog[path]);
        contexts.Capture(["named", "unnamed", "absent"], default);
        assert(contexts.HasAnnotations && contexts.Annotation("named") == "[\"Alice\"]", "Confirmed names are captured before inference.");
        assert(contexts.Annotation("unnamed") is null && contexts.DependencyKey("unnamed") == "v1", "A nameless context keeps its dependency.");
        assert(contexts.DependencyKey("absent") is null, "An absent context has no dependency.");
        foreach (var path in catalog.Keys) contexts.Verify(path);
        contexts.VerifyStamp("named", stamp);
        contexts.VerifyStamp("absent", new(1, 1));
        assert(Fails(() => contexts.VerifyStamp("named", new(11, 20))), "A replaced original is refused.");
        catalog["named"] = new(stamp, ["Alice"], "v2");
        catalog["absent"] = new(stamp, [], "v1");
        assert(Fails(() => contexts.Verify("named")) && Fails(() => contexts.Verify("absent")), "A changed or new dependency is refused.");

        var disconnected = new ConfirmedContexts(null);
        disconnected.Capture(["named"], default);
        disconnected.Verify("named");
        assert(!disconnected.HasAnnotations, "A run without catalog has no confirmed names.");
    }

    /// <summary>Detects the explicit refusal of an observation.</summary>
    private static bool Fails(Action action)
    {
        try { action(); return false; }
        catch (IOException) { return true; }
    }

    /// <summary>Records updates synchronously, unlike <see cref="Progress{T}"/>.</summary>
    private sealed class Recorder : IProgress<AnalysisProgress>
    {
        public List<AnalysisProgress> Values { get; } = [];

        /// <inheritdoc />
        public void Report(AnalysisProgress value) => Values.Add(value);
    }
}
