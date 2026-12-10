using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.ImageGallery.Details;
using ImageCatalog.Wpf.Features.ImageMetadata;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Features.StatusBar;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.WindowsTests;

/// <summary>Exercises the shared metadata view and virtualized image modes in a real WPF window.</summary>
internal static partial class Program
{
    /// <summary>Checks badge, native hover, async binding, detail recycling and nonmodal navigation feedback.</summary>
    private static async Task CheckMetadataControlsAsync(bool background)
    {
        var folder = Directory.CreateTempSubdirectory("imagecatalog-metadata-controls-");
        try
        {
            string first = Path.Combine(folder.FullName, "0000.jpg");
            File.WriteAllText(first + ".xmp", "<fixture/>");
            string inaccessible = Directory.CreateDirectory(Path.Combine(folder.FullName, "Interdit")).FullName;
            string[] images = Enumerable.Range(0, 3000).Select(i => Path.Combine(folder.FullName, $"{i:D4}.jpg")).ToArray();
            var provider = new GalleryBrowser(folder.FullName, inaccessible, images);
            var reporter = new ErrorSpy();
            using var directory = new DirectorySession(provider);
            using var tree = new DirectoryTreeViewModel(provider, directory, reporter);
            var metadataLoader = new DeferredMetadata();
            using var metadata = new MetadataDirectory(metadataLoader, () => false,
                new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher), reporter);
            var mode = new ImageViewModeViewModel(null);
            using var gallery = new ImageGalleryViewModel(directory, new GalleryZoom(), new TestThumbnailLoader(), reporter, metadata, mode);
            using var analysis = new AnalysisViewModel(directory, () => new(), () => "", new TestRunner(), reporter);
            var settings = new SettingsViewModel(new PreferencesStore(Path.Combine(folder.FullName, "preferences.json")),
                new NoSettingsDialog(), reporter);
            using var status = new StatusBarViewModel(analysis, gallery, settings, directory);
            var imageView = new ImageGalleryView { DataContext = gallery };
            var treeView = new DirectoryTreeView { DataContext = tree, Width = 210 };
            var statusView = new StatusBarView { DataContext = status };
            var layout = new DockPanel();
            DockPanel.SetDock(treeView, Dock.Left);
            DockPanel.SetDock(statusView, Dock.Bottom);
            layout.Children.Add(treeView);
            layout.Children.Add(statusView);
            layout.Children.Add(imageView);
            var window = new Window
            {
                Width = 900, Height = 620, Content = layout, Title = "ImageCatalog metadata tests",
                ShowActivated = !background
            };
            try
            {
                window.Show();
                if (!background) window.Activate();
                await tree.InitializeAsync();
                await directory.SelectAsync(folder.FullName);
                await WaitAsync(() => gallery.ImageCount == images.Length && gallery.Images[0].Metadata?.HasXmp == true &&
                    Controls<ThumbnailTile>(imageView).Any(tile => ReferenceEquals(tile.DataContext, gallery.Images[0])));
                var tile = Controls<ThumbnailTile>(imageView).First(item => ReferenceEquals(item.DataContext, gallery.Images[0]));
                var badge = (Border)tile.FindName("XmpBadge");
                Check(badge.IsVisible && AutomationPropertiesName(badge).Contains("XMP", StringComparison.Ordinal),
                    "The first badge is rendered with an accessible label");
                Check(metadataLoader.Reads == 0, "Opening a large thumbnail grid performs no full metadata reads");

                var tooltipTarget = Controls<StackPanel>(tile).First(panel => panel.ToolTip is ToolTip);
                var tooltip = (ToolTip)tooltipTarget.ToolTip;
                if (background)
                {
                    tooltip.PlacementTarget = tooltipTarget;
                    tooltip.IsOpen = true;
                }
                else
                {
                    ToolTipService.SetInitialShowDelay(tooltipTarget, 0);
                    NativeInput.Move(window, Controls<TextBlock>(tile).Single(label => label.Text == "0000.jpg"));
                }
                await WaitAsync(() => tooltip.IsOpen && metadataLoader.Reads == 1);
                Check(gallery.Images[0].Metadata!.IsLoading, "Opening the tooltip requests asynchronous metadata");
                metadataLoader.Release.TrySetResult();
                var tooltipContent = (DependencyObject)tooltip.Content;
                await WaitAsync(() => Controls<TextBlock>(tooltipContent).Any(block =>
                    new TextRange(block.ContentStart, block.ContentEnd).Text.Contains("Titre de test", StringComparison.Ordinal)));
                if (background)
                {
                    tooltip.IsOpen = false;
                    tooltip.ClearValue(ToolTip.PlacementTargetProperty);
                }

                await mode.ShowDetails.ExecuteAsync();
                await WaitAsync(() => Controls<ImageDetailsView>(imageView).Any());
                var details = Controls<ImageDetailsView>(imageView).Single();
                var list = (ListBox)details.FindName("DetailsList");
                await WaitAsync(() => list.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem);
                Check(list.Items.Count == images.Length && list.ItemContainerGenerator.ContainerFromIndex(2000) is null &&
                    VirtualizingPanel.GetVirtualizationMode(list) == VirtualizationMode.Recycling,
                    "The details mode does not realize off-screen rows");
                list.ScrollIntoView(list.Items[2000]);
                await WaitAsync(() => list.ItemContainerGenerator.ContainerFromIndex(2000) is ListBoxItem &&
                    list.ItemContainerGenerator.ContainerFromIndex(0) is null);
                await WaitAsync(() => gallery.Images[0].Metadata!.Groups.Count == 0);
                Check(metadataLoader.Reads < 120 && provider.SelectedScans == 1,
                    "Scrolling recycles detail rows and switching modes does not rescan the directory");
                await mode.ShowGrid.ExecuteAsync();
                await WaitAsync(() => !Controls<ImageDetailsView>(imageView).Any());

                await directory.SelectAsync(inaccessible);
                await WaitAsync(() => Controls<TextBlock>(statusView).Any(block => block.Text.Contains(inaccessible, StringComparison.Ordinal)));
                var selectedRoot = tree.SelectedNode!;
                selectedRoot.IsExpanded = true;
                await selectedRoot.LoadAsync();
                var bad = selectedRoot.Children.Single(node => node.FullPath == inaccessible);
                var color = ((SolidColorBrush)Application.Current.FindResource("ErrorBrush")).Color;
                await WaitAsync(() => Controls<TextBlock>(treeView).Any(block => block.Text == bad.Name &&
                    block.Foreground is SolidColorBrush brush && brush.Color == color));
                Check(gallery.ImageCount == images.Length && reporter.Calls == 0 &&
                    status.NavigationError?.Contains(inaccessible, StringComparison.Ordinal) == true,
                    "An inaccessible directory is marked red and reported without replacing the gallery or opening a dialog");
            }
            finally { window.Close(); }
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Returns the accessible UI label for a badge.</summary>
    private static string AutomationPropertiesName(DependencyObject target) =>
        System.Windows.Automation.AutomationProperties.GetName(target);

    /// <summary>Enumerates live visual containers without forcing off-screen realization.</summary>
    private static IEnumerable<T> Controls<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T target) yield return target;
        if (root is not Visual && root is not System.Windows.Media.Media3D.Visual3D) yield break;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Controls<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    /// <summary>Supplies a deterministic large gallery and one ordinary directory access failure.</summary>
    private sealed class GalleryBrowser(string root, string inaccessible, IReadOnlyList<string> paths) : IDirectoryBrowser
    {
        private readonly DirectoryBrowser real = new();
        public int SelectedScans { get; private set; }

        /// <inheritdoc />
        public Task<DirectorySelection> ScanAsync(string path, CancellationToken token)
        {
            if (path == inaccessible) return Task.FromException<DirectorySelection>(new UnauthorizedAccessException("Accès refusé"));
            SelectedScans++;
            return Task.FromResult(new DirectorySelection(root, paths));
        }

        /// <inheritdoc />
        public Task<string[]> ChildrenAsync(string path, CancellationToken token) => real.ChildrenAsync(path, token);

        /// <inheritdoc />
        public Task<string[]> RootsAsync() => real.RootsAsync();
    }

    /// <summary>Waits for the tooltip test to release a controlled metadata result.</summary>
    private sealed class DeferredMetadata : IImageMetadataService
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads { get; private set; }

        /// <inheritdoc />
        public void Invalidate(IEnumerable<string> imagePaths) { }

        /// <inheritdoc />
        public async Task<ConsultedMetadata> LoadAsync(string path, XmpCompanion companion, CancellationToken token)
        {
            Reads++;
            await Release.Task.WaitAsync(token);
            return new([new("Title", "Titre de test", MetadataSource.SidecarXmp)], []);
        }
    }

    /// <summary>Uses a one-pixel image to avoid decoding files in the native UI test.</summary>
    private sealed class TestThumbnailLoader : IThumbnailLoader<BitmapSource>
    {
        /// <inheritdoc />
        public Task<BitmapSource> LoadAsync(string path, CancellationToken token)
        {
            var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
            bitmap.Freeze();
            return Task.FromResult(bitmap);
        }
    }

    /// <summary>Detects any unwanted modal or unexpected presentation call.</summary>
    private sealed class ErrorSpy : IErrorPresenter
    {
        public int Calls { get; private set; }

        /// <inheritdoc />
        public void Show(Exception error) => Calls++;
    }

    /// <summary>Keeps settings dialogs out of the navigation test.</summary>
    private sealed class NoSettingsDialog : ISettingsDialog
    {
        /// <inheritdoc />
        public bool Edit(SettingsEditor editor) => false;
    }
}
