using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Features.FaceRegions;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Infrastructure;
using ImageCatalog.Ollama;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Terminal success is owned by the UI operation, independently of pipeline counters.</summary>
public enum ExecutionState { Idle, Running, Finalizing, Success, Warning, Cancelled, Failed }

/// <summary>Manages commands, the active run lifetime, and the status reported by the pipeline.</summary>
public sealed class AnalysisViewModel : ViewModel, IDisposable
{
    private readonly DirectorySession directory;
    private readonly Func<CatalogPreferences> preferences;
    private readonly Func<string> instruction;
    private readonly IAnalysisRunner runner;
    private readonly FaceDetectionCache? faceCache;
    private CancellationTokenSource? active;
    private Task? running;
    private bool cancelling;

    /// <summary>Creates commands that capture their inputs at invocation time.</summary>
    public AnalysisViewModel(DirectorySession directory, Func<CatalogPreferences> preferences, Func<string> instruction,
        IAnalysisRunner runner, IErrorPresenter? errors = null, FaceDetectionCache? faceCache = null)
    {
        this.directory = directory;
        this.preferences = preferences;
        this.instruction = instruction;
        this.runner = runner;
        this.faceCache = faceCache;
        Analyze = new(() => Start(false), CanAnalyze, errors);
        Consolidate = new(() => Start(false, consolidate: true), CanAnalyze, errors);
        Reanalyze = new(() => Start(true), CanAnalyze, errors);
        Resolve = new(() => Start(false, resolve: true), CanStart, errors);
        DetectFaces = new(() => Start(false, facesOnly: true), CanStart, errors);
        Cancel = new(RequestCancel, () => active is not null && !cancelling, errors);
        directory.Changed += OnDirectoryChanged;
    }

    public Command Analyze { get; }
    public Command Consolidate { get; }
    public Command Reanalyze { get; }
    public Command Resolve { get; }
    public Command DetectFaces { get; }
    public Command Cancel { get; }
    public bool IsRunning => active is not null;
    internal Func<bool>? CanStartCatalogOperation { get; set; }
    public event Action<string>? CompanionWritten;
    internal event Action<CatalogConnectionException>? CatalogUnavailable;
    internal Func<Task<bool>>? AwaitMetadata { get; set; }

    /// <summary>Shares the terminal display with the mutually exclusive catalog worker.</summary>
    internal void UpdateCatalog(ExecutionState state, string message, int? percent, bool simulate)
    {
        if (active != null) return;
        if (state == ExecutionState.Running && percent == null)
        {
            History = new();
            Failure = null;
            Error = StatePath = RunDirectory = null;
            Progress = null;
        }
        State = state;
        Simulation = simulate;
        Message = message;
        if (percent is int value) Progress = new(AnalysisPhase.Analyze, 0, 0, 0, null, value);
        NotifyRun();
    }

    public Conversation History { get; private set; } = new();
    public ExecutionState State { get; private set; }
    public bool Simulation { get; private set; }
    public AnalysisProgress? Progress { get; private set; }
    public string? StatePath { get; private set; }
    public string? RunDirectory { get; private set; }
    public string? Message { get; private set; }
    public FailureDetails? Failure { get; private set; }
    public string? Error { get; private set; }

    /// <summary>Cancels a run and waits for cooperative shutdown.</summary>
    public async Task StopAsync()
    {
        RequestCancel();
        if (running is { } task) await task;
    }

    /// <summary>Stops listening for navigation once the analysis controls are closed.</summary>
    public void Dispose()
    {
        directory.Changed -= OnDirectoryChanged;
        RequestCancel();
    }

    internal Func<bool>? PromptReady { get; set; }
    internal Func<string, string, Task>? SavePrompt { get; set; }

    /// <summary>Allows semantic analysis once the selected directory's instruction is available.</summary>
    private bool CanAnalyze() => CanStart() && PromptReady?.Invoke() != false;

    /// <summary>Checks that the current selection can start a new run.</summary>
    private bool CanStart() => CanStartCatalogOperation?.Invoke() != false && !IsRunning && !directory.IsLoading && directory.Current is { Files.Count: > 0 };

    /// <summary>Uses the shared execution lifetime, notifications and cancellation for offline restoration.</summary>
    public Task RestoreAsync(string folder, string[] paths, ImageCatalog.Formats.Metadata.RestoreMode mode,
        bool simulate, Action<string> diagnostics)
    {
        if (IsRunning || CanStartCatalogOperation?.Invoke() == false || directory.Current?.Path != folder || paths.Length == 0)
            throw new InvalidOperationException("Sélection indisponible ou traitement en cours.");
        return running = RunAsync(new(folder, paths, "", preferences() with { DryRun = simulate }, false,
            ResolveOnly: true, Report: new(), Restoration: mode), diagnostics);
    }

    /// <summary>Runs a user-confirmed operation scoped to one current catalog result.</summary>
    internal Task RunPhotoAsync(string path, bool consolidate)
    {
        if (!CanAnalyze() || directory.Current is not { } current || !current.Files.Contains(path, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Photo indisponible ou dossier en cours de chargement.");
        return running = RunAsync(new(current.Path, new[] { path }, instruction(), preferences(), !consolidate,
            false, false, ConsolidateOnly: consolidate));
    }

    /// <summary>Captures settings, instruction and images before starting an asynchronous run.</summary>
    private Task Start(bool force, bool facesOnly = false, bool resolve = false, bool consolidate = false)
    {
        var current = directory.Current!;
        var request = new AnalysisRequest(current.Path, Array.AsReadOnly(current.Files.ToArray()), instruction(), preferences(), force, facesOnly, resolve, ConsolidateOnly: consolidate);
        return running = RunAsync(request);
    }

    /// <summary>Executes the run and reports completion, cancellation or structured exception details.</summary>
    private async Task RunAsync(AnalysisRequest request, Action<string>? diagnostics = null)
    {
        using var source = new CancellationTokenSource();
        request = Begin(request, source);
        var stages = TrackProgress(source);
        var checkpoints = TrackCheckpoint(source);
        var faces = new FacePublication(faceCache, BeginDetection(request), () => !source.IsCancellationRequested && ReferenceEquals(active, source));
        try
        {
            var display = new DisplayProgress(stages, TrackCompanions(request));
            if (!request.ResolveOnly && !request.FacesOnly && SavePrompt != null)
                await SavePrompt(request.Directory, request.Instruction);
            source.Token.ThrowIfCancellationRequested();
            await runner.RunWithFacesAsync(request, display, checkpoints.Report,
                message => { Trace.WriteLine(message); diagnostics?.Invoke(message); }, faces.Receive, source.Token);
            State = ExecutionState.Finalizing;
            Notify(nameof(State));
            source.Token.ThrowIfCancellationRequested();
            if (request.FacesOnly && display.FaceSummary is { } summary)
                await FinishDetectionAsync(request, summary, display.FaceWritten, faces, source.Token);
            else await FinishAnalysisAsync(request, display.Outcome, faces, source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            State = ExecutionState.Cancelled;
            Message = request.FacesOnly ? "Détection annulée." : "Analyse annulée. Les points de reprise sont conservés.";
        }
        catch (Exception ex) { Fail(request, ex); }
        finally
        {
            active = null;
            cancelling = false;
            NotifyRun();
        }
    }

    /// <summary>Resets the presentation and attaches the history and report of the new run.</summary>
    private AnalysisRequest Begin(AnalysisRequest request, CancellationTokenSource source)
    {
        active = source;
        State = ExecutionState.Running;
        Simulation = request.Preferences.DryRun;
        History = new() { CaptureError = (ex, phase, subject) => FailureDetails.Capture(ex, "Ollama", subject, phase) };
        cancelling = false;
        Progress = null;
        Error = null;
        Failure = null;
        StatePath = null;
        RunDirectory = request.Directory;
        Message = request.ConsolidateOnly ? "Préparation de la consolidation…" :
            request.FacesOnly ? "Préparation de la détection des visages…" :
            request.Force ? "Préparation de la réanalyse…" : "Préparation de l’analyse…";
        NotifyRun();
        return request with { History = History, Report = request.FacesOnly ? null : new ReferenceReport { OnResult = History.RecordResult } };
    }

    /// <summary>Displays the stages of the current run until it starts finalizing.</summary>
    private IProgress<AnalysisProgress> TrackProgress(CancellationTokenSource source) => new Progress<AnalysisProgress>(update =>
    {
        if (!ReferenceEquals(active, source) || State != ExecutionState.Running) return;
        if (update.Phase == AnalysisPhase.Complete)
        {
            State = ExecutionState.Finalizing;
            Notify(nameof(State));
            return;
        }
        Progress = update;
        Notify(nameof(Progress));
    });

    /// <summary>Displays the checkpoint path of the current run.</summary>
    private IProgress<string> TrackCheckpoint(CancellationTokenSource source) => new Progress<string>(path =>
    {
        if (!ReferenceEquals(active, source)) return;
        StatePath = path;
        Notify(nameof(StatePath));
    });

    /// <summary>Forwards published companions, including late notifications of the same session.</summary>
    private IProgress<string>? TrackCompanions(AnalysisRequest request) => request.Preferences.DryRun ? null :
        new Progress<string>(path => { if (ReferenceEquals(History, request.History)) CompanionWritten?.Invoke(path); });

    /// <summary>Reserves a cache generation when the run may detect faces.</summary>
    private long? BeginDetection(AnalysisRequest request) =>
        request.FacesOnly || !request.ResolveOnly && !request.ConsolidateOnly && request.Preferences.DetectFaces
            ? faceCache?.Begin(request.Directory, request.Preferences.ActiveCatalogPath is not null) : null;

    /// <summary>Publishes a standalone detection and separates its two kinds of failure.</summary>
    private async Task FinishDetectionAsync(AnalysisRequest request, AnalysisProgress summary, bool companionsChanged,
        FacePublication faces, CancellationToken token)
    {
        faces.PublishFinal();
        bool incomplete = companionsChanged && !request.Preferences.DryRun && !await RefreshMetadataAsync(request.Directory, token);
        token.ThrowIfCancellationRequested();
        State = incomplete || summary.FaceErrors + summary.FaceSaveErrors > 0 ? ExecutionState.Warning : ExecutionState.Success;
        Progress = summary;
        Error = summary.FirstFaceError ?? summary.FirstFaceSaveError;
        Message = $"Détection terminée · {summary.Completed - summary.FaceErrors}/{summary.ImageCount} photos · {summary.Faces} visages · {summary.FaceErrors} échecs de détection · {summary.FaceSaveErrors} échecs de sauvegarde";
    }

    /// <summary>Refreshes the displayed directory, then publishes the terminal status of an analysis.</summary>
    private async Task FinishAnalysisAsync(AnalysisRequest request, RunCompletion? outcome, FacePublication faces, CancellationToken token)
    {
        bool refreshed = true;
        if (!request.Preferences.DryRun && !request.FacesOnly)
        {
            await directory.RefreshAfterAnalysisAsync(request.Directory, token);
            refreshed = await RefreshMetadataAsync(request.Directory, token);
        }
        token.ThrowIfCancellationRequested();
        faces.PublishFinal();
        bool warning = !refreshed || outcome?.CleanupWarning != null || request.Report is { Errors: > 0 } or { IndexPending: true } ||
            directory.SelectionIssue?.Path == request.Directory;
        State = warning ? ExecutionState.Warning : ExecutionState.Success;
        Progress = new(AnalysisPhase.Complete, request.Files.Count, request.Files.Count, request.Files.Count, null, 100);
        Message = refreshed ? outcome?.CleanupWarning ?? Summarize(request, outcome) :
            "Traitement terminé, actualisation des métadonnées incomplète.";
    }

    /// <summary>Waits for the metadata of the directory while it is still displayed.</summary>
    private async Task<bool> RefreshMetadataAsync(string path, CancellationToken token) =>
        directory.Current?.Path != path || AwaitMetadata == null || await AwaitMetadata().WaitAsync(token);

    /// <summary>Describes a successful run with its counters when it has a report.</summary>
    private static string Summarize(AnalysisRequest request, RunCompletion? outcome)
    {
        bool simulation = request.Preferences.DryRun;
        if (request.Report is { } report) return (simulation ? "Simulation · " : "Terminé · ") + report;
        if (simulation) return "Simulation terminée. État de reprise conservé.";
        return outcome?.StateDeleted == true ? "Analyse terminée. État de reprise supprimé." : "Analyse terminée";
    }

    /// <summary>Publishes an unexpected failure while keeping partial results visible.</summary>
    private void Fail(AnalysisRequest request, Exception error)
    {
        State = request.Report is { } report && (report.Partial || report.Errors > 0 && report.Errors < request.Files.Count)
            ? ExecutionState.Warning : ExecutionState.Failed;
        Trace.TraceError(error.ToString());
        if (error is CatalogConnectionException unavailable) CatalogUnavailable?.Invoke(unavailable);
        string operation = request.FacesOnly ? "Détection des visages" :
            request.Restoration != null ? "Reconstitution XMP" :
            request.ResolveOnly ? "Résolution des références" : "Analyse photographique";
        Failure = FailureHistory.Shared.Report(error, operation, Progress?.File ?? request.Directory, Progress?.Phase.ToString());
        Error = Describe(error, Failure.Summary);
        Message = request.FacesOnly ? "Échec de la détection." :
            StatePath is not null ? "Échec de l’analyse. État de reprise conservé." : "Échec de l’analyse";
    }

    /// <summary>Publishes detections immediately on the display context, then again once the run is validated.</summary>
    private sealed class FacePublication
    {
        private readonly FaceDetectionCache? cache;
        private readonly long? ticket;
        private readonly IProgress<IReadOnlyList<FaceDetectionOutcome>>? display;
        private IReadOnlyList<FaceDetectionOutcome>? results;

        /// <summary>Captures the display context, when there is one, on the calling thread.</summary>
        public FacePublication(FaceDetectionCache? cache, long? ticket, Func<bool> isCurrent)
        {
            this.cache = cache;
            this.ticket = ticket;
            if (SynchronizationContext.Current is not null)
                display = new Progress<IReadOnlyList<FaceDetectionOutcome>>(batch => { if (isCurrent()) Publish(batch); });
        }

        /// <summary>Receives a complete batch from the worker.</summary>
        public void Receive(IReadOnlyList<FaceDetectionOutcome> batch)
        {
            results = batch;
            display?.Report(batch);
        }

        /// <summary>Publishes the retained batch before the terminal state.</summary>
        public void PublishFinal()
        {
            if (results is { } batch) Publish(batch);
        }

        /// <summary>Publishes only within the generation reserved by this run.</summary>
        private void Publish(IReadOnlyList<FaceDetectionOutcome> batch)
        {
            if (ticket is { } generation) cache?.Publish(generation, batch);
        }
    }

    /// <summary>Limits dispatcher updates while retaining stage transitions and the latest terminal value.</summary>
    private sealed class DisplayProgress(IProgress<AnalysisProgress> target, IProgress<string>? written) : IProgress<AnalysisProgress>
    {
        private AnalysisPhase? phase;
        private long updatedAt;
        public bool FaceWritten { get; private set; }
        public AnalysisProgress? FaceSummary { get; private set; }
        public RunCompletion? Outcome { get; private set; }

        /// <summary>Forwards stage changes immediately and limits within-stage refreshes to ten per second.</summary>
        public void Report(AnalysisProgress update)
        {
            if (update is { Phase: AnalysisPhase.WriteFaceCache, File: { } faceFile, FileChanged: true })
            {
                FaceWritten = true;
                written?.Report(faceFile);
                return;
            }
            if (update.Phase == AnalysisPhase.Complete) FaceSummary = update;
            if (update.Outcome is { } outcome) Outcome = outcome;
            if (update is { Phase: AnalysisPhase.Write, File: { } path, FileChanged: true } && update.Completed > 0)
                written?.Report(path);
            long now = Stopwatch.GetTimestamp();
            if (phase == update.Phase && Stopwatch.GetElapsedTime(updatedAt, now) < TimeSpan.FromMilliseconds(100)) return;
            phase = update.Phase;
            updatedAt = now;
            target.Report(update);
        }
    }

    /// <summary>Translates exception categories while preserving actionable error details.</summary>
    private static string Describe(Exception error, string summary) => error switch
    {
        HttpRequestException => $"Communication avec Ollama impossible. {summary}",
        OperationCanceledException => "La requête Ollama a dépassé le délai configuré.",
        JsonException => $"JSON invalide dans l’état de reprise ou la réponse Ollama. {summary}",
        InvalidDataException => $"Données invalides. {summary}",
        UnauthorizedAccessException or IOException => $"Erreur d’accès aux fichiers. {summary}",
        _ => summary
    };

    /// <summary>Requests cancellation once while the pipeline is active.</summary>
    private void RequestCancel()
    {
        if (active is not { IsCancellationRequested: false } source) return;
        cancelling = true;
        Message = "Annulation en cours…";
        Notify(nameof(Message));
        Cancel.Refresh();
        source.Cancel();
    }

    /// <summary>Refreshes launch availability when navigation changes.</summary>
    private void OnDirectoryChanged(object? sender, EventArgs e) => RefreshCommands();

    /// <summary>Refreshes all analysis command states.</summary>
    internal void RefreshCommands()
    {
        Analyze.Refresh();
        Consolidate.Refresh();
        Reanalyze.Refresh();
        Resolve.Refresh();
        DetectFaces.Refresh();
        Cancel.Refresh();
    }

    /// <summary>Publishes the current run's presentation state.</summary>
    private void NotifyRun()
    {
        Notify(nameof(State));
        Notify(nameof(History));
        Notify(nameof(IsRunning));
        Notify(nameof(Progress));
        Notify(nameof(StatePath));
        Notify(nameof(RunDirectory));
        Notify(nameof(Message));
        Notify(nameof(Error));
        Notify(nameof(Failure));
        RefreshCommands();
    }
}
