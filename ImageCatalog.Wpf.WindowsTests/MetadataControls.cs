using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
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
    private static async Task CheckMetadataControlsAsync(bool background, bool verbose, bool useDefaultPopup)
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
                var photo = gallery.Images[0].Metadata!;
                var popupContent = (FrameworkElement)tooltip.Content;
                var trace = new List<string>();
                bool loadingStarted = false, loadingStopped = false, groupsPublished = false;
                /// <summary>Records publication notifications before popup cleanup changes the model.</summary>
                void OnMetadataChanged(object? sender, PropertyChangedEventArgs args)
                {
                    trace.Add($"{args.PropertyName}:loading={photo.IsLoading},groups={photo.Groups.Count}");
                    if (args.PropertyName == nameof(photo.IsLoading))
                    {
                        loadingStarted |= photo.IsLoading;
                        loadingStopped |= loadingStarted && !photo.IsLoading;
                    }
                    if (args.PropertyName == nameof(photo.Groups))
                        groupsPublished |= HasPublishedMetadataTitle(photo);
                }
                RoutedEventHandler onOpened = (_, _) => trace.Add("Opened");
                RoutedEventHandler onClosed = (_, _) => trace.Add("Closed");
                photo.PropertyChanged += OnMetadataChanged;
                tooltip.Opened += onOpened;
                tooltip.Closed += onClosed;
                int originalDuration = ToolTipService.GetShowDuration(tooltipTarget);
                if (!background) ToolTipService.SetInitialShowDelay(tooltipTarget, 0);
                // Keep the native popup clear of the pointer and isolate the fixture from duration overrides.
                if (!background && !useDefaultPopup)
                {
                    ToolTipService.SetPlacement(tooltipTarget, PlacementMode.Bottom);
                    ToolTipService.SetShowDuration(tooltipTarget, int.MaxValue);
                }
                if (verbose) Console.WriteLine($"Metadata tooltip before hover: defaultDuration={originalDuration}; effectiveDuration={ToolTipService.GetShowDuration(tooltipTarget)}; placement={ToolTipService.GetPlacement(tooltipTarget)}; hoverTime={SystemParameters.MouseHoverTime}; fade={SystemParameters.ToolTipFade}");
                /// <summary>Captures the current popup and deferred load for failure diagnostics.</summary>
                string Snapshot() => DescribeMetadataTooltip(tooltip, tooltipTarget, popupContent, photo, metadataLoader, reporter, trace);
                try
                {
                    if (background)
                    {
                        tooltip.PlacementTarget = tooltipTarget;
                        tooltip.IsOpen = true;
                    }
                    else
                    {
                        await WaitAsync(() =>
                        {
                            var label = Controls<TextBlock>(tile).SingleOrDefault(block => block.Text == "0000.jpg");
                            if (label is null || !IsNativeVisualReady(label) || !window.IsActive) return false;
                            try { NativeInput.Move(window, label); }
                            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                            {
                                throw new InvalidOperationException("Native metadata hover failed. " + Snapshot(), ex);
                            }
                            return true;
                        }, () => "Metadata hover target never became ready for native input. " + Snapshot());
                    }
                    await WaitAsync(() =>
                    {
                        if (!tooltip.IsOpen || !trace.Contains("Opened") || !IsNativeVisualReady(popupContent) ||
                            metadataLoader.Reads != 1) return false;
                        Check(photo.IsLoading && loadingStarted, "Opening the live tooltip requests asynchronous metadata");
                        trace.Add("Release");
                        metadataLoader.Release.TrySetResult();
                        return true;
                    }, () => "The tooltip did not present a popup with exactly one read. " + Snapshot());
                    await WaitAsync(() => groupsPublished && loadingStopped && HasPublishedMetadataTitle(photo) &&
                        HasRenderedMetadataTitle(tooltip, popupContent, photo),
                        () => (HasPublishedMetadataTitle(photo)
                            ? "The title reached the model but the live popup did not render it. "
                            : "The asynchronous title never reached the metadata model. ") + Snapshot());
                    Check(metadataLoader.Completed == 1 && metadataLoader.Canceled == 0,
                        "The deferred tooltip read completes once without cancellation. " + Snapshot());
                    if (verbose) Console.WriteLine("Metadata tooltip after title publication: " + Snapshot());
                }
                finally
                {
                    if (background)
                    {
                        tooltip.IsOpen = false;
                        tooltip.ClearValue(ToolTip.PlacementTargetProperty);
                    }
                    photo.PropertyChanged -= OnMetadataChanged;
                    tooltip.Opened -= onOpened;
                    tooltip.Closed -= onClosed;
                }

                await mode.ShowDetails.ExecuteAsync();
                await WaitAsync(() => Controls<ImageDetailsView>(imageView).Any());
                var details = Controls<ImageDetailsView>(imageView).Single();
                var list = (ListBox)details.FindName("DetailsList");
                await WaitAsync(() => list.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem firstRow &&
                    IsNativeVisualReady(firstRow) && HasPublishedMetadataTitle(photo),
                    () => "The initial details row did not finish layout and publish metadata.");
                Check(list.Items.Count == images.Length && list.ItemContainerGenerator.ContainerFromIndex(2000) is null &&
                    VirtualizingPanel.GetVirtualizationMode(list) == VirtualizationMode.Recycling,
                    "The details mode does not realize off-screen rows");
                await WaitAsync(() =>
                {
                    if (list.ItemContainerGenerator.ContainerFromIndex(2000) is null)
                        list.ScrollIntoView(list.Items[2000]);
                    return list.ItemContainerGenerator.ContainerFromIndex(2000) is ListBoxItem &&
                        list.ItemContainerGenerator.ContainerFromIndex(0) is null;
                }, () => $"Details scroll did not recycle row 0: first={list.ItemContainerGenerator.ContainerFromIndex(0) is not null}; " +
                    $"target={list.ItemContainerGenerator.ContainerFromIndex(2000) is not null}; generator={list.ItemContainerGenerator.Status}.");
                await WaitAsync(() => gallery.Images[0].Metadata!.Groups.Count == 0);
                Check(metadataLoader.Reads < 120 && provider.SelectedScans == 1,
                    "Scrolling recycles detail rows and switching modes does not rescan the directory");
                await mode.ShowGrid.ExecuteAsync();
                await WaitAsync(() => !Controls<ImageDetailsView>(imageView).Any());

                await WaitAsync(() => tree.SelectedNode?.FullPath == folder.FullName,
                    () => $"The current folder never reached the tree selection: {tree.SelectedNode?.FullPath}.");
                var selectedRoot = tree.SelectedNode!;
                await directory.SelectAsync(inaccessible);
                await WaitAsync(() => Controls<TextBlock>(statusView).Any(block => block.Text.Contains(inaccessible, StringComparison.Ordinal)));
                selectedRoot.IsExpanded = true;
                await selectedRoot.LoadAsync();
                var bad = selectedRoot.Children.Single(node => node.FullPath == inaccessible);
                var color = ((SolidColorBrush)Application.Current.FindResource("ErrorBrush")).Color;
                await WaitAsync(() => Controls<TextBlock>(treeView).Any(block => block.Text == bad.Name &&
                    block.Foreground is SolidColorBrush brush && brush.Color == color));
                Check(ReferenceEquals(tree.SelectedNode, selectedRoot) && gallery.ImageCount == images.Length && reporter.Calls == 0 &&
                    status.NavigationError?.Contains(inaccessible, StringComparison.Ordinal) == true,
                    "An inaccessible directory is marked red and reported without replacing the gallery or opening a dialog");
            }
            finally { window.Close(); }
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Identifies publication of the expected result independently of WPF layout.</summary>
    private static bool HasPublishedMetadataTitle(ImageMetadataViewModel photo) =>
        photo.Groups.SelectMany(group => group.Lines).Any(line => line.Value == "Titre de test");

    /// <summary>Checks visible text, including bound Runs, in the live popup presentation source.</summary>
    private static bool HasRenderedMetadataTitle(ToolTip tooltip, FrameworkElement content, ImageMetadataViewModel photo)
    {
        if (!tooltip.IsOpen || !IsNativeVisualReady(content) || !ReferenceEquals(tooltip.DataContext, photo)) return false;
        return Controls<ImageMetadataView>(content).Any(view => ReferenceEquals(view.DataContext, photo) &&
            Controls<TextBlock>(view).Any(block => block.IsVisible &&
                new TextRange(block.ContentStart, block.ContentEnd).Text.Contains("Titre de test", StringComparison.Ordinal)));
    }

    /// <summary>Distinguishes the native popup, loader continuation, model publication and binding on failure.</summary>
    private static string DescribeMetadataTooltip(ToolTip tooltip, FrameworkElement target, FrameworkElement content,
        ImageMetadataViewModel model, DeferredMetadata loader, ErrorSpy errors, List<string> trace)
    {
        var views = Controls<ImageMetadataView>(content).ToArray();
        var blocks = views.SelectMany(Controls<TextBlock>).ToArray();
        var text = blocks.Select(block => $"{block.IsVisible}:[{block.Text}] runs=[{string.Join("|", block.Inlines.OfType<Run>().Select(run => run.Text))}]");
        var binding = BindingOperations.GetBindingExpression(tooltip, FrameworkElement.DataContextProperty);
        return $"open={tooltip.IsOpen}; mouseOver={target.IsMouseOver}; duration={ToolTipService.GetShowDuration(target)}; " +
            $"targetMatches={ReferenceEquals(tooltip.PlacementTarget, target)}; contentLoaded={content.IsLoaded}; " +
            $"contentVisible={content.IsVisible}; measureValid={content.IsMeasureValid}; arrangeValid={content.IsArrangeValid}; popupSource={PresentationSource.FromVisual(content) is not null}; " +
            $"tooltipBinding={binding?.Status}; tooltipModelMatches={ReferenceEquals(tooltip.DataContext, model)}; " +
            $"viewModelsMatch={views.Count(view => ReferenceEquals(view.DataContext, model))}/{views.Length}; " +
            $"dispatcherAccess={content.Dispatcher.CheckAccess()}; release={loader.Release.Task.Status}; " +
            $"reads={loader.Reads}; completed={loader.Completed}; canceled={loader.Canceled}; loading={model.IsLoading}; " +
            $"groups={model.Groups.Count}; errors={errors.Calls}; trace=[{string.Join(",", trace)}]; text=[{string.Join(";", text)}]";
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
        public int Completed { get; private set; }
        public int Canceled { get; private set; }

        /// <inheritdoc />
        public void Invalidate(IEnumerable<string> imagePaths) { }

        /// <inheritdoc />
        public async Task<ConsultedMetadata> LoadAsync(string path, XmpCompanion companion, CancellationToken token)
        {
            Reads++;
            try { await Release.Task.WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Canceled++;
                throw;
            }
            Completed++;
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
