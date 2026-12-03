using System.Windows;
using System.Windows.Controls;

namespace ImageCatalog.Wpf.Features.ImageMetadata;

/// <summary>Shares the same metadata presentation and visibility lifecycle between tooltips and detail rows.</summary>
public partial class ImageMetadataView : UserControl
{
    private ImageMetadataViewModel? current;

    /// <summary>Initializes the metadata presentation.</summary>
    public ImageMetadataView() => InitializeComponent();

    /// <summary>Attaches the current photo when the visual is realized.</summary>
    private void OnLoaded(object sender, RoutedEventArgs e) => Attach(DataContext as ImageMetadataViewModel);

    /// <summary>Releases the visible consumer when the tooltip or row closes.</summary>
    private void OnUnloaded(object sender, RoutedEventArgs e) => Attach(null);

    /// <summary>Transfers a recycled visual to its new photo model.</summary>
    private void OnContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsLoaded) Attach(e.NewValue as ImageMetadataViewModel);
    }

    /// <summary>Changes visible consumer ownership without issuing duplicate requests.</summary>
    private void Attach(ImageMetadataViewModel? next)
    {
        if (ReferenceEquals(current, next)) return;
        current?.Unrealize();
        current = next;
        current?.Realize();
    }
}
