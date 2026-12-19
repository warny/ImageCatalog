using ImageCatalog.Wpf.Features.Analysis;
using System.Diagnostics;
using System.IO;
using ImageCatalog.Core;
using ImageCatalog.FaceRecognition.SFace;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.Settings;

namespace ImageCatalog.Wpf.Features.PhotoCatalog;

public sealed partial class CatalogWorkspaceViewModel
{
    internal Action<ExecutionState, string, int?, bool>? DisplayOperation { get; set; }
    public event Action<string>? CompanionWritten;
    public string? PrivateConflicts { get; private set; }
    public bool CanRunRecognition => CanRun && Connection.IsConnected;
    private IReadOnlyList<GroupingBlocker> blockers = [];
    public bool HasBlockers => blockers.Count != 0;
    public string BlockerDetails => string.Join(Environment.NewLine, blockers.Select(b =>
        $"{b.PersonId} · {b.Name ?? "Sans nom"} · {(b.Unknown ? "Inconnue" : "Visible")} · {b.Current} occurrences courantes non ignorées, " +
        $"{b.Usable} représentations exploitables, {b.References} références avant contrôle d’ancrage · {b.Reason}"));

    /// <summary>Exposes identity details separately from the shareable summary.</summary>
    private void SetBlockers(IReadOnlyList<GroupingBlocker> value)
    {
        blockers = value;
        Notify(nameof(HasBlockers));
        Notify(nameof(BlockerDetails));
    }

    internal PersonAnalysis? LastAnalysis { get; private set; }
    private CatalogStore? reportStore;
    public string? LastCampaignReport { get; private set; }

    /// <summary>Keeps the full report available independently of transient progress.</summary>
    private void ReportCampaign(CampaignRun run, string text, bool running = false)
    {
        if (Connection.FaceCatalog is { } current && current.Store != run.Store) return;
        reportStore = run.Store;
        LastAnalysis = running ? null : run.Analysis;
        SetBlockers(run.Grouping?.Blockers ?? []);
        LastCampaignReport = run.Describe(text, running);
        Notify(nameof(LastCampaignReport));
        CopyReport.Refresh();
        SetStatus(text.Split('\n')[0].TrimEnd());
    }

    public CampaignProgress? Progress { get; private set; }

    /// <summary>Captures the UI selection and preferences before giving work to the shared operation.</summary>
    internal Task RunRecognitionAsync(CatalogStore store, CatalogTreatment treatment, RecognitionScope scope,
        Func<IReadOnlyList<string>, string?> chooseProvider, bool human = true, bool solid = false,
        bool identifiers = false, bool simulate = true, IReadOnlySet<Guid>? selected = null, bool publicIds = false)
    {
        if (!CanRun) return Task.CompletedTask;
        string? path = scope == RecognitionScope.Catalog ? null : directory.Current?.Path;
        var run = new CampaignRun(store, treatment switch
        {
            CatalogTreatment.SyncPeople => "Synchronisation XMP des personnes",
            CatalogTreatment.Review => "Réexamen", CatalogTreatment.Consolidate => "Rapprochements",
            CatalogTreatment.Detect => "Détection", CatalogTreatment.Group => "Regroupement",
            CatalogTreatment.Represent => "Calcul des embeddings", _ => "Reconnaissance complète"
        }, scope switch
        {
            RecognitionScope.Catalog => "Catalogue entier",
            RecognitionScope.RecursiveFolder => "Dossier et sous-dossiers",
            _ => "Dossier courant"
        }, selected == null ? path : $"{path} · sélection de {selected.Count} photo(s)");
        run.Simulation = treatment == CatalogTreatment.SyncPeople && simulate;
        if (Connection.FaceCatalog?.Store != store || !CanRunRecognition)
        {
            if (Connection.FaceCatalog is null) ReportCampaign(run, run.End("Échec", "Catalogue indisponible."));
            return Task.CompletedTask;
        }
        if (scope != RecognitionScope.Catalog && path is null)
        {
            ReportCampaign(run, run.End("Interrompu", "Sélectionnez un dossier dans la fenêtre principale."));
            return Task.CompletedTask;
        }

        var written = new Progress<string>(image => CompanionWritten?.Invoke(image));
        PrivateConflicts = null;
        Notify(nameof(PrivateConflicts));
        var preferences = Connection.Settings.Current;
        var root = PermanentRoot;
        var files = path is null ? [] : directory.Current!.Files.ToArray();
        return RunCatalogOperationAsync(store, async (token, progress) =>
        {
            string identity = treatment == CatalogTreatment.SyncPeople ? "" : SFaceProvider.ModelDescriptor.Identity;
            if (treatment is CatalogTreatment.Group or CatalogTreatment.Review or CatalogTreatment.Consolidate || solid)
            {
                var providers = await Task.Run(store.GroupingProviderIdentities, token);
                if (providers.Count == 0) return run.End("Interrompu", "Aucun fournisseur de représentations inscrit dans ce catalogue.");
                identity = providers.Count == 1 ? providers[0] : chooseProvider(providers) ?? "";
                if (identity.Length == 0) return run.End("Annulé", "Choix du fournisseur annulé.");
            }
            if (treatment == CatalogTreatment.SyncPeople)
            {
                var export = new PeopleExport(human, solid ? preferences.Recognition.Policy(identity) : null,
                    identifiers, simulate, preferences.Naming == "append", PublicIds: publicIds);
                var result = await Task.Run(async () =>
                {
                    var location = path != null && root != null ? store.ResolveRoot(path, false, root) : null;
                    if (path != null && root != null && location == null) throw new IOException("Racine non indexée.");
                    var photos = store.CaptureRecognitionScope(path, scope == RecognitionScope.RecursiveFolder, location, token);
                    if (selected != null) photos = photos.Where(p => selected.Contains(p.PhotographId)).ToArray();
                    return await store.SyncPeopleAsync(photos, export, r => progress.Report(new(r.Summary, r.Done, r.Total)), written, token);
                }, token);
                PrivateConflicts = string.Join(Environment.NewLine, result.Details.Select(c =>
                    $"{c.Photo} · {c.Occurrence ?? "IPTC"} · souhaité {c.Requested} · précédent {c.Previous} · actuel {c.Actual}"));
                Notify(nameof(PrivateConflicts));
                if (result.Total == 0) return run.End("Périmètre vide", "Aucune photo indexée dans la sélection et le périmètre.");
                return run.End(result.Cancelled ? "Annulé" : result.ExitCode != 0 ? "Incomplet" : simulate ? "Simulation" : "Terminé",
                    string.Join(Environment.NewLine, result.Diagnostics.Prepend(result.Summary)));
            }
            if (treatment != CatalogTreatment.Detect) run.Provider = identity;
            return await Task.Run(async () =>
            {
                bool detect = treatment is CatalogTreatment.Detect or CatalogTreatment.Complete;
                bool represent = treatment is CatalogTreatment.Represent or CatalogTreatment.Complete;
                bool group = treatment is CatalogTreatment.Review or CatalogTreatment.Consolidate or CatalogTreatment.Group or CatalogTreatment.Complete;
                var policy = preferences.Recognition.Policy(identity);
                if (group) { run.Policy = policy; policy.Validate(); }

                var selectedRoot = path is not null && root is not null ? store.ResolveRoot(path, false, root) : null;
                if (root is not null && path is not null && selectedRoot is null && !detect)
                    return run.End("Périmètre vide", "La racine sélectionnée ne contient aucune photographie indexée.");
                IReadOnlyList<RecognitionScopePhoto> selection = root is not null && path is not null && selectedRoot is null
                    ? [] : store.CaptureRecognitionScope(path, scope == RecognitionScope.RecursiveFolder, selectedRoot, token);
                string[] discovery = detect && path is not null
                    ? scope == RecognitionScope.RecursiveFolder ? ImageSelection.Enumerate(path, token, recursive: true).ToArray() : files
                    : [];
                var provider = represent ? new SFaceProvider(preferences.Recognition.ModelPath) : null;
                return await CatalogRecognitionWorkflow.RunAsync(store, treatment, policy, selection, provider,
                    async () =>
                    {
                        var indexRoot = path is null ? null : store.ResolveRoot(path, true, root);
                        return await CatalogRecognitionWorkflow.IndexAsync(store, selection, discovery, indexRoot,
                            preferences.Naming == "append", progress, token, treatment == CatalogTreatment.Complete);
                    }, progress, token, run);
            }, token);
        }, run);
    }

    /// <summary>Runs a single cancellable catalog operation for every window and waits through resource disposal.</summary>
    internal async Task RunCatalogOperationAsync(CatalogStore store,
        Func<CancellationToken, IProgress<CampaignProgress>, Task<string>> operation, CampaignRun? run = null)
    {
        if (!CanRun || Connection.FaceCatalog?.Store != store) return;
        run ??= new(store, "Traitement du catalogue", "Catalogue");
        using var request = new CancellationTokenSource();
        Volatile.Write(ref active, request);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        indexingFinished = completion;
        Refresh();
        var terminal = ExecutionState.Failed;
        DisplayOperation?.Invoke(ExecutionState.Running, "Préparation du catalogue…", null, run.Simulation);
        var dispatcher = new Progress<CampaignProgress>(value =>
        {
            if (!ReferenceEquals(active, request) || request.IsCancellationRequested) return;
            Progress = value;
            Notify(nameof(Progress));
            SetStatus(value.Text);
            DisplayOperation?.Invoke(ExecutionState.Running, value.Text, (int)Math.Clamp(100L * value.Done / value.Maximum, 0, 100), run.Simulation);
        });
        try
        {
            Progress = new("Préparation du traitement…");
            Notify(nameof(Progress));
            ReportCampaign(run, Progress.Text, running: true);
            await Task.Run(() =>
            {
                try { _ = store.ListStorageRoots(limit: 1); }
                catch (Exception ex) when (CatalogConnectionViewModel.IsConnectionError(ex))
                { throw new CatalogConnectionException(store.Path, ex, store); }
            }, request.Token);
            string message = await operation(request.Token, new CampaignReporter(dispatcher));
            ReportCampaign(run, message);
            terminal = run.Outcome switch
            {
                "Annulé" => ExecutionState.Cancelled,
                null or "Terminé" or "Simulation" => ExecutionState.Success,
                { } failure when failure.StartsWith("Échec", StringComparison.Ordinal) => ExecutionState.Failed,
                _ => ExecutionState.Warning
            };
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            terminal = ExecutionState.Cancelled;
            ReportCampaign(run, run.End("Annulé", "Traitement annulé · les écritures déjà validées sont conservées."));
        }
        catch (CatalogConnectionException error)
        {
            ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(error, "Connexion au catalogue", store.Path);
            Connection.ReportUnavailable(error);
            ReportCampaign(run, run.End("Échec de connexion", error.Message));
        }
        catch (Microsoft.Data.Sqlite.SqliteException sqlite)
        {
            ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(sqlite, "Traitement SQLite", store.Path, Progress?.Text);
            string diagnostic = $"Erreur SQLite {sqlite.SqliteExtendedErrorCode} · {sqlite.Message}";
            try { await Task.Run(() => CatalogConnectionViewModel.OpenForOperation(store.Path, migrate: false)); }
            catch (CatalogConnectionException error)
            {
                ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(error, "Réouverture SQLite", store.Path);
                Connection.ReportUnavailable(new(store.Path, error, store));
                ReportCampaign(run, run.End("Échec de réouverture", diagnostic + Environment.NewLine + error.Message));
                return;
            }
            ReportCampaign(run, run.End("Échec SQLite", diagnostic));
            throw;
        }
        catch (Exception error)
        {
            ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(error, "Traitement du catalogue", store.Path, Progress?.Text);
            ReportCampaign(run, run.End("Échec", $"{error.GetType().Name} · {error.Message}"));
            throw;
        }
        finally
        {
            Progress = null;
            Notify(nameof(Progress));
            Volatile.Write(ref active, null);
            indexingFinished = null;
            completion.SetResult();
            Refresh();
            DisplayOperation?.Invoke(terminal, Status, null, run.Simulation);
        }
    }

    /// <summary>Limits queued dispatcher work while publishing stage changes immediately.</summary>
    private sealed class CampaignReporter(IProgress<CampaignProgress> dispatcher) : IProgress<CampaignProgress>
    {
        private long last;
        private string? phase;

        /// <inheritdoc />
        public void Report(CampaignProgress value)
        {
            var text = value.Text.AsSpan();
            int separator = text.IndexOf('·');
            var section = separator < 0 ? text : text[..separator];
            long now = Stopwatch.GetTimestamp();
            bool samePhase = section.Equals(phase.AsSpan(), StringComparison.Ordinal);
            if (samePhase && Stopwatch.GetElapsedTime(last, now).TotalMilliseconds < 100) return;
            last = now;
            if (!samePhase) phase = section.ToString();
            dispatcher.Report(value);
        }
    }
}
