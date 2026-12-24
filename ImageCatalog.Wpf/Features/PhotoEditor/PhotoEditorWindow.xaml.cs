using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Infrastructure;
using ImageMagick;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace ImageCatalog.Wpf.Features.PhotoEditor;

/// <summary>Edits one verified snapshot and keeps all gestures local until explicit submission.</summary>
public partial class PhotoEditorWindow : Window
{
    private readonly PhotoEditSession session;
    private readonly ReferenceEditor titleEditor, descriptionEditor;
    private readonly CancellationTokenSource lifetime = new();
    private double zoom = 1;
    private bool saving, closing, refreshing;
    private Guid? selected;
    internal bool ReloadRequested { get; private set; }
    private EditZone? Current => session.Zones.FirstOrDefault(z => z.Id == selected);
    private Point start, origin, scroll;
    private Hit? hit;
    private FaceRectangle? pending;
    private bool drawing, moved;

    /// <summary>Stores an immutable drag baseline and optional corner signs.</summary>
    private sealed record Hit(EditZone Zone, int X = 0, int Y = 0);

    /// <summary>Initializes text and overlays without writing metadata or starting analysis.</summary>
    internal PhotoEditorWindow(PhotoEditSession session)
    {
        this.session = session;
        InitializeComponent();
        Title += " — " + System.IO.Path.GetFileName(session.Snapshot.Path);
        Terms.Text = session.Keywords;
        titleEditor = new(this, session, Caption, session.Title, Changed);
        descriptionEditor = new(this, session, DescriptionBox, session.Description, Changed);
        Terms.TextChanged += (_, _) => Changed();
        Loaded += async (_, _) => await ShowPreviewAsync();
        Closing += ConfirmClosing;
        Closed += (_, _) => { lifetime.Cancel(); Photo.Source = null; Overlay.Children.Clear(); };
        PreviewKeyDown += RunShortcut;
        RefreshLists();
    }

    /// <summary>Decodes the preview outside the dispatcher and ignores failures after the window is closed.</summary>
    private async Task ShowPreviewAsync()
    {
        try
        {
            var image = await Task.Run(() => Preview(lifetime.Token));
            if (!lifetime.IsCancellationRequested) { Photo.Source = image; LayoutPhoto(); }
        }
        catch (Exception ex) when (!lifetime.IsCancellationRequested) { Failure(ex); }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
    }

    /// <summary>Asks what to do with unsaved changes and keeps the window open during a write.</summary>
    private void ConfirmClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (closing) return;
        if (saving) { e.Cancel = true; return; }
        if (!session.Dirty || session.Published) return;
        var result = MessageBox.Show(this, "Enregistrer les modifications avant de fermer ?\nNon abandonne la session. Annuler revient à la photo.",
            Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        e.Cancel = result != MessageBoxResult.No;
        if (result == MessageBoxResult.Yes) Dispatcher.InvokeAsync(Submit);
    }

    /// <summary>Handles saving and the return to the fitted zoom.</summary>
    private void RunShortcut(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.S) { Submit(); e.Handled = true; }
        if (e.Key == Key.D0) { zoom = 1; LayoutPhoto(); e.Handled = true; }
    }

    /// <summary>Opens the original for reading and releases it after a single decode.</summary>
    private BitmapImage Preview(CancellationToken token)
    {
        using var stream = File.OpenRead(session.Snapshot.Path);
        return Decode(stream, session.Snapshot.Header.Orientation ?? 1, token);
    }

    /// <summary>Uses the same orientation as MWG and caps the cached preview's longest side.</summary>
    private static BitmapImage Decode(Stream stream, int orientation, CancellationToken token)
    {
        using var frame = new MagickImage(stream, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
        token.ThrowIfCancellationRequested();
        frame.Orientation = (ImageMagick.Orientation)orientation;
        frame.AutoOrient();
        if (frame.Width > 4096 || frame.Height > 4096) frame.Resize(new MagickGeometry(4096, 4096));
        frame.Strip();
        using var output = new MemoryStream();
        frame.Write(output, MagickFormat.Png);
        token.ThrowIfCancellationRequested();
        output.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = output;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>Updates draft fields and makes pending associations immediately searchable.</summary>
    private void Changed()
    {
        session.Title = titleEditor.Value;
        session.Description = descriptionEditor.Value;
        session.Keywords = Terms.Text;
        RefreshLists();
    }

    /// <summary>Preserves the selected zone across identity and geometry changes.</summary>
    private void RefreshLists()
    {
        refreshing = true;
        var uri = (Persons.SelectedItem as PersonRow)?.Person.Uri;
        var rows = PersonRow.Rows(session, session.People);
        Persons.ItemsSource = rows;
        Persons.SelectedItem = rows.FirstOrDefault(p => p.Person.Uri == uri);
        Regions.ItemsSource = session.Zones.Select((z, i) => $"{i + 1} · {(z.Occurrence == null ? "Manuelle" : "Détection")} · {session.Name(z.Person)}{(z.Locked ? " (protégée)" : "")}").ToArray();
        Regions.SelectedIndex = session.Zones.ToList().FindIndex(z => z.Id == selected);
        AssignButton.IsEnabled = Current is { Locked: false };
        ClearButton.IsEnabled = Current is { Locked: false, Person: not null };
        DeleteButton.IsEnabled = Current is { Occurrence: null };
        Commit.IsEnabled = session.Dirty;
        Status.Text = Commit.IsEnabled ? "Modifications non enregistrées" : "Aucune modification";
        refreshing = false;
        Paint();
    }

    /// <summary>Opens either text field's reference picker.</summary>
    private void Pick(object sender, RoutedEventArgs e) =>
        (((Button)sender).Tag as string == "Title" ? titleEditor : descriptionEditor).Pick(false);

    /// <summary>Stages a catalog identity for a region or the whole photograph.</summary>
    private void Choose(bool region)
    {
        var picker = new PersonPicker(this, session, true, true);
        if (picker.ShowDialog() != true) return;
        try
        {
            if (region) session.Identify(selected!.Value, picker.Choice);
            else session.Associate(picker.Choice!);
            RefreshLists();
        }
        catch (Exception ex) { Failure(ex); }
    }

    /// <summary>Associates a person without a region.</summary>
    private void AddPerson(object sender, RoutedEventArgs e) => Choose(false);

    /// <summary>Identifies the selected region.</summary>
    private void Assign(object sender, RoutedEventArgs e) => Choose(true);

    /// <summary>Clears the identity only.</summary>
    private void ClearPerson(object sender, RoutedEventArgs e)
    {
        session.Identify(selected!.Value, null);
        RefreshLists();
    }

    /// <summary>Deletes only a user-created region.</summary>
    private void DeleteZone(object sender, RoutedEventArgs e)
    {
        session.Move(selected!.Value, null);
        selected = null;
        RefreshLists();
    }

    /// <summary>Removes an independent presence without removing any region.</summary>
    private void Unlink(object sender, RoutedEventArgs e)
    {
        if (Persons.SelectedItem is PersonRow row && session.RemoveWhole(row.Person.Uri)) RefreshLists();
        else Status.Text = "Sélectionnez une personne associée sans zone.";
    }

    /// <summary>Allows selection even for fully overlapping regions.</summary>
    private void SelectZone(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing || Regions.SelectedIndex < 0) return;
        selected = session.Zones[Regions.SelectedIndex].Id;
        RefreshLists();
    }

    /// <summary>Recalculates the letterboxed image extent in device-independent units.</summary>
    private void LayoutPhoto()
    {
        if (Photo?.Source == null) return;
        var h = session.Snapshot.Header;
        double scale = double.Max(0.001, double.Min((Viewport.ActualWidth - 4) / h.Width, (Viewport.ActualHeight - 4) / h.Height)) * zoom;
        Surface.Width = h.Width * scale;
        Surface.Height = h.Height * scale;
        Paint();
    }

    /// <summary>Changes preview magnification without resampling the original.</summary>
    private void Zoom(double factor)
    {
        zoom = Math.Clamp(zoom * factor, 0.25, 32);
        LayoutPhoto();
    }

    /// <summary>Fits the full frame.</summary>
    private void Fit(object sender, RoutedEventArgs e) => Zoom(1 / zoom);
    /// <summary>Enlarges the cached image.</summary>
    private void ZoomIn(object sender, RoutedEventArgs e) => Zoom(1.25);
    /// <summary>Reduces magnification.</summary>
    private void ZoomOut(object sender, RoutedEventArgs e) => Zoom(0.8);
    /// <summary>Handles pointer wheel zoom.</summary>
    private void Wheel(object sender, MouseWheelEventArgs e) { Zoom(e.Delta > 0 ? 1.25 : 0.8); e.Handled = true; }
    /// <summary>Tracks splitter and window changes.</summary>
    private void Resized(object sender, SizeChangedEventArgs e) => LayoutPhoto();
    /// <summary>Hides or restores the overlay layer.</summary>
    private void ToggleRegions(object sender, RoutedEventArgs e) => Paint();

    /// <summary>Places a hit-testable annotation in image coordinates.</summary>
    private void Place(FrameworkElement element, double x, double y, Hit? target)
    {
        element.Tag = target;
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        Overlay.Children.Add(element);
    }

    /// <summary>Draws the selected region last, with handles only on manual geometry.</summary>
    private void Paint()
    {
        Overlay.Children.Clear();
        if (Photo.Source == null || Overlays.IsChecked != true) return;
        foreach (var zone in session.Zones.OrderBy(z => z.Id == selected))
            Draw(zone, hit?.Zone.Id == zone.Id && pending != null ? pending : zone.Bounds);
        if (drawing && pending != null) Draw(new(Guid.Empty, pending, null), pending);
    }

    /// <summary>Projects a normalized rectangle and its label over the oriented preview.</summary>
    private void Draw(EditZone zone, FaceRectangle bounds)
    {
        var h = session.Snapshot.Header;
        if (FaceOverlayLayout.Project(bounds, Surface.Width, Surface.Height, h.Width, h.Height) is not { } r) return;
        bool active = zone.Id == selected;
        var color = active ? Brushes.DeepSkyBlue : zone.Person == null ? Brushes.Gold : Brushes.SpringGreen;
        var rect = new Rectangle { Width = r.Width, Height = r.Height, Stroke = color, StrokeThickness = active ? 3 : 2,
            Fill = Brushes.Transparent, Cursor = Cursors.Hand };
        if (zone.Occurrence != null) rect.StrokeDashArray = [4, 2];
        Place(rect, r.X, r.Y, new(zone));
        Place(new TextBlock { Text = session.Name(zone.Person), Background = color, Padding = new(3, 0, 3, 0) },
            r.X, double.Max(0, r.Y - 19), new(zone));
        if (!active || zone.Occurrence != null) return;
        foreach (int x in new[] { -1, 1 })
            foreach (int y in new[] { -1, 1 })
                Place(new Rectangle { Width = 11, Height = 11, Fill = Brushes.White, Stroke = color,
                    Cursor = x == y ? Cursors.SizeNWSE : Cursors.SizeNESW },
                    r.X + (x > 0 ? r.Width : 0) - 5, r.Y + (y > 0 ? r.Height : 0) - 5, new(zone, x, y));
    }

    /// <summary>Captures the stable surface instead of transient handles.</summary>
    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        if (Photo.Source == null) return;
        drawing = Drawing.IsChecked == true;
        if (drawing) Overlays.IsChecked = true;
        hit = drawing ? null : (e.OriginalSource as FrameworkElement)?.Tag as Hit;
        selected = hit?.Zone.Id;
        start = e.GetPosition(Surface);
        origin = e.GetPosition(Viewport);
        scroll = new(Viewport.HorizontalOffset, Viewport.VerticalOffset);
        moved = false;
        Surface.Focus();
        Surface.CaptureMouse();
        RefreshLists();
        e.Handled = true;
    }

    /// <summary>Pans the viewer or previews a clipped move, resize or creation.</summary>
    private void Drag(object sender, MouseEventArgs e)
    {
        if (!Surface.IsMouseCaptured) return;
        var delta = e.GetPosition(Viewport) - origin;
        moved |= delta.Length >= 4;
        if (!moved) return;
        if (!drawing && (hit == null || hit.Zone.Occurrence != null))
        {
            Viewport.ScrollToHorizontalOffset(scroll.X - delta.X);
            Viewport.ScrollToVerticalOffset(scroll.Y - delta.Y);
            return;
        }
        var p = e.GetPosition(Surface);
        double w = Surface.Width, h = Surface.Height;
        double x = start.X / w, y = start.Y / h, u = Math.Clamp(p.X / w, 0, 1), v = Math.Clamp(p.Y / h, 0, 1);
        pending = null;
        if (hit is { Zone.Bounds: var b })
        {
            if (hit.X == 0)
            {
                float l = float.Clamp((float)(b.X + u - x), 0, 1 - b.Width);
                float t = float.Clamp((float)(b.Y + v - y), 0, 1 - b.Height);
                pending = new(l, t, float.Min(b.Width, 1 - l), float.Min(b.Height, 1 - t));
                Paint();
                return;
            }
            x = hit.X < 0 ? b.X + b.Width : b.X;
            y = hit.Y < 0 ? b.Y + b.Height : b.Y;
        }
        float left = (float)double.Min(x, u), top = (float)double.Min(y, v);
        float width = float.Min(1 - left, (float)double.Abs(x - u)), height = float.Min(1 - top, (float)double.Abs(y - v));
        if (width * w >= 4 && height * h >= 4) pending = new(left, top, width, height);
        Paint();
    }

    /// <summary>Commits a valid gesture to the draft or opens identification for a click.</summary>
    private void EndDrag(object sender, MouseButtonEventArgs e)
    {
        if (!Surface.IsMouseCaptured) return;
        bool choose = !moved && hit is { X: 0, Zone.Locked: false };
        if (pending != null)
        {
            if (drawing) selected = session.AddZone(pending);
            else session.Move(selected!.Value, pending);
        }
        Drawing.IsChecked = false;
        Surface.ReleaseMouseCapture();
        RefreshLists();
        if (choose) Choose(true);
    }

    /// <summary>Discards unfinished geometry on capture loss.</summary>
    private void LostDrag(object sender, MouseEventArgs e)
    {
        hit = null;
        pending = null;
        drawing = false;
        Paint();
    }

    /// <summary>Submits the draft.</summary>
    private void Save(object sender, RoutedEventArgs e) => Submit();

    /// <summary>Freezes edits while publishing and allows retry of a partial index update.</summary>
    private async void Submit()
    {
        if (saving || !session.Dirty) return;
        Reload.Visibility = Visibility.Collapsed;
        saving = true;
        Commit.IsEnabled = Workspace.IsEnabled = Discard.IsEnabled = false;
        Status.Text = "Enregistrement…";
        try
        {
            await session.SaveAsync();
            closing = true;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Failure(ex);
            if (!session.Published) Reload.Visibility = Visibility.Visible;
            Workspace.IsEnabled = !session.Published;
            Commit.IsEnabled = Discard.IsEnabled = true;
            if (session.Published) { Commit.Content = "Réessayer"; Discard.Content = "Fermer"; }
        }
        finally { saving = false; }
    }

    /// <summary>Requires an explicit discard before reopening the latest persisted version.</summary>
    private void ReloadDraft(object sender, RoutedEventArgs e)
    {
        if (saving || MessageBox.Show(this, "Abandonner ce brouillon et relire le catalogue et le compagnon ?", Title,
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        closing = ReloadRequested = true;
        Close();
    }

    /// <summary>Routes close through the unsaved-changes guard.</summary>
    private void Cancel(object sender, RoutedEventArgs e) => Close();

    /// <summary>Reports a readable status while retaining diagnostics.</summary>
    private void Failure(Exception ex)
    {
        FailureHistory.Shared.Report(ex, "Édition", session.Snapshot.Path);
        Status.Text = ex.Message;
        Details.Visibility = Visibility.Visible;
    }

    /// <summary>Displays the shared error viewer.</summary>
    private void ShowFailure(object sender, RoutedEventArgs e) =>
        new StatusBar.FailureWindow(FailureHistory.Shared.Snapshot()) { Owner = this }.ShowDialog();
}
