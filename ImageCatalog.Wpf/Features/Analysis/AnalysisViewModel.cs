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

namespace ImageCatalog.Wpf.Features.Analysis;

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
        Analyze = new(() => Start(false), CanStart, errors);
        Reanalyze = new(() => Start(true), CanStart, errors);
        ForceReferences = new(() => Start(true, references: true), CanStart, errors);
        References = new(() => Start(false, references: true), CanStart, errors);
        Resolve = new(() => Start(false, references: true, resolve: true), CanStart, errors);
        DetectFaces = new(() => Start(false, facesOnly: true), CanStart, errors);
        Cancel = new(RequestCancel, () => active is not null && !cancelling, errors);
        directory.Changed += OnDirectoryChanged;
    }

    public Command Analyze { get; }
    public Command Reanalyze { get; }
    public Command ForceReferences { get; }
    public Command References { get; }
    public Command Resolve { get; }
    public Command DetectFaces { get; }
    public Command Cancel { get; }
    public bool IsRunning => active is not null;
    internal Func<bool>? CanStartCatalogOperation { get; set; }
    public event Action<string>? CompanionWritten;
    internal event Action<CatalogConnectionException>? CatalogUnavailable;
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

    /// <summary>Checks that the current selection can start a new run.</summary>
    private bool CanStart() => CanStartCatalogOperation?.Invoke() != false && !IsRunning && !directory.IsLoading && directory.Current is { Files.Count: > 0 };

    /// <summary>Uses the shared execution lifetime, notifications and cancellation for offline restoration.</summary>
    public Task RestoreAsync(string folder, string[] paths, ImageCatalog.Formats.Metadata.RestoreMode mode,
        bool simulate, Action<string> diagnostics)
    {
        if (IsRunning || CanStartCatalogOperation?.Invoke() == false || directory.Current?.Path != folder || paths.Length == 0)
            throw new InvalidOperationException("Sélection indisponible ou traitement en cours.");
        return running = RunAsync(new(folder, paths, "", preferences() with { DryRun = simulate }, false,
            References: true, ResolveOnly: true, Report: new(), Restoration: mode), diagnostics);
    }

    /// <summary>Captures settings, instruction and images before starting an asynchronous run.</summary>
    private Task Start(bool force, bool facesOnly = false, bool references = false, bool resolve = false)
    {
        var current = directory.Current!;
        var request = new AnalysisRequest(current.Path, Array.AsReadOnly(current.Files.ToArray()), instruction(), preferences(), force, facesOnly, references, resolve, references ? new ReferenceReport() : null);
        return running = RunAsync(request);
    }

    /// <summary>Executes the run and reports completion, cancellation or structured exception details.</summary>
    private async Task RunAsync(AnalysisRequest request, Action<string>? diagnostics = null)
    {
        using var source = new CancellationTokenSource();
        active = source;
        cancelling = false;
        Progress = null;
        Error = null;
        Failure = null;
        StatePath = null;
        RunDirectory = request.Directory;
        Message = request.FacesOnly ? "Préparation de la détection des visages…" : request.Force ? "Préparation de la réanalyse…" : "Préparation de l’analyse…";
        NotifyRun();
        var progress = new Progress<AnalysisProgress>(update =>
        {
            if (!ReferenceEquals(active, source)) return;
            Progress = update;
            Notify(nameof(Progress));
        });
        var checkpoints = new Progress<string>(path =>
        {
            if (!ReferenceEquals(active, source)) return;
            StatePath = path;
            Notify(nameof(StatePath));
        });
        long? faceTicket = !request.References && (request.FacesOnly || request.Preferences.DetectFaces) ? faceCache?.Begin(request.Directory, request.Preferences.ActiveCatalogPath is not null) : null;
        bool hasUiContext = SynchronizationContext.Current is not null;
        var faces = new Progress<IReadOnlyList<FaceDetectionOutcome>>(batch =>
        {
            if (!source.IsCancellationRequested && ReferenceEquals(active, source) && faceTicket is { } ticket)
                faceCache?.Publish(ticket, batch);
        });
        IReadOnlyList<FaceDetectionOutcome>? faceResults = null;
        try
        {
            IProgress<string>? written = request.Preferences.DryRun ? null :
                new Progress<string>(path => CompanionWritten?.Invoke(path));
            var displayProgress = new DisplayProgress(progress, written);
            await runner.RunWithFacesAsync(request, displayProgress, ((IProgress<string>)checkpoints).Report,
                message => { Trace.WriteLine(message); diagnostics?.Invoke(message); }, batch =>
                {
                    faceResults = batch;
                    if (hasUiContext) ((IProgress<IReadOnlyList<FaceDetectionOutcome>>)faces).Report(batch);
                }, source.Token);
            var outcome = displayProgress.Outcome;
            if (request.FacesOnly && displayProgress.FaceSummary is { } summary)
            {
                Progress = summary;
                Error = summary.FirstFaceError ?? summary.FirstFaceSaveError;
                Message = $"Détection terminée · {summary.Completed - summary.FaceErrors}/{summary.ImageCount} photos · {summary.Faces} visages · {summary.FaceErrors} échecs de détection · {summary.FaceSaveErrors} échecs de sauvegarde";
                return;
            }
            if (!request.Preferences.DryRun && !request.FacesOnly)
                await directory.RefreshAfterAnalysisAsync(request.Directory, source.Token);
            Progress = new(AnalysisPhase.Complete, request.Files.Count, request.Files.Count, request.Files.Count, null, 100);
            Message = outcome?.CleanupWarning ?? (request.References ? (request.Preferences.DryRun ? "Simulation · " : "Terminé · ") + (request.Report?.ToString() ?? "Résolution des noms") : null) ??
                (request.Preferences.DryRun ? "Simulation terminée. État de reprise conservé." :
                    outcome?.StateDeleted == true ? "Analyse terminée. État de reprise supprimé." : "Analyse terminée");
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            Message = request.FacesOnly ? "Détection annulée." : "Analyse annulée. Les points de reprise sont conservés.";
        }
        catch (Exception ex)
        {
            Trace.TraceError(ex.ToString());
            if (ex is CatalogConnectionException unavailable) CatalogUnavailable?.Invoke(unavailable);
            Failure = FailureHistory.Shared.Report(ex, request.FacesOnly ? "Détection des visages" :
                request.Restoration != null ? "Reconstitution XMP" : request.ResolveOnly ? "Résolution des références" :
                "Analyse photographique", Progress?.File ?? request.Directory, Progress?.Phase.ToString());
            Error = Describe(ex, Failure.Summary);
            Message = request.FacesOnly ? "Échec de la détection." : StatePath is not null
                ? "Échec de l’analyse. État de reprise conservé." : "Échec de l’analyse";
        }
        finally
        {
            if (!source.IsCancellationRequested && ReferenceEquals(active, source) &&
                faceTicket is { } ticket && faceResults is { } batch)
                faceCache?.Publish(ticket, batch);
            active = null;
            cancelling = false;
            NotifyRun();
        }
    }

    /// <summary>Limits dispatcher updates while retaining stage transitions and the latest terminal value.</summary>
    private sealed class DisplayProgress(IProgress<AnalysisProgress> target, IProgress<string>? written) : IProgress<AnalysisProgress>
    {
        private AnalysisPhase? phase;
        private long updatedAt;
        public AnalysisProgress? FaceSummary { get; private set; }
        public RunCompletion? Outcome { get; private set; }

        /// <summary>Forwards stage changes immediately and limits within-stage refreshes to ten per second.</summary>
        public void Report(AnalysisProgress update)
        {
            if (update is { Phase: AnalysisPhase.WriteFaceCache, File: { } faceFile, FileChanged: true })
            {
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
        Reanalyze.Refresh();
        ForceReferences.Refresh();
        References.Refresh();
        Resolve.Refresh();
        DetectFaces.Refresh();
        Cancel.Refresh();
    }

    /// <summary>Publishes the current run's presentation state.</summary>
    private void NotifyRun()
    {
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
