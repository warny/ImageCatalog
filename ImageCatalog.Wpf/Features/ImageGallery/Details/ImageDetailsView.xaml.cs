using System.Windows.Controls;
using System.Windows.Media;

namespace ImageCatalog.Wpf.Features.ImageGallery.Details;

/// <summary>Provides a recycling row presentation with an item-based scroll anchor.</summary>
public partial class ImageDetailsView : UserControl, IImagePresentation
{
    /// <summary>Initializes the details list.</summary>
    public ImageDetailsView() => InitializeComponent();

    /// <inheritdoc />
    public int FirstImageIndex
    {
        get
        {
            DetailsList.ApplyTemplate();
            return DetailsList.Template.FindName("PART_ScrollViewer", DetailsList) is ScrollViewer scroll
                ? (int)scroll.VerticalOffset : FindScrollOffset();
        }
    }

    /// <inheritdoc />
    public void ShowImage(int index)
    {
        if (DetailsList.Items.Count > 0) DetailsList.ScrollIntoView(DetailsList.Items[int.Clamp(index, 0, DetailsList.Items.Count - 1)]);
    }

    /// <summary>Resolves the scroll viewer for themes that do not name it as a template part.</summary>
    private int FindScrollOffset()
    {
        if (VisualTreeHelper.GetChildrenCount(DetailsList) == 0) return 0;
        var root = VisualTreeHelper.GetChild(DetailsList, 0);
        if (root is ScrollViewer viewer) return (int)viewer.VerticalOffset;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (VisualTreeHelper.GetChild(root, i) is ScrollViewer scroll) return (int)scroll.VerticalOffset;
        return 0;
    }
}
