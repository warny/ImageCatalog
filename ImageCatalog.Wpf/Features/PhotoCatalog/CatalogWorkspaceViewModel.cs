using ImageCatalog.Core;
using ImageCatalog.Faces;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Infrastructure;
using Microsoft.Win32;

namespace ImageCatalog.Wpf.Features.PhotoCatalog;

/// <summary>Manages explicit catalog selection and one cancellable indexing operation.</summary>
public sealed partial class CatalogWorkspaceViewModel : ViewModel, IDisposable
{
    private readonly DirectorySession directory;
    private CancellationTokenSource? active;
    private TaskCompletionSource? indexingFinished;
    private string? indexStatus;
    private bool recursive;
    public CatalogConnectionViewModel Connection { get; }
    internal Func<bool>? IsAnalysisRunning { get; set; }
    public string? SelectedDirectory => directory.Current?.Path;
    public bool IsIndexing => Volatile.Read(ref active) is not null;
    internal bool IsPhotoEditing { get; set; }
    internal bool IsPeopleEditing { get; set; }
    public string Status => indexStatus ?? Connection.Status;
    public string? PermanentRoot { get; private set; }
    public string RootHint => PermanentRoot ?? "Racine résolue automatiquement";
    public bool Recursive
    {
        get => recursive;
        set
        {
            if (recursive == value) return;
            recursive = value;
            Notify();
        }
    }
    public Command Open { get; }
    public Command Create { get; }
    public Command Index { get; }
    public Command IndexPeople { get; }
    public Command ChooseRoot { get; }
    public Command ResetRoot { get; }
    public Command Cancel { get; }
    public Command CopyReport { get; }

    /// <summary>Connects catalog commands to the current directory and validated path location.</summary>
    public CatalogWorkspaceViewModel(ICatalogLocation location, DirectorySession directory,
        SettingsViewModel settings, IErrorPresenter? errors = null)
    {
        Connection = new(location, settings);
        this.directory = directory;
        Open = new(() => ChooseAsync(create: false), () => CanRun, errors);
        Create = new(() => ChooseAsync(create: true), () => CanRun, errors);
        Index = new(() => IndexAsync(), CanIndex, errors);
        IndexPeople = new(() => IndexAsync(forceFaces: true), CanIndex, errors);
        CopyReport = new(() => System.Windows.Clipboard.SetText(LastCampaignReport!),
            () => LastCampaignReport is not null, errors);
        Cancel = new(() => active?.Cancel(), () => active is { IsCancellationRequested: false });
        ChooseRoot = new(ChoosePermanentRoot, () => active is null, errors);
        ResetRoot = new(() => SetPermanentRoot(null), () => active is null && PermanentRoot is not null);
        Connection.PropertyChanged += OnConnectionChanged;
        directory.Changed += OnDirectoryChanged;
    }

    /// <summary>Shows the native picker and validates a selection without starting any processing.</summary>
    private Task ChooseAsync(bool create)
    {
        const string filter = "Catalogue ImageCatalog (*.imc)|*.imc";
        const string legacy = "|Anciens catalogues SQLite (*.sqlite;*.sqlite3;*.db)|*.sqlite;*.sqlite3;*.db";
        FileDialog dialog = create
            ? new SaveFileDialog { Filter = filter, DefaultExt = CatalogStore.FileExtension, AddExtension = true }
            : new OpenFileDialog { Filter = filter + legacy, CheckFileExists = true };
        return Connection.SelectAsync(dialog.ShowDialog() == true ? dialog.FileName : null, create);
    }

    /// <summary>Refreshes UI status and commands after catalog validation.</summary>
    private void OnConnectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(Connection.Status)) return;
        // Preserve the last failure on disconnection. Only a new connected workspace supersedes it.
        if (Connection.IsConnected && active is null &&
            Connection.FaceCatalog?.Store != reportStore)
        {
            LastCampaignReport = null;
            LastAnalysis = null;
            reportStore = null;
            CopyReport.Refresh();
            SetBlockers([]);
            Notify(nameof(LastCampaignReport));
        }
        indexStatus = null;
        Notify(nameof(Status));
        Refresh();
    }

    /// <summary>Lets the user choose a storage root independently of the current selection.</summary>
    private void ChoosePermanentRoot()
    {
        var dialog = new OpenFolderDialog { Title = "Racine permanente du catalogue",
            InitialDirectory = PermanentRoot ?? directory.Current?.Path ?? "" };
        if (dialog.ShowDialog() == true) SetPermanentRoot(dialog.FolderName);
    }

    /// <summary>Updates the explicit root for subsequent tasks in this session.</summary>
    private void SetPermanentRoot(string? path)
    {
        PermanentRoot = path;
        Notify(nameof(RootHint));
        ResetRoot.Refresh();
    }

    /// <summary>Captures the selected directory and indexes off the dispatcher.</summary>
    private async Task IndexAsync(bool forceFaces = false)
    {
        if (!CanRun || directory.Current is not { } current) return;
        if (!Connection.IsConnected)
        {
            var choice = System.Windows.MessageBox.Show(
                "Créer un catalogue ? Choisissez Non pour ouvrir un catalogue existant.",
                "Catalogue", System.Windows.MessageBoxButton.YesNoCancel);
            if (choice == System.Windows.MessageBoxResult.Cancel) return;
            await ChooseAsync(create: choice == System.Windows.MessageBoxResult.Yes);
        }
        if (Connection.FaceCatalog is not { Store: var store }) return;
        var recurse = Recursive;
        var permanentRoot = PermanentRoot;
        var detect = forceFaces || Connection.IndexFaces;
        bool append = Connection.Settings.Current.Naming == "append";
        string label = forceFaces ? "Indexation des personnes" : "Catalogue";
        var run = new CampaignRun(store, label, recurse ? "Dossier et sous-dossiers" : "Dossier courant", current.Path);
        await RunCatalogOperationAsync(store, async (token, progress) =>
        {
            var result = await Task.Run(async () =>
            {
                var files = recurse ? ImageSelection.Enumerate(current.Path, token, recursive: true) : current.Files;
                using var model = new LazyCatalogDetector<YuNetFaceDetector>(() => new());
                var indexer = new CatalogIndexer(store, store.ResolveRoot(current.Path, create: true, permanentRoot)!, append,
                    detect ? YuNetFaceDetector.Identity() : null, detect ? model : null,
                    detect ? new FacePreviewExtractor() : null);
                return await indexer.RunAsync(files, token, message => System.Diagnostics.Trace.TraceWarning(message),
                    (done, total) => progress.Report(new(label, done, total)));
            }, token);
            if (result.Errors > 0) run.Outcome = "Terminé avec erreurs";
            return $"{label} · {result.Created} ajoutées, {result.Updated} actualisées, {result.Errors} erreurs";
        }, run);
    }

    /// <summary>Checks whether the current directory can be indexed.</summary>
    private bool CanIndex() => CanRun && directory.Current is not null;
    private bool CanRun => active is null && !IsPhotoEditing && !IsPeopleEditing && !Connection.IsValidating && IsAnalysisRunning?.Invoke() != true;

    /// <summary>Updates the indexer's status text.</summary>
    private void SetStatus(string status)
    {
        indexStatus = status;
        Notify(nameof(Status));
    }

    /// <summary>Updates command availability when the active directory changes.</summary>
    private void OnDirectoryChanged(object? sender, EventArgs args) => Refresh();

    /// <summary>Reevaluates commands after a selection or run transition.</summary>
    internal void Refresh()
    {
        Notify(nameof(SelectedDirectory));
        Notify(nameof(IsIndexing));
        Notify(nameof(CanRunRecognition));
        Open.Refresh();
        Create.Refresh();
        Index.Refresh();
        IndexPeople.Refresh();
        Cancel.Refresh();
        ChooseRoot.Refresh();
        ResetRoot.Refresh();
    }

    /// <summary>Cancels indexing and allows the host to wait for the last committed photo.</summary>
    public Task StopAsync()
    {
        active?.Cancel();
        return indexingFinished?.Task ?? Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        directory.Changed -= OnDirectoryChanged;
        Connection.PropertyChanged -= OnConnectionChanged;
        active?.Cancel();
    }
}
