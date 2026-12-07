using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Index;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Collects an explicit identity update before any catalog write.</summary>
internal sealed class PersonIdentityDialog : Window
{
    private readonly TextBox first = new();
    private readonly TextBox last = new();
    private readonly TextBox display = new();
    private readonly TextBox birth = new();
    private readonly TextBox notes = new() { AcceptsReturn = true, MinHeight = 75, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

    internal PersonIdentity Value => new(Field(first), Field(last), Field(display), Field(birth), Field(notes));

    internal PersonIdentityDialog(PersonIdentity values)
    {
        Title = "Fiche d’identité";
        Width = 430;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(16) };
        Add("Prénom", first, values.FirstName);
        Add("Nom", last, values.LastName);
        Add("Nom d’affichage", display, values.DisplayName);
        Add("Date de naissance (AAAA-MM-JJ)", birth, values.BirthDate);
        Add("Notes", notes, values.Notes);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var save = new Button { Content = "Enregistrer", IsDefault = true, Margin = new Thickness(0, 0, 5, 0) };
        save.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(save);
        buttons.Children.Add(new Button { Content = "Annuler", IsCancel = true });
        panel.Children.Add(buttons);
        Content = panel;
        return;

        void Add(string label, TextBox field, string? value)
        {
            panel.Children.Add(new Label { Content = label, Target = field });
            field.Text = value ?? "";
            panel.Children.Add(field);
        }
    }

    private static string? Field(TextBox input) => string.IsNullOrWhiteSpace(input.Text) ? null : input.Text.Trim();
}
