using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Features.People;
using ImageCatalog.Core;
using ImageCatalog.Faces;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using System.ComponentModel;
using System.IO;
using System.Windows;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Autocomplete;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Interop;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Discovery;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.ImageMetadata;
using System.Windows.Threading;
using ImageCatalog.Wpf.Features.PromptEditor;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Features.StatusBar;
using ImageCatalog.Wpf.Features.Toolbar;
using ImageCatalog.Wpf.Shell;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf;

/// <summary>Composes the catalog application and manages its window lifetime.</summary>
public partial class App : Application
{
    /// <summary>Creates the independent feature modules and initializes the user preferences.</summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        UiTasks.Start(RunAsync, new WindowErrors(shutdownOnFailure: true));
    }

    /// <summary>Runs the application for the lifetime of the main window.</summary>
    private async Task RunAsync()
    {
        var errors = new WindowErrors();
        var thumbnails = await Task.Run(() => ThumbnailProvidersConfiguration.Current);
        var browser = new DirectoryBrowser(thumbnails);
        using var directory = new DirectorySession(browser);
        var network = new NetworkLocations(new WindowsNetworkShares());
        var autocomplete = new DirectoryAutocompleteViewModel(new DirectorySuggestionProvider(browser, network), errors: errors);
        using var path = new DirectoryPathViewModel(directory, new WindowsFolderPicker(), autocomplete, network, errors);
        var discovery = new NetworkDiscoverySession(network, new ShellNetworkDiscovery(), new WNetDiscovery());
        using var tree = new DirectoryTreeViewModel(browser, directory, errors, network, discovery);
        var prompt = new PromptEditorViewModel();
        var dataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ImageCatalog");
        var settings = new SettingsViewModel(new PreferencesStore(Path.Combine(dataPath, "preferences.json")), new WindowsSettingsDialog(), errors);
        var mode = new ImageViewModeViewModel(Path.Combine(dataPath, "gallery-view.txt"), errors);
        var faces = new FaceDetectionCache();
        using var metadata = new MetadataDirectory(new ImageMetadataService(), () => settings.Current.Naming == "append",
            new DispatcherSynchronizationContext(Dispatcher), errors, originalChanges: faces.InvalidateSources, companionChanges: faces.CompanionsChanged);
        var faceRestore = new FaceDetectionRestoreService(YuNetFaceDetector.Identity());
        using var gallery = new ImageGalleryViewModel(directory, new GalleryZoom(), new ThumbnailLoader(thumbnails),
            errors, metadata, mode, faces, faceRestore, () => settings.Current.Naming == "append");
        var naming = settings.Current.Naming;
        settings.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(SettingsViewModel.Current)) return;
            faces.SetVisible(settings.Current.ShowFaceRegions);
            if (naming == settings.Current.Naming) return;
            naming = settings.Current.Naming;
            metadata.PreferencesChanged();
        };
        using var catalog = new CatalogWorkspaceViewModel(new RegistryCatalogLocation(), directory, settings, errors);
        FaceCatalogContext? subscribedCatalog = null;
        Action<string?>? catalogChanged = null;
        catalog.Connection.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(CatalogConnectionViewModel.FaceCatalog)) return;
            if (subscribedCatalog is not null) subscribedCatalog.Store.FaceRegionsChanged -= catalogChanged;
            subscribedCatalog = catalog.Connection.FaceCatalog;
            faces.SetCatalog(subscribedCatalog);
            if (subscribedCatalog is not { } context) return;
            catalogChanged = photo => Dispatcher.InvokeAsync(() =>
            {
                if (faces.Catalog == context) faces.InvalidateCatalogPath(photo);
            });
            context.Store.FaceRegionsChanged += catalogChanged;
        };
        using var analysis = new AnalysisViewModel(directory, () => catalog.Connection.CapturePreferences(catalog.PermanentRoot),
            () => prompt.Instruction, new AnalysisRunner(), errors, faces);
        directory.Changed += (_, _) =>
        {
            if (!directory.IsLoading)
                UiTasks.Start(() => prompt.SelectAsync(directory.Virtual == null ? directory.Current?.Path : null), errors);
        };
        analysis.PromptReady = () => prompt.CanEdit;
        analysis.SavePrompt = prompt.SaveAsync;
        prompt.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(prompt.CanEdit)) analysis.RefreshCommands();
        };
        analysis.AwaitMetadata = metadata.WaitForCurrentAsync;
        catalog.DisplayOperation = analysis.UpdateCatalog;
        catalog.IsAnalysisRunning = () => analysis.IsRunning;
        analysis.CanStartCatalogOperation = () => !catalog.IsIndexing && !catalog.IsPeopleEditing;
        analysis.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AnalysisViewModel.IsRunning)) catalog.Refresh();
        };
        catalog.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(CatalogWorkspaceViewModel.IsIndexing)) analysis.RefreshCommands();
        };
        analysis.CatalogUnavailable += catalog.Connection.ReportUnavailable;
        catalog.CompanionWritten += metadata.CompanionWritten;
        analysis.CompanionWritten += metadata.CompanionWritten;
        PeopleWindow? people = null;
        Features.Search.SearchWindow? search = null;
        bool openingEditor = false;
        var openPeople = new Command(() => OpenPeople(null), () => catalog.Connection.IsConnected, errors);
        gallery.EditMetadata = photo => UiTasks.Start(async () =>
        {
            if (catalog.Connection.FaceCatalog is not { } context)
                throw new InvalidOperationException("Ouvrez un catalogue pour modifier cette photo.");
            if (analysis.IsRunning || catalog.IsIndexing || catalog.IsPeopleEditing || openingEditor)
                throw new InvalidOperationException("Attendez la fin de l’opération en cours.");
            openingEditor = true;
            try
            {
                while (true)
                {
                    var session = await context.Store.OpenEditorAsync(photo, settings.Current.Naming == "append");
                    if (context != catalog.Connection.FaceCatalog) throw new InvalidOperationException("Catalogue changé.");
                    var editor = new Features.PhotoEditor.PhotoEditorWindow(session) { Owner = MainWindow };
                    editor.ShowDialog();
                    if (editor.ReloadRequested) continue;
                    if (!session.Published) return;
                    break;
                }
            }
            finally { openingEditor = false; }
            search?.InvalidateResults();
            metadata.CompanionWritten(photo);
            faces.InvalidateCatalogPath(photo);
            catalog.Refresh();
            await metadata.WaitForCurrentAsync();
        }, errors);
        gallery.EditPeople = path => UiTasks.Start(() => OpenPeople(path), errors);
        catalog.Connection.PropertyChanged += (_, notification) =>
        {
            if (notification.PropertyName != nameof(CatalogConnectionViewModel.FaceCatalog)) return;
            people?.Close();
            openPeople.Refresh();
        };
        var toolbar = new ToolbarViewModel(path.Browse, path.Reload, analysis.Analyze, analysis.Reanalyze, analysis.Consolidate,
            analysis.DetectFaces, analysis.Cancel, settings.Edit, faces, catalog,
            new Command(settings.ToggleFaceRegionsAsync, errors: errors), openPeople, analysis.Resolve,
            new Command(() =>
            {
                if (directory.Current is { } current)
                    new ReferenceStatusWindow(current, catalog.Connection.CapturePreferences(catalog.PermanentRoot)).ShowDialog();
            }, errors: errors), new Command(async () =>
            {
                if (directory.Current is not { } current) return;
                var dialog = new RestoreMetadataWindow(current, settings.Current.DryRun) { Owner = MainWindow };
                if (dialog.ShowDialog() != true) return;
                var files = dialog.Recursive
                    ? await Task.Run(() => ImageCatalog.Formats.ImageSelection.Enumerate(current.Path, default, true))
                    : dialog.Files;
                List<string> details = [];
                await analysis.RestoreAsync(current.Path, files, dialog.Mode, dialog.Simulate, details.Add);
                new Window
                {
                    Owner = MainWindow, Title = "Rapport de reconstitution XMP", Width = 780, Height = 520,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Content = new System.Windows.Controls.TextBox
                    {
                        IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12),
                        VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
                        Text = analysis.Message + Environment.NewLine + analysis.Error + Environment.NewLine + string.Join(Environment.NewLine, details)
                    }
                }.ShowDialog();
            }, () => !analysis.IsRunning && !catalog.IsIndexing, errors));

        /// <summary>Opens the catalog workspace, optionally scoped to a photograph in the main gallery.</summary>
        async Task OpenPeople(string? photo)
        {
            if (catalog.Connection.FaceCatalog is not { } context)
                throw new InvalidOperationException("Ouvrez un catalogue pour gérer les personnes.");
            if (people is null)
            {
                people = new PeopleWindow(catalog, context.Store, faces, faceRestore, errors) { Owner = MainWindow, EditMetadata = gallery.EditMetadata };
                people.Closed += (_, _) => people = null;
                people.Show();
            }
            if (people.WindowState == WindowState.Minimized) people.WindowState = WindowState.Normal;
            people.Activate();
            if (photo is not null) await people.OpenPhotoAsync(photo);
        }
        using var status = new StatusBarViewModel(analysis, gallery, settings, directory);
        var folders = new MainWindow { Title = "ImageCatalog — Répertoires", DataContext = new MainWindowViewModel(toolbar, path, tree, prompt, gallery, status) };
        bool initialized = false;
        /// <summary>Reuses the same folder workspace and defers drive enumeration until first use.</summary>
        void ShowFolders(string? folder)
        {
            if (!initialized)
            {
                folders.Owner = MainWindow;
                initialized = true;
                UiTasks.Start(tree.InitializeAsync, errors);
            }
            folders.Show();
            if (folders.WindowState == WindowState.Minimized) folders.WindowState = WindowState.Normal;
            folders.Activate();
            if (folder != null) UiTasks.Start(() => directory.SelectAsync(folder), errors);
        }

        /// <summary>Opens the correct prompt context before capturing an explicit single-photo job.</summary>
        async Task RunSelected(string file, bool consolidate)
        {
            var context = catalog.Connection.FaceCatalog;
            string folder = Path.GetDirectoryName(file)!;
            ShowFolders(null);
            await directory.SelectAsync(folder);
            if (directory.Current?.Path != folder) throw new IOException("Dossier inaccessible ou sélection modifiée.");
            await prompt.SelectAsync(folder);
            if (context == null || catalog.Connection.FaceCatalog != context) throw new InvalidOperationException("Catalogue changé.");
            await analysis.RunPhotoAsync(file, consolidate);
        }
        var window = search = new Features.Search.SearchWindow(catalog, new ThumbnailLoader(thumbnails), dataPath,
            openPeople, ShowFolders, gallery.EditMetadata, gallery.EditPeople, RunSelected);
        analysis.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(analysis.IsRunning) && !analysis.IsRunning) window.InvalidateResults();
        };
        MainWindow = window;
        await settings.InitializeAsync();
        faces.SetVisible(settings.Current.ShowFaceRegions);
        await mode.InitializeAsync();

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool closing = false;
        bool allowClose = false;
        folders.Closing += (_, e) =>
        {
            if (allowClose) return;
            e.Cancel = true;
            folders.Hide();
        };
        window.Closing += CloseAfterAnalysis;
        window.Closed += (_, _) => closed.TrySetResult();
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        window.Show();
        UiTasks.Start(catalog.Connection.InitializeAsync, errors);
        await closed.Task;
        await settings.SavePeopleGalleryAsync();
        window.Closing -= CloseAfterAnalysis;
        if (subscribedCatalog is not null) subscribedCatalog.Store.FaceRegionsChanged -= catalogChanged;
        Shutdown();

        /// <summary>Waits for the pipeline to release files and preserve completed checkpoints before closing.</summary>
        void CloseAfterAnalysis(object? sender, CancelEventArgs args)
        {
            if (allowClose || args.Cancel) return;
            args.Cancel = true;
            if (openingEditor || catalog.IsPeopleEditing)
            {
                MessageBox.Show(window, "Terminez l’édition en cours avant de quitter.");
                return;
            }
            if (closing) return;
            if ((analysis.IsRunning || catalog.IsIndexing || prompt.HasChanges) &&
                MessageBox.Show(window, "Arrêter les traitements, enregistrer la consigne et quitter ?", "ImageCatalog",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            closing = true;
            folders.IsEnabled = false;
            if (people != null) people.IsEnabled = false;
            window.IsEnabled = false;
            UiTasks.Start(FinishCloseAsync, errors);
        }

        /// <summary>Defers the close until the closing event has returned and the analysis has stopped.</summary>
        async Task FinishCloseAsync()
        {
            try
            {
                await Task.Yield();
                await Task.WhenAll(analysis.StopAsync(), catalog.StopAsync());
                await prompt.SelectAsync(null);
                allowClose = true;
                window.Close();
            }
            finally
            {
                closing = false;
                if (!allowClose)
                {
                    window.IsEnabled = folders.IsEnabled = true;
                    if (people != null) people.IsEnabled = true;
                    await prompt.SelectAsync(directory.Virtual == null ? directory.Current?.Path : null);
                }
            }
        }
    }

    /// <summary>Presents unexpected UI failures and terminates on fatal startup errors.</summary>
    private sealed class WindowErrors(bool shutdownOnFailure = false) : IErrorPresenter
    {
        /// <inheritdoc />
        public void Show(Exception error)
        {
            MessageBox.Show(error.Message, "ImageCatalog", MessageBoxButton.OK, MessageBoxImage.Error);
            if (shutdownOnFailure) Current.Shutdown(1);
        }
    }
}
