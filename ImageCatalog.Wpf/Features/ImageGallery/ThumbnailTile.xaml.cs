using System.Windows;
using System.Windows.Controls;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Requests pixels only while a thumbnail tile is realized.</summary>
public partial class ThumbnailTile : UserControl
{
    private ImageThumbnailViewModel? current;

    /// <summary>Initializes the tile layout.</summary>
    public ThumbnailTile() => InitializeComponent();

    /// <summary>Loads the image for a newly realized tile.</summary>
    private void OnLoaded(object sender, RoutedEventArgs e) => Attach(DataContext as ImageThumbnailViewModel);

    /// <summary>Releases the image when virtualization removes the tile.</summary>
    private void OnUnloaded(object sender, RoutedEventArgs e) => Attach(null);

    /// <summary>Updates the request when an existing tile is recycled.</summary>
    private void OnContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsLoaded) Attach(e.NewValue as ImageThumbnailViewModel);
    }

    /// <summary>Transfers the tile from its previous model to the new one.</summary>
    private void Attach(ImageThumbnailViewModel? next)
    {
        if (ReferenceEquals(current, next)) return;
        current?.Release();
        current = next;
        if (current is not null) _ = current.LoadAsync();
    }
}
