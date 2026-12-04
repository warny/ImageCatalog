using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Core;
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
        using var gallery = new ImageGalleryViewModel(directory, new GalleryZoom(), new ThumbnailLoader(thumbnails), errors, metadata, mode, faces);
        settings.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingsViewModel.Current)) metadata.PreferencesChanged();
        };
        using var catalog = new CatalogWorkspaceViewModel(new RegistryCatalogLocation(), directory, () => settings.Current, errors);
        using var analysis = new AnalysisViewModel(directory, () => settings.Current with
        {
            ActiveCatalogPath = catalog.UseInAnalysis
                ? catalog.ActivePath ?? throw new InvalidOperationException("Choisissez ou créez un catalogue dans le menu Catalogue.")
                : null,
            ActiveStorageRoot = catalog.PermanentRoot
        }, () => prompt.Instruction, new AnalysisRunner(), errors, faces);
        analysis.CompanionWritten += metadata.CompanionWritten;
        var toolbar = new ToolbarViewModel(path.Browse, path.Reload, analysis.Analyze, analysis.Reanalyze, analysis.DetectFaces, analysis.Cancel, settings.Edit, faces, catalog);
        using var status = new StatusBarViewModel(analysis, gallery, settings, directory);
        var window = new MainWindow { DataContext = new MainWindowViewModel(toolbar, path, tree, prompt, gallery, status) };
        MainWindow = window;
        await settings.InitializeAsync();
        await mode.InitializeAsync();

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool closing = false;
        bool allowClose = false;
        window.Closing += CloseAfterAnalysis;
        window.Closed += (_, _) => closed.TrySetResult();
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        window.Show();
        UiTasks.Start(tree.InitializeAsync, errors);
        await closed.Task;
        window.Closing -= CloseAfterAnalysis;
        Shutdown();

        /// <summary>Waits for the pipeline to release files and preserve completed checkpoints before closing.</summary>
        void CloseAfterAnalysis(object? sender, CancelEventArgs args)
        {
            if (allowClose || (!analysis.IsRunning && !catalog.IsIndexing)) return;
            args.Cancel = true;
            if (closing) return;
            closing = true;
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
                allowClose = true;
                window.Close();
            }
            finally
            {
                closing = false;
                if (!allowClose) window.IsEnabled = true;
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
