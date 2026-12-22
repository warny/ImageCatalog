using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.StatusBar;

/// <summary>Displays the bound status and opens the diagnostic attached to the clicked notification.</summary>
public partial class StatusBarView : UserControl
{
    /// <summary>Initializes the controls defined in XAML.</summary>
    public StatusBarView() => InitializeComponent();
    private ConversationWindow? conversation;

    /// <summary>Reuses the modeless viewer and follows the current session.</summary>
    private void OpenConversation(object sender, RoutedEventArgs args)
    {
        if (conversation != null) { conversation.WindowState = WindowState.Normal; conversation.Activate(); return; }
        conversation = new ConversationWindow(() => (DataContext as StatusBarViewModel)?.History) { DataContext = DataContext, Owner = Window.GetWindow(this) };
        conversation.Closed += (_, _) => conversation = null;
        conversation.Show();
    }

    /// <summary>Freezes the selected history entry before opening a non-modal local viewer.</summary>
    private void OpenDetails(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || (button.Tag ?? button.DataContext) is not FailureDetails selected) return;
        var history = FailureHistory.Shared.Snapshot().Prepend(selected).Distinct().ToArray();
        new FailureWindow(history) { Owner = Window.GetWindow(this) }.Show();
    }
}

/// <summary>Provides selection, copy and keyboard access to complete local exception snapshots.</summary>
internal sealed class FailureWindow : Window
{
    /// <summary>Builds a resizable viewer without holding an exception or an active operation.</summary>
    internal FailureWindow(FailureDetails[] entries)
    {
        Title = "Détails de l’erreur";
        Width = 850;
        Height = 560;
        MinWidth = 480;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new DockPanel { Margin = new Thickness(14) };
        var recent = new ComboBox { ItemsSource = entries, Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(recent, Dock.Top);
        layout.Children.Add(recent);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(actions, Dock.Bottom);
        layout.Children.Add(actions);
        var detail = new TextBox
        {
            IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        layout.Children.Add(detail);
        recent.SelectionChanged += (_, _) =>
        {
            if (recent.SelectedItem is FailureDetails row) detail.Text = row.Details;
            detail.ScrollToHome();
        };
        recent.SelectedIndex = 0;
        var copy = new Button { Content = "Copier tous les détails", Margin = new Thickness(6), Padding = new Thickness(10, 4, 10, 4) };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(detail.Text); }
            catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show(this, "Presse-papiers indisponible."); }
        };
        var close = new Button { Content = "Fermer", Margin = new Thickness(6), Padding = copy.Padding };
        close.Click += (_, _) => Close();
        KeyDown += (_, args) => { if (args.Key == Key.Escape) Close(); };
        actions.Children.Add(copy);
        actions.Children.Add(close);
        Content = layout;
    }
}
