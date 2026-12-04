using System.IO;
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
public sealed class CatalogWorkspaceViewModel : ViewModel, IDisposable
{
    private readonly CatalogSelection selection;
    private readonly DirectorySession directory;
    private readonly Func<CatalogPreferences> preferences;
    private CancellationTokenSource? active;
    private bool choosing;
    private TaskCompletionSource? indexingFinished;
    public bool IsIndexing => active is not null;
    public string? ActivePath { get; private set; }
    public string Status { get; private set; } = "";
    public string Caption => ActivePath is null ? "Catalogue" : "Catalogue · " + Path.GetFileName(ActivePath);
    public string Hint => ActivePath is null ? "Choisir ou créer un catalogue" : ActivePath;
    public bool UseInAnalysis { get; set; }
    public string? PermanentRoot { get; private set; }
    public string RootHint => PermanentRoot ?? "Racine résolue automatiquement";
    public bool Recursive { get; set; }
    public bool IndexFaces { get; set; }
    public Command Open { get; }
    public Command Create { get; }
    public Command Index { get; }
    public Command ChooseRoot { get; }
    public Command ResetRoot { get; }
    public Command Cancel { get; }

    /// <summary>Connects catalog commands to the current directory and validated path location.</summary>
    public CatalogWorkspaceViewModel(ICatalogLocation location, DirectorySession directory,
        Func<CatalogPreferences> preferences, IErrorPresenter? errors = null)
    {
        selection = new CatalogSelection(location);
        this.directory = directory;
        this.preferences = preferences;
        try { ActivePath = selection.GetConfiguredPath(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { Status = $"Catalogue indisponible : {ex.Message}"; }
        Open = new(() => ChooseAsync(create: false), () => active is null && !choosing, errors);
        Create = new(() => ChooseAsync(create: true), () => active is null && !choosing, errors);
        Index = new(IndexAsync, () => active is null && !choosing && directory.Current is not null, errors);
        Cancel = new(() => active?.Cancel(), () => active is { IsCancellationRequested: false });
        ChooseRoot = new(ChoosePermanentRoot, () => active is null, errors);
        ResetRoot = new(() => SetPermanentRoot(null), () => active is null && PermanentRoot is not null);
        directory.Changed += OnDirectoryChanged;
    }

    /// <summary>Selects a file and publishes its path only after catalog validation succeeds.</summary>
    private async Task ChooseAsync(bool create)
    {
        const string filter = "Catalogue SQLite (*.sqlite;*.sqlite3;*.db)|*.sqlite;*.sqlite3;*.db";
        FileDialog dialog = create
            ? new SaveFileDialog { Filter = filter, DefaultExt = ".sqlite", AddExtension = true }
            : new OpenFileDialog { Filter = filter, CheckFileExists = true };
        if (dialog.ShowDialog() != true) return;
        choosing = true;
        Refresh();
        try
        {
            var store = (await Task.Run(() => selection.Select(dialog.FileName, create)))!;
            ActivePath = store.Path;
            Notify(nameof(ActivePath));
            Notify(nameof(Caption));
            Notify(nameof(Hint));
            SetStatus("Catalogue ouvert");
        }
        finally
        {
            choosing = false;
            Refresh();
        }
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
    private async Task IndexAsync()
    {
        if (directory.Current is not { } current) return;
        if (ActivePath is null)
        {
            var choice = System.Windows.MessageBox.Show(
                "Créer un catalogue ? Choisissez Non pour ouvrir un catalogue existant.",
                "Catalogue", System.Windows.MessageBoxButton.YesNoCancel);
            if (choice == System.Windows.MessageBoxResult.Cancel) return;
            await ChooseAsync(create: choice == System.Windows.MessageBoxResult.Yes);
            if (ActivePath is null) return;
        }
        var path = ActivePath;
        var recurse = Recursive;
        var permanentRoot = PermanentRoot;
        var detect = IndexFaces;
        bool append = preferences().Naming == "append";
        using var request = new CancellationTokenSource();
        active = request;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        indexingFinished = completion;
        Refresh();
        var progress = new Progress<(int Done, int Total)>(value =>
        {
            if (ReferenceEquals(active, request)) SetStatus($"Catalogue · {value.Done}/{value.Total}");
        });
        try
        {
            SetStatus("Indexation du catalogue…");
            var result = await Task.Run(async () =>
            {
                var store = CatalogStore.Open(path);
                var files = recurse ? ImageSelection.Enumerate(current.Path, request.Token, recursive: true) : current.Files;
                using var model = new LazyCatalogDetector<YuNetFaceDetector>(() => new());
                var indexer = new CatalogIndexer(store, store.ResolveRoot(current.Path, create: true, permanentRoot)!, append,
                    detect ? YuNetFaceDetector.Identity() : null, detect ? model : null,
                    detect ? new FacePreviewExtractor() : null);
                return await indexer.RunAsync(files, request.Token, message => System.Diagnostics.Trace.TraceWarning(message),
                    (done, total) => ((IProgress<(int, int)>)progress).Report((done, total)));
            }, request.Token);
            SetStatus($"Catalogue · {result.Created} ajoutées, {result.Updated} actualisées, {result.Errors} erreurs");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            SetStatus("Indexation annulée");
        }
        catch
        {
            SetStatus("Catalogue indisponible ou indexation interrompue");
            throw;
        }
        finally
        {
            active = null;
            indexingFinished = null;
            completion.SetResult();
            Refresh();
        }
    }

    /// <summary>Updates the indexer's status text.</summary>
    private void SetStatus(string status)
    {
        Status = status;
        Notify(nameof(Status));
    }

    /// <summary>Updates command availability when the active directory changes.</summary>
    private void OnDirectoryChanged(object? sender, EventArgs args) => Refresh();

    /// <summary>Reevaluates commands after a selection or run transition.</summary>
    private void Refresh()
    {
        Open.Refresh();
        Create.Refresh();
        Index.Refresh();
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
        active?.Cancel();
    }
}
