using ImageCatalog.Core;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.Settings;

namespace ImageCatalog.Wpf.Tests;

internal static partial class Program
{
    /// <summary>Exposes delayed progress notifications independently of a successful pipeline completion.</summary>
    private sealed class LateRunner : IAnalysisRunner
    {
        public IProgress<AnalysisProgress>? Last { get; set; }

        /// <inheritdoc />
        public Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> opened,
            Action<string> diagnostic, CancellationToken token)
        {
            Last = progress;
            if (request.FacesOnly)
                progress.Report(new(AnalysisPhase.WriteFaceCache, 1, 1, 1, request.Files.Single(), 90, FileChanged: true));
            progress.Report(new(AnalysisPhase.Complete, 1, 1, 1, null, 100));
            return Task.CompletedTask;
        }
    }

    /// <summary>Exercises the UI finalization barrier, terminal state lifetime and stale progress rejection.</summary>
    private static async Task CheckExecutionAsync()
    {
        using var directory = new DirectorySession(new BrowserStub((path, _) =>
            Task.FromResult(new DirectorySelection(path, ["photo.jpg"]))));
        await directory.SelectAsync("photos");
        var runner = new LateRunner();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var model = new AnalysisViewModel(directory, () => new CatalogPreferences(), () => "", runner);
        model.AwaitMetadata = () => { started.TrySetResult(); return gate.Task; };
        var task = model.Analyze.ExecuteAsync();
        await started.Task;
        Assert(model.State == ExecutionState.Finalizing && model.IsRunning, "Complete does not bypass metadata finalization");
        var first = model.History;
        var late = runner.Last!;
        gate.SetResult(true);
        await task;
        await directory.SelectAsync("elsewhere");
        Assert(model.State == ExecutionState.Success && model.Progress?.Percent == 100 && first == model.History,
            "Success survives navigation");
        model.AwaitMetadata = () => Task.FromResult(false);
        await model.Analyze.ExecuteAsync();
        late.Report(new(AnalysisPhase.Analyze, 1, 0, 1, null, 3));
        Assert(model.State == ExecutionState.Warning && model.History != first && model.History.Snapshot().Length == 0,
            "New session and metadata warning without stale HTTP exchanges");
        started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        model.AwaitMetadata = () => { started.TrySetResult(); return gate.Task; };
        var cancelled = model.Analyze.ExecuteAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        model.Cancel.Execute(null);
        await cancelled.WaitAsync(TimeSpan.FromSeconds(5));
        gate.SetResult(true);
        Assert(model.State == ExecutionState.Cancelled, "A late refresh cannot turn cancellation into success");
        started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var faces = model.DetectFaces.ExecuteAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(model.State == ExecutionState.Finalizing && !faces.IsCompleted, "Face writes await metadata");
        gate.SetResult(false);
        await faces;
        Assert(model.State == ExecutionState.Warning, "Incomplete face refresh cannot succeed");
        model.UpdateCatalog(ExecutionState.Running, "Indexation", null, false);
        model.UpdateCatalog(ExecutionState.Running, "Indexation", 34, false);
        model.UpdateCatalog(ExecutionState.Cancelled, "Annulé", null, false);
        Assert(model.Progress?.Percent == 34 && model.State == ExecutionState.Cancelled, "Cancellation keeps actual progress");
        using var failure = new AnalysisViewModel(directory, () => new CatalogPreferences(), () => "",
            new CallbackAnalysisRunner(() => throw new IOException("échec")));
        await failure.Analyze.ExecuteAsync();
        Assert(failure.State == ExecutionState.Failed && failure.Failure != null, "Terminal failure with linked details");
    }
}
