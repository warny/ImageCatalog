using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Core;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Edits one name variant and its optional validity interval.</summary>
internal sealed class PersonNameVariantDialog : Window
{
    private readonly TextBox display = new();
    private readonly TextBox from = new();
    private readonly TextBox to = new();
    private readonly ComboBox kind = new() { DisplayMemberPath = "Label", SelectedValuePath = "Value" };

    internal (string Display, PersonNameType Kind, string? From, string? To) Value =>
        (display.Text.Trim(), (PersonNameType)kind.SelectedValue, Date(from), Date(to));

    internal PersonNameVariantDialog(CatalogPersonName? name)
    {
        Title = name is null ? "Ajouter un nom" : "Modifier le nom";
        Width = 390;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(14) };
        kind.ItemsSource = new[]
        {
            new NameKind("Ancien nom", PersonNameType.Former), new NameKind("Alias", PersonNameType.Alias),
            new NameKind("Surnom", PersonNameType.Nickname), new NameKind("Variante orthographique", PersonNameType.SpellingVariant)
        };
        kind.SelectedValue = name?.NameType ?? PersonNameType.Alias;
        display.Text = name?.DisplayName ?? "";
        from.Text = name?.ValidFrom ?? "";
        to.Text = name?.ValidTo ?? "";
        Add("Nom d’affichage", display);
        Add("Type", kind);
        Add("Valide depuis (AAAA-MM-JJ)", from);
        Add("Valide jusqu’au (AAAA-MM-JJ)", to);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var save = new Button { Content = "Enregistrer", IsDefault = true, Margin = new Thickness(0, 0, 5, 0), IsEnabled = display.Text.Trim().Length != 0 };
        display.TextChanged += (_, _) => save.IsEnabled = display.Text.Trim().Length != 0;
        save.Click += (_, _) => DialogResult = true;
        actions.Children.Add(save);
        actions.Children.Add(new Button { Content = "Annuler", IsCancel = true });
        panel.Children.Add(actions);
        Content = panel;
        return;

        void Add(string label, Control field)
        {
            panel.Children.Add(new Label { Content = label, Target = field });
            panel.Children.Add(field);
        }
    }

    private static string? Date(TextBox field) => string.IsNullOrWhiteSpace(field.Text) ? null : field.Text.Trim();
    private sealed record NameKind(string Label, PersonNameType Value);
}
