using ImageCatalog.FaceRecognition;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Features.Settings;

namespace ImageCatalog.Wpf.Tests;

internal static partial class Program
{
    /// <summary>Exercises the shared workflow, preferences and provider lifetime without a graphical runtime.</summary>
    private static async Task CheckRecognitionWorkflowAsync(string root)
    {
        string path = Path.Combine(root, "workflow-preferences.json");
        await File.WriteAllTextAsync(path, "{}");
        var preferences = new PreferencesStore(path);
        var legacy = await preferences.LoadAsync();
        Assert(legacy.Recognition is { ModelPath: null, AdmissionThreshold: .35 }, "Legacy preferences acquire shared recognition defaults.");
        var editor = new SettingsEditor(legacy, preferences) { AdmissionThreshold = "0,36", Model = "ollama-fixture" };
        editor.SelectSFaceModel(Path.Combine(root, "not-installed.onnx"));
        await editor.Save.ExecuteAsync();
        var saved = await preferences.LoadAsync();
        var followup = new SettingsEditor(saved, preferences) { Model = "other-ollama" };
        await followup.Save.ExecuteAsync();
        Assert(saved.Recognition.AdmissionThreshold == .36 && (await preferences.LoadAsync()).Recognition == saved.Recognition,
            "French decimals persist as numbers and Ollama edits preserve SFace preferences.");
        followup.AdmissionThreshold = "NaN";
        await followup.Save.ExecuteAsync();
        Assert(followup.Error is not null && (await preferences.LoadAsync()).Recognition == saved.Recognition,
            "Invalid thresholds leave saved preferences intact.");

        var unwritable = new SettingsEditor(saved, new PreferencesStore(root));
        await unwritable.Save.ExecuteAsync();
        Assert(unwritable.SavedPreferences is null && unwritable.Error is not null &&
            (await preferences.LoadAsync()).Recognition == saved.Recognition,
            "An inaccessible destination leaves the editor open with its unsaved draft.");

        await CheckPopulatedWorkflowAsync(root);
        var catalog = CatalogStore.Create(Path.Combine(root, "workflow.imc"));
        var provider = new WorkflowProvider(ProviderStatus.Ready);
        var policy = new PersonGroupingPolicy(provider.Descriptor.Identity);
        var progress = new WorkflowProgress();
        int indexed = 0;
        Task<(CatalogIndexResult, IReadOnlyList<Guid>)> Index()
        {
            indexed++;
            return Task.FromResult<(CatalogIndexResult, IReadOnlyList<Guid>)>((new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0), []));
        }
        await CatalogRecognitionWorkflow.RunAsync(catalog, CatalogTreatment.Complete, policy, [], provider, Index, progress, default);
        var sequence = progress.Values.Select(value => value.Text).ToArray();
        Assert(indexed == 1 && provider.Disposed &&
            Array.FindIndex(sequence, text => text.StartsWith("Étape 1/3")) < Array.FindIndex(sequence, text => text.StartsWith("Étape 2/3")) &&
            Array.FindIndex(sequence, text => text.StartsWith("Étape 2/3")) < Array.FindIndex(sequence, text => text.StartsWith("Étape 3/3")),
            "The complete workflow runs the three engines in order and releases its provider.");
        var attempt = new CampaignRun(catalog, "Campagne", "Dossier courant", "dossier initial");
        Assert(attempt.Describe("Départ", true).Contains("En cours") &&
            attempt.Describe("Fin").Contains("sans écriture"), "A running attempt and a no-op are distinct.");
        var failure = new WorkflowProvider(ProviderStatus.Missing);
        string error = await CatalogRecognitionWorkflow.RunAsync(catalog, CatalogTreatment.Complete, policy, [], failure, Index, progress, default, attempt);
        string report = attempt.Describe(error);
        Assert(report.Contains("Échec du fournisseur") && report.Contains("dossier initial") &&
            report.Contains(catalog.CatalogId.ToString()) && report.Contains("durée"), "Failure retains the original context.");
        catalog.CreatePerson();
        Assert(attempt.Writes == 1 && attempt.Describe(attempt.End("Annulé", "Arrêt")).Contains("Annulé"),
            "Cancellation can report a partial commit.");
        Assert(indexed == 1 && failure.Disposed && error.Contains("introuvable"), "A missing model is reported before indexing.");
        string offline = await CatalogRecognitionWorkflow.RunAsync(catalog, CatalogTreatment.Group, policy, [], null, Index, progress, default);
        Assert(offline.Contains("Périmètre vide") && offline.Contains("0 transactions") && indexed == 1, "Grouping reuses a stored provider offline.");

        var failedIndex = new WorkflowProvider(ProviderStatus.Ready);
        var indexFailureProgress = new WorkflowProgress();
        string failed = await CatalogRecognitionWorkflow.RunAsync(catalog, CatalogTreatment.Complete, policy, [], failedIndex,
            () => Task.FromResult<(CatalogIndexResult, IReadOnlyList<Guid>)>((new(0, 0, 0, 1, 0, 0, 0, 0, 0, 0), [])),
            indexFailureProgress, default);
        Assert(failedIndex.Disposed && failed.Contains("interrompu") &&
            indexFailureProgress.Values.All(value => !value.Text.StartsWith("Étape 2/3")),
            "An index failure before any usable result stops the complete workflow.");

        var failedRecognition = new WorkflowProvider(ProviderStatus.Ready, ProviderStatus.NativeUnavailable);
        var failedRecognitionProgress = new WorkflowProgress();
        var stopped = await CatalogRecognitionWorkflow.RunAsync(catalog, CatalogTreatment.Complete, policy, [],
            failedRecognition, Index, failedRecognitionProgress, default);
        Assert(failedRecognition.Disposed && stopped.Contains("runtime natif") &&
            failedRecognitionProgress.Values.All(value => !value.Text.StartsWith("Étape 3/3")),
            "A provider failure in recognition prevents grouping and disposes resources.");

        for (int stage = 1; stage <= 3; stage++)
        {
            using var cancel = new CancellationTokenSource();
            var cancelled = new WorkflowProvider(ProviderStatus.Ready);
            var cancellingProgress = new WorkflowProgress(value =>
            {
                if (value.Text.StartsWith($"Étape {stage}/3")) cancel.Cancel();
            });
            try
            {
                await CatalogRecognitionWorkflow.RunAsync(catalog, CatalogTreatment.Complete, policy, [], cancelled,
                    Index, cancellingProgress, cancel.Token);
                Assert(false, "Cancellation should stop the workflow.");
            }
            catch (OperationCanceledException)
            {
                Assert(cancelled.Disposed && cancellingProgress.Values.All(value => !value.Text.StartsWith($"Étape {stage + 1}/3")),
                    "Each cancellation boundary blocks subsequent phases and disposes resources before returning.");
            }
        }
    }

    /// <summary>Exercises the WPF campaign contract with real stored detections and reusable embeddings in three scopes.</summary>
    private static async Task CheckPopulatedWorkflowAsync(string root)
    {
        CatalogTreatment[] treatments = [CatalogTreatment.Group, CatalogTreatment.Complete];
        foreach (var treatment in treatments)
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, treatment.ToString())).FullName;
            string child = Directory.CreateDirectory(Path.Combine(folder, "child")).FullName;
            string other = Directory.CreateDirectory(Path.Combine(root, treatment + "-other")).FullName;
            var store = CatalogStore.Create(Path.Combine(root, treatment + ".imc"));
            var descriptor = new WorkflowProvider(ProviderStatus.Ready).Descriptor;
            var provider = store.RegisterRecognitionProvider(descriptor).RecognitionProviderId;
            string[] directories = [folder, child, other];
            foreach (var directory in directories)
            {
                string path = Path.Combine(directory, "fixture.png");
                using (var picture = new ImageMagick.MagickImage(ImageMagick.MagickColors.White, 200, 100)) picture.Write(path);
                await new CatalogIndexer(store, store.GetOrAddRoot(directory == child ? folder : directory)).RunAsync([path], default);
                var id = store.FindPhotographId(path)!.Value;
                store.ImportDetection(id, Detection(path, ImageCatalog.Core.SourceStamp.Read(path)));
                var snapshot = store.ReadRecognitionPhoto(provider, id);
                store.PublishRecognitionPhoto(snapshot, [new(snapshot.Faces.Single().Observation.FaceOccurrenceId, [1, 0])]);
            }
            int expected = 0;
            foreach (var scope in Enum.GetValues<RecognitionScope>())
            {
                var photos = store.CaptureRecognitionScope(scope == RecognitionScope.Catalog ? null : folder,
                    scope == RecognitionScope.RecursiveFolder);
                int notifications = 0;
                void Observe(ImageCatalog.Core.CatalogPeopleChange change) => notifications++;
                store.PeopleChanged += Observe;
                var text = await CatalogRecognitionWorkflow.RunAsync(store, treatment, new(descriptor.Identity), photos,
                    treatment == CatalogTreatment.Complete ? new WorkflowProvider(ProviderStatus.Ready) : null,
                    () => Task.FromResult<(CatalogIndexResult, IReadOnlyList<Guid>)>((new(0, 0, photos.Count, 0, 0, 0, 0, 0, 0, 0), [])),
                    new WorkflowProgress(), default);
                foreach (var action in (CatalogTreatment[])[CatalogTreatment.Review, CatalogTreatment.Consolidate])
                {
                    var run = new CampaignRun(store, action.ToString(), scope.ToString());
                    var report = await CatalogRecognitionWorkflow.RunAsync(store, action, new(descriptor.Identity), photos,
                        null, () => throw new InvalidOperationException(), new WorkflowProgress(), default, run);
                    if (action == CatalogTreatment.Review)
                        Assert(report.Contains("invalidations propagées") && report.Contains("hors périmètre") &&
                            report.Contains("promotions abandonnées"), "The review report separates direct and propagated effects.");
                    Assert(run.Analysis is { Interrupted: false } && report.Contains("suggestions") && run.Writes == 0,
                        $"Offline {action} uses stored representations for {scope}.");
                }
                store.PeopleChanged -= Observe;
                expected++;
                Assert(photos.Count == expected && store.ListPeople().Single().OccurrenceCount == expected && notifications == 1 &&
                    text.Contains($"{expected} occurrences courantes") && text.Contains($"{expected} représentations exploitables") &&
                    text.Contains("1 transactions"), $"Campaign {treatment} updates the directory for {scope}.");
            }
        }
    }

    /// <summary>Minimal provider for workflow tests without a model file.</summary>
    private sealed class WorkflowProvider(ProviderStatus status, ProviderStatus? afterPreflight = null) : IFaceRepresentationProvider
    {
        public ProviderDescriptor Descriptor { get; } = new("workflow", "1", "fixture", new string('c', 64), 100, 1, 2);
        public ProviderStatus Status { get; private set; } = status;
        private bool initialized;
        internal bool Disposed { get; private set; }

        /// <inheritdoc />
        public Task<ProviderStatus> InitializeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (initialized && afterPreflight is { } next) Status = next;
            initialized = true;
            return Task.FromResult(Status);
        }
        /// <inheritdoc />
        public Task<OperationResult<IReadOnlyList<float>>> RepresentAsync(float[] rgb, CancellationToken token = default) =>
            throw new InvalidOperationException("The empty catalog fixture has no inference targets.");

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Collects synchronous progress before any dispatcher callbacks.</summary>
    private sealed class WorkflowProgress(Action<CampaignProgress>? onReport = null) : IProgress<CampaignProgress>
    {
        internal List<CampaignProgress> Values { get; } = [];

        /// <inheritdoc />
        public void Report(CampaignProgress value)
        {
            Values.Add(value);
            onReport?.Invoke(value);
        }
    }
}
