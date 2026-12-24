namespace ImageCatalog.Core;

/// <summary>Serializes progress notifications and keeps the global percentage monotonic.</summary>
internal sealed class PipelineProgress(IProgress<AnalysisProgress>? progress, int files, bool dryRun, bool detectsFaces)
{
    private readonly object gate = new();
    private readonly int faceStages = detectsFaces ? 1 : 0;
    private readonly int plannedStages = (dryRun ? 4 : 6) + (detectsFaces ? 1 : 0);
    private int completed;
    private int lastPercent;
    private int reusedWrites;

    /// <summary>Indicates whether the run started from existing checkpoints.</summary>
    public bool IsResuming { get; set; }

    /// <summary>Counts a companion that was already compliant.</summary>
    public void CountReusedWrite() => reusedWrites++;

    /// <summary>Reports the detection stage, which precedes the semantic work.</summary>
    public void ReportDetection(int count, string? path) =>
        progress?.Report(new(AnalysisPhase.DetectFaces, files, count, files, path, (int)(100L * count / files / plannedStages)));

    /// <summary>Starts a phase and resets its item counter.</summary>
    public void Begin(AnalysisPhase phase, int workItems, bool indeterminate = false)
    {
        completed = 0;
        Report(phase, workItems, indeterminate: indeterminate);
    }

    /// <summary>Counts one completed photograph in the current phase.</summary>
    public void Advance(AnalysisPhase phase, string path, bool fileChanged = false) =>
        Report(phase, files, path, advance: true, fileChanged: fileChanged);

    /// <summary>Announces the end of every stage.</summary>
    public void Complete()
    {
        completed = files;
        Report(AnalysisPhase.Complete, files);
    }

    /// <summary>Publishes a serialized update and caps in-flight work below completion.</summary>
    private void Report(AnalysisPhase phase, int workItems, string? path = null,
        bool advance = false, bool indeterminate = false, bool fileChanged = false)
    {
        if (progress is null) return;
        lock (gate)
        {
            if (advance) completed++;
            lastPercent = Percent(phase, workItems);
            progress.Report(new(phase, files, completed, workItems, path, lastPercent, indeterminate, fileChanged, reusedWrites, IsResuming));
        }
    }

    /// <summary>Gives every planned stage an equal share of the total.</summary>
    private int Percent(AnalysisPhase phase, int workItems)
    {
        if (phase == AnalysisPhase.Complete) return 100;
        var fraction = workItems == 0 ? 0 : (double)completed / workItems;
        return int.Clamp((int)(100 * (faceStages + Stage(phase) + fraction) / plannedStages), lastPercent, 99);
    }

    /// <summary>Returns the position of a semantic phase after the optional detection.</summary>
    private static int Stage(AnalysisPhase phase) => phase switch
    {
        AnalysisPhase.Analyze => 0,
        AnalysisPhase.Summarize => 1,
        AnalysisPhase.Revise => 2,
        AnalysisPhase.Verify => 3,
        AnalysisPhase.Write => 4,
        AnalysisPhase.VerifyFinal => 5,
        _ => throw new ArgumentOutOfRangeException(nameof(phase))
    };
}
