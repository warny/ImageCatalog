using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

public partial class FacePortraitGallery
{
    private readonly HashSet<Guid> retiredOccurrences = [];
    private readonly Dictionary<Grid, VisualRequest> realized = [];
    private readonly DispatcherTimer cropTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private PeopleValidationImages? images;
    private FaceValidationMode mode = FaceValidationMode.Expanded;
    private bool configuring;
    internal event Action<PeopleGalleryPreferences>? PreferencesChanged;
    internal event Action? SortChanged;

    internal OccurrenceSort OccurrenceOrder => (OccurrenceSort)int.Max(0, Sort.SelectedIndex);

    /// <summary>Configures this gallery without initializing image loads during control construction.</summary>
    internal void ConfigureImages(PeopleValidationImages loader, PeopleGalleryPreferences preferences)
    {
        images = loader;
        var value = preferences.Normalize();
        configuring = true;
        try
        {
            Presentation.SelectedIndex = (int)value.Mode;
            mode = value.Mode;
            Crop.IsEnabled = mode == FaceValidationMode.Expanded;
            Crop.Value = value.CropFactor;
            Zoom.Value = value.TileSize;
            Sort.SelectedIndex = (int)value.Sort;
        }
        finally { configuring = false; }
        cropTimer.Tick += (_, _) => { cropTimer.Stop(); ReloadVisuals(); };
    }

    /// <summary>Retires outstanding work before the owning window releases its loader.</summary>
    internal void CloseImages()
    {
        cropTimer.Stop();
        foreach (var request in realized.Values) request.Cancel();
        realized.Clear();
        images = null;
    }

    /// <summary>Restarts just the realized cells, leaving rows and selection intact.</summary>
    internal void ReloadVisuals()
    {
        foreach (var host in realized.Keys.ToArray()) StartVisual(host);
    }

    /// <summary>Restarts just the realized consumers of an updated occurrence.</summary>
    internal void ReloadOccurrence(Guid occurrence)
    {
        foreach (var host in realized.Keys.Where(host => host.DataContext is Tile tile && tile.Face.PortraitId == occurrence).ToArray())
            StartVisual(host);
    }

    /// <summary>Reloads cells retired by a technical notification after a fresh catalog projection.</summary>
    private void ReloadRetiredVisuals()
    {
        if (cropTimer.IsEnabled) return;
        foreach (var host in realized.Where(item => item.Value.Retired).Select(item => item.Key).ToArray())
            StartVisual(host);
    }

    /// <summary>Removes outdated overlays as soon as the catalog signals a technical change.</summary>
    internal void RetireSource(string? path)
    {
        foreach (var face in faces.Where(face => ValidationPresentation.Affects(path, face.Summary.ValidationSource?.Path)))
            retiredOccurrences.Add(face.Summary.FaceOccurrenceId);
        foreach (var pair in realized.Where(item => ValidationPresentation.Affects(path, item.Value.Face.Summary.ValidationSource?.Path)).ToArray())
        {
            pair.Value.Cancel();
            pair.Value.Last = null;
            Render(pair.Key, new(null, "Source à actualiser"));
        }
    }

    /// <summary>Emits one immutable preference snapshot for the current controls.</summary>
    private void PublishPreferences()
    {
        if (!configuring && Crop is not null && Zoom is not null && Sort is not null)
            PreferencesChanged?.Invoke(new(mode, (int)Zoom.Value, Crop.Value, OccurrenceOrder));
    }

    /// <summary>Switches representation without recreating the virtualized rows.</summary>
    private void ChangePresentation(object sender, SelectionChangedEventArgs args)
    {
        if (Crop is null || Presentation.SelectedIndex < 0) return;
        mode = (FaceValidationMode)Presentation.SelectedIndex;
        Crop.IsEnabled = mode == FaceValidationMode.Expanded;
        cropTimer.Stop();
        if (!configuring) ReloadVisuals();
        PublishPreferences();
    }

    /// <summary>Debounces a burst of slider changes and cancels work for older values immediately.</summary>
    private void ChangeCrop(object sender, RoutedPropertyChangedEventArgs<double> args)
    {
        if (configuring || images is null || mode != FaceValidationMode.Expanded) return;
        foreach (var request in realized.Values) request.Cancel();
        cropTimer.Stop();
        cropTimer.Start();
        PublishPreferences();
    }

    /// <summary>Requests a new SQL page without changing presentation mode or selection IDs.</summary>
    private void ChangeSort(object sender, SelectionChangedEventArgs args)
    {
        if (configuring || images is null) return;
        PublishPreferences();
        SortChanged?.Invoke();
    }

    /// <summary>Requests pixels only while a cell is realized.</summary>
    private void LoadVisual(object sender, RoutedEventArgs args)
    {
        if (sender is Grid host) StartVisual(host);
    }

    /// <summary>Detaches a recycled cell from its previous request and releases visible pixels.</summary>
    private void UnloadVisual(object sender, RoutedEventArgs args)
    {
        if (sender is not Grid host) return;
        if (realized.Remove(host, out var request)) request.Cancel();
        Render(host, new(null, ""));
    }

    /// <summary>Resolves a newly bound occurrence after a container is recycled.</summary>
    private void ChangeVisual(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is Grid { IsLoaded: true } host) StartVisual(host);
    }

    /// <summary>Projects the existing verified face region when the image slot changes size.</summary>
    private void ResizeVisual(object sender, SizeChangedEventArgs args)
    {
        if (sender is Grid host && realized.TryGetValue(host, out var request) && request.Last is { } value)
            DrawOverlay(host, value);
    }

    /// <summary>Captures the realized occurrence, factor and size before starting asynchronous work.</summary>
    private void StartVisual(Grid host)
    {
        if (realized.Remove(host, out var old)) old.Cancel();
        Render(host, new(null, "Chargement…"));
        if (images is not { } loader || host.DataContext is not Tile tile || !host.IsLoaded) return;
        var request = new VisualRequest(tile.Face);
        realized.Add(host, request);
        if (retiredOccurrences.Contains(tile.Face.Summary.FaceOccurrenceId))
        {
            request.Cancel();
            request.Finish();
            Render(host, new(null, "Source à actualiser"));
            return;
        }
        var selectedMode = mode;
        double factor = Crop.Value;
        int size = (int)Zoom.Value;
        UiTasks.Start(() => RenderAsync(host, loader, request, selectedMode, factor, size), null);
    }

    /// <summary>Publishes only the generation still attached to the same realized cell.</summary>
    private async Task RenderAsync(Grid host, PeopleValidationImages loader, VisualRequest request,
        FaceValidationMode selectedMode, double factor, int size)
    {
        try
        {
            await loader.LoadAsync(request.Face, selectedMode, factor, size, value =>
                Dispatcher.BeginInvoke(() =>
                {
                    if (request.Retired || !host.IsLoaded || realized.GetValueOrDefault(host) != request ||
                        host.DataContext is not Tile current || current.Face.Summary.FaceOccurrenceId != request.Face.Summary.FaceOccurrenceId) return;
                    request.Last = value;
                    Render(host, value);
                }), request.Source.Token);
        }
        catch (OperationCanceledException) when (request.Retired) { }
        finally { request.Finish(); }
    }

    /// <summary>Displays detached pixels and their explicit provenance or fallback status.</summary>
    private static void Render(Grid host, ValidationImage value)
    {
        if (host.Children[0] is Image image)
        {
            image.Source = value.Bitmap;
            image.StretchDirection = value.DownOnly ? StretchDirection.DownOnly : StretchDirection.Both;
        }
        if (host.Parent is DockPanel panel && panel.Children[0] is TextBlock status) status.Text = value.Status;
        DrawOverlay(host, value);
    }

    /// <summary>Uses the visualizer's projection on the same Uniform slot only when supplied with verified geometry.</summary>
    private static void DrawOverlay(Grid host, ValidationImage value)
    {
        if (host.Children[1] is not Canvas overlay) return;
        overlay.Children.Clear();
        if (value is not { Overlay: { } face, Bitmap: { } pixels } ||
            FaceOverlayLayout.Project(face, host.ActualWidth, host.ActualHeight, pixels.PixelWidth, pixels.PixelHeight) is not { } box)
            return;
        var frame = new Border { Width = box.Width, Height = box.Height, BorderBrush = Brushes.Gold, BorderThickness = new Thickness(2) };
        Canvas.SetLeft(frame, box.X);
        Canvas.SetTop(frame, box.Y);
        overlay.Children.Add(frame);
    }

    /// <summary>Owns one visual generation independently of shared raster readers.</summary>
    private sealed class VisualRequest(FaceRow face)
    {
        internal FaceRow Face { get; } = face;
        internal CancellationTokenSource Source { get; } = new();
        internal ValidationImage? Last { get; set; }
        internal bool Retired { get; private set; }
        private bool finished;

        /// <summary>Signals cancellation while keeping already queued publications invalid.</summary>
        internal void Cancel()
        {
            Retired = true;
            if (!finished) Source.Cancel();
        }

        /// <summary>Releases the cancellation handle after the reader exits.</summary>
        internal void Finish()
        {
            finished = true;
            Source.Dispose();
        }
    }
}
