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
        zoom.ValueChanged += (_, _) => RenderPhoto();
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
        if (changed) zoom.Value = 1;
        if (IsLoaded) Attach(value?.Thumbnail);
        RenderPhoto();
    }

    internal void Highlight(IEnumerable<Guid> ids)
    {
        selection = ids.ToHashSet();
        RenderPhoto();
    }

    private void Attach(ImageThumbnailViewModel<BitmapSource>? value)
    {
        if (ReferenceEquals(value, thumbnail)) return;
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
        if (e.PropertyName is nameof(ImageThumbnailViewModel<BitmapSource>.Preview) or nameof(ImageThumbnailViewModel<BitmapSource>.Hint))
            RenderPhoto();
    }

    private void RenderPhoto()
    {
        if (stage.Children.Count > 1) stage.Children.RemoveRange(1, stage.Children.Count - 1);
        var pixels = thumbnail?.Preview;
        image.Source = pixels;
        stage.Width = image.Width = Math.Max(1, scroll.ActualWidth - SystemParameters.VerticalScrollBarWidth - 2) * zoom.Value;
        stage.Height = image.Height = Math.Max(1, scroll.ActualHeight - SystemParameters.HorizontalScrollBarHeight - 2) * zoom.Value;
        status.Text = pixels is null ? (row?.Label is { Length: > 0 } availability ? availability : thumbnail?.Hint ?? "Aucune photographie")
            : geometry is not null && thumbnail?.MatchesOriginalPreview(geometry) != true
                ? "Aperçu affiché. Les régions exigent les pixels vérifiés de l’original."
                : "";
        if (pixels is null || geometry is null || regions.IsChecked != true || thumbnail?.MatchesOriginalPreview(geometry) != true) return;
        foreach (var face in faces.OrderByDescending(row => row.Summary.Rectangle.Width * row.Summary.Rectangle.Height))
        {
            if (FaceOverlayLayout.Project(face.Summary.Rectangle, stage.Width, stage.Height, pixels.PixelWidth, pixels.PixelHeight) is not { } box) continue;
            bool confirmed = face.Summary.Expectation?.AppliesToCurrentContent == true;
            var border = face.Summary.IsIgnored ? Brushes.Gray : confirmed ? Brushes.SeaGreen : Brushes.DarkOrange;
            string label = face.Summary.IsIgnored ? "Ignoré" : confirmed ? face.Person ?? "Sans nom" : "À identifier";
            var button = new Button
            {
                Width = box.Width, Height = box.Height, Padding = new Thickness(0), Margin = new Thickness(0),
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
        if (row?.Location.AbsolutePath is not { } path) return;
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
