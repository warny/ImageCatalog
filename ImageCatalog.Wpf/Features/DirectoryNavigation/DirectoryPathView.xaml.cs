using System.Windows.Controls;
using System.Windows.Input;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Autocomplete;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation;

/// <summary>Displays the bound directory navigation controls.</summary>
public partial class DirectoryPathView : UserControl
{
    /// <summary>Initializes the directory navigation controls.</summary>
    public DirectoryPathView() => InitializeComponent();

    /// <summary>Consumes Enter before it can activate a different command through WPF routing.</summary>
    private void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (!e.IsRepeat && DataContext is DirectoryPathViewModel entry) entry.Validate.Execute(null);
            PathBox.CaretIndex = PathBox.Text.Length;
            return;
        }
        if (DataContext is not DirectoryPathViewModel path) return;
        if (e.Key == Key.Escape && (path.Autocomplete.IsOpen || path.Autocomplete.HasPendingSearch))
        {
            e.Handled = true;
            path.Autocomplete.Close();
        }
        else if (e.Key is Key.Down or Key.Up && path.Autocomplete.IsOpen)
        {
            e.Handled = true;
            path.Autocomplete.Move(e.Key == Key.Down ? 1 : -1);
        }
        else if (e.Key == Key.Tab && e.KeyboardDevice.Modifiers == ModifierKeys.None && path.Autocomplete.Selected is { } selected)
        {
            e.Handled = true;
            OnCompleted(selected);
        }
    }

    /// <summary>Dismisses suggestions when keyboard focus leaves the address field.</summary>
    private void OnPathLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (DataContext is DirectoryPathViewModel path) path.Autocomplete.Close();
    }

    /// <summary>Inserts the suggestion and positions the caret for a deeper path.</summary>
    private void OnCompleted(DirectorySuggestion suggestion)
    {
        if (DataContext is not DirectoryPathViewModel path) return;
        path.Complete(suggestion);
        PathBox.CaretIndex = PathBox.Text.Length;
    }
}
