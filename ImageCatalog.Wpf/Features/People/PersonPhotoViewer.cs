using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Providers;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Shows an indexed photograph and selects exact catalog occurrences on verified pixels.</summary>
public sealed class PersonPhotoViewer : UserControl
{
    private readonly ScrollViewer scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Canvas stage = new() { ClipToBounds = true };
    private readonly Image image = new() { Stretch = Stretch.Uniform };
    private readonly Slider zoom = new() { Minimum = 1, Maximum = 4, Value = 1, Width = 110 };
    private readonly CheckBox regions = new() { Content = "Régions", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4) };
    private ImageThumbnailViewModel<BitmapSource>? thumbnail;
    private PhotoRow? row;
    private PhotoFaceDetection? geometry;
    private IReadOnlyList<FaceRow> faces = [];
    private HashSet<Guid> selection = [];
    private BitmapSource? enlarged;
    private BitmapSource? portraitFallback;
    private CancellationTokenSource? enlargement;
    private SourceStamp? enlargementStamp;
    private static readonly SemaphoreSlim EnlargementLane = new(1);
    private const int ViewerLongEdge = 1920;

    public event Action<Guid>? RegionSelected;

    public PersonPhotoViewer()
    {
        var root = new DockPanel();
        var controls = new WrapPanel();
        DockPanel.SetDock(controls, Dock.Top);
        AutomationProperties.SetName(zoom, "Zoom");
        controls.Children.Add(zoom);
        controls.Children.Add(Button("Ajuster", () => { zoom.Value = 1; scroll.ScrollToHome(); }));
        controls.Children.Add(regions);
        controls.Children.Add(Button("Ouvrir l’original", () => Open(folder: false)));
        controls.Children.Add(Button("Ouvrir le dossier", () => Open(folder: true)));
        root.Children.Add(controls);
        DockPanel.SetDock(status, Dock.Bottom);
        root.Children.Add(status);
        stage.Children.Add(image);
        scroll.Content = stage;
        root.Children.Add(scroll);
        Content = root;
        zoom.ValueChanged += (_, _) => UpdateZoom();
        regions.Checked += (_, _) => RenderPhoto();
        regions.Unchecked += (_, _) => RenderPhoto();
        scroll.SizeChanged += (_, _) => RenderPhoto();
        Loaded += (_, _) => Attach(row?.Thumbnail);
        Unloaded += (_, _) => Attach(null);
    }

    internal void SetPhoto(PhotoRow? value, PhotoFaceDetection? detection, IReadOnlyList<FaceRow> occurrences)
    {
        bool changed = row?.Location.PhotographId != value?.Location.PhotographId;
        row = value;
        geometry = detection;
        faces = occurrences;
        if (changed) portraitFallback = null;
        if (changed) zoom.Value = 1;
        if (IsLoaded) Attach(value?.Thumbnail);
        RenderPhoto();
    }

    internal void Highlight(IEnumerable<Guid> ids)
    {
        var next = ids.ToHashSet();
        if (!selection.SetEquals(next)) portraitFallback = null;
        selection = next;
        RenderPhoto();
    }

    /// <summary>Accepts a fallback only for a single selected occurrence of this photo.</summary>
    internal void SetFallback(Guid id, BitmapSource? bitmap)
    {
        if (selection.Count != 1 || !selection.Contains(id) || !faces.Any(face => face.Summary.FaceOccurrenceId == id)) return;
        portraitFallback = bitmap;
        RenderPhoto();
    }

    /// <summary>Immediately drops obsolete geometry and zoom pixels while retaining the occurrence portrait.</summary>
    internal void RetireSource(string? path)
    {
        if (row is null || !ValidationPresentation.Affects(path, row.Location.AbsolutePath)) return;
        geometry = null;
        row.Thumbnail?.Retire();
        ReleaseEnlargement();
        RenderPhoto();
    }

    private void Attach(ImageThumbnailViewModel<BitmapSource>? value)
    {
        if (ReferenceEquals(value, thumbnail)) return;
        ReleaseEnlargement();
        if (thumbnail is not null)
        {
            thumbnail.PropertyChanged -= OnPreview;
            thumbnail.Unrealize();
        }
        thumbnail = value;
        if (thumbnail is not null)
        {
            thumbnail.PropertyChanged += OnPreview;
            thumbnail.Realize();
        }
        RenderPhoto();
    }

    private void OnPreview(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ImageThumbnailViewModel<BitmapSource>.Preview)) UpdateZoom();
    }

    /// <summary>Keeps progressive previews at normal zoom and queues one larger verified raster on demand.</summary>
    private void UpdateZoom()
    {
        if (zoom.Value < 2 || thumbnail?.VerifiedPreviewStamp is not { } stamp)
            ReleaseEnlargement();
        else if (enlargementStamp != stamp)
        {
            ReleaseEnlargement();
            enlargementStamp = stamp;
            var request = new CancellationTokenSource();
            enlargement = request;
            var source = new ThumbnailRequest(thumbnail.FullPath, stamp);
            UiTasks.Start(() => EnlargeAsync(source, request), null);
        }
        RenderPhoto();
    }

    /// <summary>Decodes a single bounded raster and publishes it only for the same verified preview.</summary>
    private async Task EnlargeAsync(ThumbnailRequest source, CancellationTokenSource request)
    {
        using (request)
        try
        {
            var token = request.Token;
            await EnlargementLane.WaitAsync(token);
            ThumbnailResult<BitmapSource> result;
            try { result = await Task.Run(() => BitmapThumbnailDecoder.ReadOriginal(source, token, ViewerLongEdge), token); }
            finally { EnlargementLane.Release(); }
            if (!token.IsCancellationRequested && ReferenceEquals(request, enlargement) && thumbnail?.VerifiedPreviewStamp == source.Stamp &&
                thumbnail.VerifiedPreviewOrientation == result.OriginalOrientation)
            {
                enlarged = result.Pixels;
                RenderPhoto();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // The verified progressive raster remains usable if the optional enlargement fails.
        }
        finally { if (ReferenceEquals(enlargement, request)) enlargement = null; }
    }

    /// <summary>Cancels an enlargement and releases its pixels when the view changes.</summary>
    private void ReleaseEnlargement()
    {
        enlargement?.Cancel();
        enlargement = null;
        enlargementStamp = null;
        enlarged = null;
    }

    private void RenderPhoto()
    {
        if (stage.Children.Count > 1) stage.Children.RemoveRange(1, stage.Children.Count - 1);
        var pixels = enlarged ?? thumbnail?.Preview;
        image.Source = pixels ?? portraitFallback;
        stage.Width = image.Width = Math.Max(1, scroll.ActualWidth - SystemParameters.VerticalScrollBarWidth - 2) * zoom.Value;
        stage.Height = image.Height = Math.Max(1, scroll.ActualHeight - SystemParameters.HorizontalScrollBarHeight - 2) * zoom.Value;
        bool verified = geometry is not null && thumbnail?.MatchesOriginalPreview(geometry) == true &&
            faces.Any(face => face.Summary.ValidationSource is { VerifiedGeometry: true } source
                && source.Orientation == thumbnail.VerifiedPreviewOrientation);
        status.Text = pixels is null && portraitFallback is not null ? "Portrait SQLite · aperçu de la photo indisponible"
            : pixels is null ? (row?.Label is { Length: > 0 } availability ? availability : thumbnail?.Hint ?? "Aucune photographie")
            : faces.Any(face => !face.Summary.IsCurrent && selection.Contains(face.Summary.FaceOccurrenceId))
                ? "Occurrence historique. La photo affichée ne permet pas de localiser ce visage."
                : geometry is not null && !verified
                    ? "Aperçu affiché. Les régions exigent les pixels vérifiés de l’original."
                    : "";
        if (pixels is null || !verified || regions.IsChecked != true) return;
        foreach (var face in faces.Where(face => face.Summary.ValidationSource is { VerifiedGeometry: true } source &&
                     source.Orientation == thumbnail?.VerifiedPreviewOrientation)
                     .OrderByDescending(row => row.Summary.Rectangle.Width * row.Summary.Rectangle.Height))
        {
            if (FaceOverlayLayout.Project(face.Summary.Rectangle, stage.Width, stage.Height, pixels.PixelWidth, pixels.PixelHeight) is not { } box) continue;
            bool confirmed = face.Summary.Expectation?.AppliesToCurrentContent == true;
            var border = face.Summary.IsIgnored ? Brushes.Gray : confirmed ? Brushes.SeaGreen : Brushes.DarkOrange;
            string label = face.Summary.IsIgnored ? "Ignoré" : confirmed ? face.Person ?? "Sans nom" : "À identifier";
            var button = new Button
            {
                Tag = face.Summary.FaceOccurrenceId, Width = box.Width, Height = box.Height, Padding = new Thickness(0), Margin = new Thickness(0),
                BorderBrush = border, BorderThickness = new Thickness(selection.Contains(face.Summary.FaceOccurrenceId) ? 4 : 2),
                Background = Brushes.Transparent, ToolTip = face.Label,
                Content = new TextBlock { Text = label, Background = border, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis },
                VerticalContentAlignment = VerticalAlignment.Top, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(button, face.Label);
            button.Click += (_, _) => RegionSelected?.Invoke(face.Summary.FaceOccurrenceId);
            Canvas.SetLeft(button, box.X);
            Canvas.SetTop(button, box.Y);
            stage.Children.Add(button);
        }
    }

    private void Open(bool folder)
    {
        if (row?.Location.AbsolutePath is { } path) OpenPath(path, folder, status);
    }

    /// <summary>Uses the same shell operation from the viewer and the photograph list.</summary>
    internal static void OpenPath(string path, bool folder, TextBlock status)
    {
        try
        {
            Process.Start(new ProcessStartInfo(folder ? Path.GetDirectoryName(path)! : path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            status.Text = ex.Message;
        }
    }

    private static Button Button(string label, Action click)
    {
        var button = new Button { Content = label };
        button.Click += (_, _) => click();
        return button;
    }
}
