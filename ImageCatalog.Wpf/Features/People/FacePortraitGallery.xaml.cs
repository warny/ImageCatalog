using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Virtualizes square portrait rows while retaining selection by stable occurrence ID.</summary>
public partial class FacePortraitGallery : UserControl
{
    private IReadOnlyList<FaceRow> faces = [];
    private Tile[] tiles = [];
    private readonly HashSet<Guid> selected = [];
    private int columns;
    private double tileSize;
    private int anchor = -1;
    private int active = -1;

    internal int Count => faces.Count;
    internal FaceRow? SelectedFace => active >= 0 && active < faces.Count && selected.Contains(faces[active].Summary.FaceOccurrenceId)
        ? faces[active] : SelectedFaces.FirstOrDefault();
    internal IEnumerable<FaceRow> SelectedFaces => faces.Where(face => selected.Contains(face.Summary.FaceOccurrenceId));
    public event Action? SelectionUpdated;
    public event Action? PhotographRequested;

    public FacePortraitGallery()
    {
        InitializeComponent();
        UpdateSelection();
    }

    internal void SetPage(IReadOnlyList<FaceRow> value)
    {
        retiredOccurrences.Clear();
        var focused = SelectedFace?.Summary.FaceOccurrenceId;
        Guid? anchorId = anchor >= 0 && anchor < faces.Count ? faces[anchor].Summary.FaceOccurrenceId : null;
        bool samePage = faces.Select(face => face.Summary.FaceOccurrenceId)
            .SequenceEqual(value.Select(face => face.Summary.FaceOccurrenceId));
        faces = value;
        selected.IntersectWith(faces.Select(face => face.Summary.FaceOccurrenceId));
        var page = faces.ToArray();
        active = focused is { } id ? Array.FindIndex(page, face => face.Summary.FaceOccurrenceId == id) : -1;
        anchor = anchorId is { } start ? Array.FindIndex(page, face => face.Summary.FaceOccurrenceId == start) : active;
        if (samePage)
        {
            for (int i = 0; i < tiles.Length; i++)
            {
                var old = tiles[i].Face;
                tiles[i].ReplaceFace(faces[i]);
                if (old.Summary.ValidationSource != faces[i].Summary.ValidationSource || old.Summary.HasPortrait != faces[i].Summary.HasPortrait)
                    ReloadOccurrence(faces[i].Summary.FaceOccurrenceId);
            }
        }
        else LayoutRows();
        ReloadRetiredVisuals();
        UpdateSelection();
    }

    /// <summary>Updates the virtualized grid and persists independent tile sizing.</summary>
    private void ChangeSize(object sender, RoutedEventArgs e)
    {
        if (Rows is null || Zoom is null) return;
        int available = ColumnCount();
        if (available != columns || Zoom.Value != tileSize) LayoutRows();
        if (ReferenceEquals(sender, Zoom)) PublishPreferences();
    }

    private int ColumnCount() => Math.Max(1, (int)((Rows.ActualWidth - SystemParameters.VerticalScrollBarWidth - 4) / (Zoom.Value + 4)));

    private void LayoutRows()
    {
        if (Rows is null || Zoom is null) return;
        var scroll = FindScroll(Rows);
        double previous = scroll?.VerticalOffset ?? 0;
        int first = columns > 0 && tileSize > 0 ? (int)(previous / (tileSize + 4)) * columns : 0;
        double within = tileSize > 0 ? previous % (tileSize + 4) : 0;
        tileSize = Zoom.Value;
        columns = ColumnCount();
        tiles = faces.Select((face, index) => new Tile(face, index, tileSize, selected.Contains(face.Summary.FaceOccurrenceId))).ToArray();
        Rows.ItemsSource = tiles.Chunk(columns).ToArray();
        if (scroll is not null && first < tiles.Length)
            scroll.ScrollToVerticalOffset(first / columns * (tileSize + 4) + within);
    }

    /// <summary>Finds the scrolling surface of the existing virtualizing list.</summary>
    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        if (root is ScrollViewer scroll) return scroll;
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScroll(System.Windows.Media.VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }

    private void Pick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Tile tile }) Select(tile.Index, Keyboard.Modifiers);
    }

    private void Open(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Tile tile }) return;
        Select(tile.Index, ModifierKeys.None);
        PhotographRequested?.Invoke();
        e.Handled = true;
    }

    private void Navigate(object sender, KeyEventArgs e)
    {
        if (!Rows.IsKeyboardFocusWithin || faces.Count == 0) return;
        if (e.Key == Key.A && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            selected.UnionWith(faces.Select(face => face.Summary.FaceOccurrenceId));
            UpdateSelection();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter && SelectedFace is not null)
        {
            PhotographRequested?.Invoke();
            e.Handled = true;
            return;
        }
        int index = Math.Max(0, active);
        int next = e.Key switch
        {
            Key.Left => index - 1,
            Key.Right => index + 1,
            Key.Up => index - columns,
            Key.Down => index + columns,
            Key.Home => 0,
            Key.End => faces.Count - 1,
            _ => -1 - faces.Count
        };
        if (next == -1 - faces.Count) return;
        Select(Math.Clamp(next, 0, faces.Count - 1), Keyboard.Modifiers);
        Rows.ScrollIntoView(Rows.Items[active / columns]);
        e.Handled = true;
    }

    /// <summary>Rejects recycled tiles and retains the other selected occurrences on a contextual click.</summary>
    internal bool SelectContext(object? data, bool keyboard)
    {
        if (data is not Tile tile || tile.Index >= tiles.Length || tiles[tile.Index] != tile) return false;
        if (keyboard && SelectedFace is not null) return true;
        if (!selected.Contains(tile.Face.Summary.FaceOccurrenceId)) Select(tile.Index, ModifierKeys.None);
        else { active = tile.Index; SelectionUpdated?.Invoke(); }
        return true;
    }

    private void Select(int index, ModifierKeys modifiers)
    {
        var id = faces[index].Summary.FaceOccurrenceId;
        if (modifiers.HasFlag(ModifierKeys.Shift) && anchor >= 0)
        {
            if (!modifiers.HasFlag(ModifierKeys.Control)) selected.Clear();
            for (int i = Math.Min(anchor, index); i <= Math.Max(anchor, index); i++)
                selected.Add(faces[i].Summary.FaceOccurrenceId);
        }
        else
        {
            if (!modifiers.HasFlag(ModifierKeys.Control)) selected.Clear();
            if (!selected.Add(id)) selected.Remove(id);
            anchor = index;
        }
        active = index;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        foreach (var tile in tiles) tile.IsSelected = selected.Contains(tile.Face.Summary.FaceOccurrenceId);
        SelectionCount.Text = $"{selected.Count} sur {faces.Count} · Ctrl+A sélectionne cette page";
        SelectionUpdated?.Invoke();
    }

    private sealed class Tile(FaceRow face, int index, double size, bool isSelected) : ViewModel
    {
        private bool selected = isSelected;
        public FaceRow Face { get; private set; } = face;

        /// <summary>Updates labels without reloading related pixels when source metadata stayed equal.</summary>
        public void ReplaceFace(FaceRow value)
        {
            Face = value;
            Notify(nameof(Face));
            Notify(nameof(Hint));
            Notify(nameof(ReviewBadge));
            Notify(nameof(PortraitBackground));
        }
        public int Index { get; } = index;
        public double Size { get; } = size;
        public string Hint => $"{Face.Summary.RelativePath}\n{Face.Label}";
        public string PortraitBackground => ValidationPresentation.PortraitBackground(Face.Summary);
        public string ReviewBadge => ValidationPresentation.Badge(Face.Summary);
        public bool IsSelected
        {
            get => selected;
            set
            {
                if (selected == value) return;
                selected = value;
                Notify(nameof(IsSelected));
            }
        }
    }
}
