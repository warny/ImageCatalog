using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation.Autocomplete;

/// <summary>Displays completion candidates without taking focus from the path field.</summary>
public partial class DirectoryAutocompleteView : UserControl
{
    public event Action<DirectorySuggestion>? Completed;

    /// <summary>Creates the suggestions list.</summary>
    public DirectoryAutocompleteView() => InitializeComponent();

    /// <summary>Completes a clicked row before the popup can take keyboard focus.</summary>
    private void OnSuggestionClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(SuggestionsList, source) is ListBoxItem { DataContext: DirectorySuggestion item })
        {
            e.Handled = true;
            Completed?.Invoke(item);
        }
    }

    /// <summary>Brings keyboard-selected suggestions into view.</summary>
    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SuggestionsList.SelectedItem is { } item) SuggestionsList.ScrollIntoView(item);
    }
}
