using System.Windows.Controls;
using System.Windows.Input;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation;

/// <summary>Displays the bound directory navigation controls.</summary>
public partial class DirectoryPathView : UserControl
{
    /// <summary>Initializes the directory navigation controls.</summary>
    public DirectoryPathView() => InitializeComponent();

    /// <summary>Consumes Enter before it can activate a different command through WPF routing.</summary>
    private void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (!e.IsRepeat && DataContext is DirectoryPathViewModel path) path.Validate.Execute(null);
    }
}
