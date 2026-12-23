using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Requests pixels only while a thumbnail tile is realized.</summary>
public partial class ThumbnailTile : UserControl
{
    private ImageThumbnailViewModel<BitmapSource>? current;

    public static readonly DependencyProperty PreviewHeightProperty = DependencyProperty.Register(
        nameof(PreviewHeight), typeof(double), typeof(ThumbnailTile), new PropertyMetadata(0d));

    public double PreviewHeight
    {
        get => (double)GetValue(PreviewHeightProperty);
        set => SetValue(PreviewHeightProperty, value);
    }

    /// <summary>Initializes the tile layout.</summary>
    public ThumbnailTile()
    {
        InitializeComponent();
        Focusable = true;
        PreviewMouseDown += (_, _) => Focus();
        KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.M && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control &&
                current?.EditMetadata is { } open)
            {
                e.Handled = true;
                open(current.FullPath);
            }
        };
    }

    /// <summary>Loads the image for a newly realized tile.</summary>
    private void OnLoaded(object sender, RoutedEventArgs e) => Attach(DataContext as ImageThumbnailViewModel<BitmapSource>);

    /// <summary>Releases the image when virtualization removes the tile.</summary>
    private void OnUnloaded(object sender, RoutedEventArgs e) => Attach(null);

    /// <summary>Updates the request when an existing tile is recycled.</summary>
    private void OnContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsLoaded) Attach(e.NewValue as ImageThumbnailViewModel<BitmapSource>);
    }

    /// <summary>Transfers the tile from its previous model to the new one.</summary>
    private void Attach(ImageThumbnailViewModel<BitmapSource>? next)
    {
        if (ReferenceEquals(current, next)) return;
        current?.Unrealize();
        current = next;
        ContextMenu = null;
        if (next?.EditPeople is { } edit)
        {
            var command = new MenuItem { Header = "Gérer les personnes de cette photo…" };
            command.Click += (_, _) => edit(next.FullPath);
            ContextMenu = new ContextMenu();
            ContextMenu.Items.Add(command);
        }
        if (next?.EditMetadata is { } open)
        {
            ContextMenu ??= new ContextMenu();
            var item = new MenuItem { Header = "Modifier les métadonnées…", InputGestureText = "Ctrl+M" };
            item.Click += (_, _) => open(next.FullPath);
            ContextMenu.Items.Insert(0, item);
        }
        current?.Realize();
    }
}
