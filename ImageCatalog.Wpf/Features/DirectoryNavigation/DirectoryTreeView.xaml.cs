using System.Windows;
using System.Windows.Controls;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation;

/// <summary>Displays the bound directory navigation controls.</summary>
public partial class DirectoryTreeView : UserControl
{
    /// <summary>Initializes the directory navigation controls.</summary>
    public DirectoryTreeView() => InitializeComponent();

    /// <summary>Scrolls the selected tree item into view without changing keyboard focus.</summary>
    private void OnTreeItemSelected(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem item) item.BringIntoView();
    }
}
