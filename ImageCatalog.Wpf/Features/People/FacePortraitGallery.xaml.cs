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

    public static readonly DependencyProperty PortraitTemplateProperty = DependencyProperty.Register(
        nameof(PortraitTemplate), typeof(DataTemplate), typeof(FacePortraitGallery));

    public DataTemplate? PortraitTemplate
    {
        get => (DataTemplate?)GetValue(PortraitTemplateProperty);
        set => SetValue(PortraitTemplateProperty, value);
    }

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
        var focused = SelectedFace?.Summary.FaceOccurrenceId;
        faces = value;
        selected.IntersectWith(faces.Select(face => face.Summary.FaceOccurrenceId));
        active = focused is { } id ? Array.FindIndex(faces.ToArray(), face => face.Summary.FaceOccurrenceId == id) : -1;
        anchor = active;
        LayoutRows();
        UpdateSelection();
    }

    private void ChangeSize(object sender, RoutedEventArgs e)
    {
        if (Rows is null || Zoom is null) return;
        int available = ColumnCount();
        if (available != columns || Zoom.Value != tileSize) LayoutRows();
    }

    private int ColumnCount() => Math.Max(1, (int)((Rows.ActualWidth - SystemParameters.VerticalScrollBarWidth - 4) / (Zoom.Value + 4)));

    private void LayoutRows()
    {
        if (Rows is null || Zoom is null) return;
        tileSize = Zoom.Value;
        columns = ColumnCount();
        tiles = faces.Select((face, index) => new Tile(face, index, tileSize, selected.Contains(face.Summary.FaceOccurrenceId))).ToArray();
        Rows.ItemsSource = tiles.Chunk(columns).ToArray();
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
        if (faces.Count == 0) return;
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
        public FaceRow Face { get; } = face;
        public int Index { get; } = index;
        public double Size { get; } = size;
        public string Hint => $"{Face.Summary.RelativePath}\n{Face.Label}";
        public string Status => Face.Summary.IsIgnored ? "Ignoré" : !Face.Summary.IsCurrent ? "Historique" :
            Face.Summary.PortraitAvailability == PortraitAvailability.Stored ? "" : "Portrait indisponible";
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
