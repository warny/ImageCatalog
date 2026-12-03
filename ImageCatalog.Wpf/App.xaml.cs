using System.ComponentModel;
using System.IO;
using System.Windows;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.PromptEditor;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Features.StatusBar;
using ImageCatalog.Wpf.Features.Toolbar;
using ImageCatalog.Wpf.Shell;

namespace ImageCatalog.Wpf;

/// <summary>Composes the catalog application and manages its window lifetime.</summary>
public partial class App : Application
{
    /// <summary>Creates the independent feature modules and initializes the user preferences.</summary>
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var browser = new DirectoryBrowser();
        using var directory = new DirectorySession(browser);
        var path = new DirectoryPathViewModel(directory, new WindowsFolderPicker());
        using var tree = new DirectoryTreeViewModel(browser, directory);
        var prompt = new PromptEditorViewModel();
        using var gallery = new ImageGalleryViewModel(directory, new GalleryZoom(), new ThumbnailLoader());
        var dataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ImageCatalog");
        var settings = new SettingsViewModel(new PreferencesStore(Path.Combine(dataPath, "preferences.json")));
        using var analysis = new AnalysisViewModel(directory, () => settings.Current, () => prompt.Instruction, new AnalysisRunner());
        var toolbar = new ToolbarViewModel(path.Browse, path.Reload, analysis.Analyze, analysis.Reanalyze, analysis.Cancel, settings.Edit);
        using var status = new StatusBarViewModel(analysis, gallery, settings);
        var window = new MainWindow { DataContext = new MainWindowViewModel(toolbar, path, tree, prompt, gallery, status) };
        MainWindow = window;
        await settings.InitializeAsync();

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool closing = false;
        bool allowClose = false;
        window.Closing += CloseAfterAnalysis;
        window.Closed += (_, _) => closed.TrySetResult();
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        window.Show();
        _ = tree.InitializeAsync();
        await closed.Task;
        window.Closing -= CloseAfterAnalysis;
        Shutdown();

        /// <summary>Waits for the pipeline to release files and preserve completed checkpoints before closing.</summary>
        async void CloseAfterAnalysis(object? sender, CancelEventArgs args)
        {
            if (allowClose || !analysis.IsRunning) return;
            args.Cancel = true;
            if (closing) return;
            closing = true;
            window.IsEnabled = false;
            await analysis.StopAsync();
            allowClose = true;
            window.Close();
        }
    }
}
