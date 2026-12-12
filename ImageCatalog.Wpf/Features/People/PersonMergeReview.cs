using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Core;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Shows the read-only merge preview and requires a decision for each real conflict.</summary>
internal sealed class PersonMergeReview : Window
{
    private readonly ComboBox birth = new(), notes = new(), portrait = new();
    private readonly CheckBox useSourceName = new() { Content = "Conserver le nom principal de la personne absorbée" };
    public bool Swap { get; private set; }
    public PersonMergeDecisions Decisions => new(Choice(birth), Choice(notes), Choice(portrait), useSourceName.IsChecked == true);

    /// <summary>Builds a review for the supplied ordered pair of identities.</summary>
    internal PersonMergeReview(PersonMergePreview preview)
    {
        Title = "Examiner la fusion";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 620;
        Height = 585;
        var panel = new StackPanel { Margin = new Thickness(16) };
        AddProfile(panel, preview.TargetState == PersonState.Unknown ? "Destination conservée comme inconnue" : "Destination conservée et visible", preview.Target);
        AddProfile(panel, "Personne absorbée", preview.Source);
        panel.Children.Add(new TextBlock
        {
            Text = $"{preview.SharedPhotos} photo(s) communes · {preview.DistinctPhotos} distinctes après fusion · " +
                $"{preview.RedundantWholePhotos} confirmation(s) redondante(s)",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 7)
        });
        if (preview.Source.PrimaryName is not null) panel.Children.Add(useSourceName);
        if (preview.BirthDateConflict) AddDecision(panel, birth, "Date de naissance", false);
        if (preview.NotesConflict) AddDecision(panel, notes, "Notes", true);
        if (preview.PortraitConflict) AddDecision(panel, portrait, "Portrait représentatif", false);
        var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var swap = new Button { Content = "Inverser source et destination", Margin = new Thickness(2) };
        swap.Click += (_, _) => { Swap = true; DialogResult = false; };
        var confirm = new Button { Content = "Confirmer la fusion", IsDefault = true, Margin = new Thickness(2) };
        confirm.Click += (_, _) =>
        {
            if ((preview.BirthDateConflict && Choice(birth) is null) || (preview.NotesConflict && Choice(notes) is null) ||
                (preview.PortraitConflict && Choice(portrait) is null))
                MessageBox.Show(this, "Choisissez une valeur pour chaque conflit.", Title);
            else DialogResult = true;
        };
        buttons.Children.Add(swap);
        buttons.Children.Add(confirm);
        buttons.Children.Add(new Button { Content = "Annuler", IsCancel = true, Margin = new Thickness(2) });
        panel.Children.Add(buttons);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    /// <summary>Displays explicit impact counts, personal data and existing name variants.</summary>
    private static void AddProfile(Panel panel, string title, PersonMergeProfile profile)
    {
        panel.Children.Add(new TextBlock { Text = $"{title} · {profile.PrimaryName ?? "Sans nom"}", FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = $"{profile.Photos} photo(s), {profile.Occurrences} occurrence(s), {profile.HistoricalAssociations} lien(s) historiques\n" +
                $"Noms : {string.Join(", ", profile.Names)}\nNaissance : {profile.BirthDate ?? "—"}\nNotes : {profile.Notes ?? "—"}",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        });
    }

    /// <summary>Offers source, destination and optional combination for one conflicting field.</summary>
    private static void AddDecision(Panel panel, ComboBox box, string field, bool combine)
    {
        box.Items.Add("Personne absorbée");
        box.Items.Add("Personne conservée");
        if (combine) box.Items.Add("Conserver les deux");
        panel.Children.Add(new Label { Content = field, Target = box });
        panel.Children.Add(box);
    }

    /// <summary>Returns the selected value, leaving an untouched conflict unresolved.</summary>
    private static PersonMergeChoice? Choice(ComboBox box) => box.SelectedIndex < 0 ? null : (PersonMergeChoice)box.SelectedIndex;
}
