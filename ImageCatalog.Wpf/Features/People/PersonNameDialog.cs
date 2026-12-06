using System.Windows;
using System.Windows.Controls;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Collects one explicitly entered name with keyboard confirmation.</summary>
internal sealed class PersonNameDialog : Window
{
    private readonly TextBox name = new() { MinWidth = 310 };
    public string Value => name.Text.Trim();

    /// <summary>Creates a modal input with an explicitly permitted anonymous option.</summary>
    internal PersonNameDialog(string title, bool optional, string? existing = null)
    {
        Title = title;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new Label { Content = optional ? "Nom (facultatif)" : "Nom", Target = name });
        name.Text = existing ?? "";
        panel.Children.Add(name);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var confirm = new Button { Content = "Valider", IsDefault = true, IsEnabled = optional || Value.Length != 0, Padding = new Thickness(10, 4, 10, 4) };
        name.TextChanged += (_, _) => confirm.IsEnabled = optional || Value.Length != 0;
        confirm.Click += (_, _) => DialogResult = true;
        actions.Children.Add(confirm);
        actions.Children.Add(new Button { Content = "Annuler", IsCancel = true, Margin = new Thickness(5, 0, 0, 0) });
        panel.Children.Add(actions);
        Content = panel;
        Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
    }
}
