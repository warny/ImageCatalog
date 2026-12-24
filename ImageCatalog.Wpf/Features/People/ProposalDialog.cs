using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Core;
using ImageCatalog.Index;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Compares the two portraits supporting one suggestion without writing to the catalog.</summary>
internal sealed class ProposalDialog : Window
{
    /// <summary>Whether the user asked for the following suggestion.</summary>
    internal bool Advance { get; private set; }

    /// <summary>The occurrence whose photograph must be shown.</summary>
    internal CatalogOccurrenceSummary? OpenFace { get; private set; }

    /// <summary>Builds the comparison of a suggestion.</summary>
    /// <param name="pair">The suggested identities.</param>
    /// <param name="left">The face supporting the first identity.</param>
    /// <param name="right">The face supporting the second identity.</param>
    /// <param name="number">The position of the suggestion, starting from one.</param>
    /// <param name="total">The number of suggestions.</param>
    /// <param name="images">The shared image cache of the window.</param>
    internal ProposalDialog(PersonProposal pair, CatalogOccurrenceSummary left, CatalogOccurrenceSummary right,
        int number, int total, PeopleValidationImages images)
    {
        Title = $"Suggestion {number} / {total}";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 850;
        Height = 590;
        var panel = new StackPanel { Margin = new Thickness(16) };
        Content = new ScrollViewer { Content = panel };
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = Describe(pair) });
        panel.Children.Add(CreateGallery(left, right, images));
        panel.Children.Add(CreateActions(pair, last: number == total));
        if (pair.Conflict && !pair.Correction)
            panel.Children.Add(new TextBlock { Text = "Conflit humain · examinez les rejets dans la fiche avant toute fusion manuelle." });
    }

    /// <summary>Shows the two supporting faces side by side.</summary>
    private FacePortraitGallery CreateGallery(CatalogOccurrenceSummary left, CatalogOccurrenceSummary right, PeopleValidationImages images)
    {
        var gallery = new FacePortraitGallery { Height = 355 };
        gallery.ConfigureImages(images, new(FaceValidationMode.Faces));
        gallery.Sort.IsEnabled = false;
        gallery.SetPage([new FaceRow(left, "1"), new FaceRow(right, "2")]);
        gallery.PhotographRequested += () =>
        {
            OpenFace = gallery.SelectedFace?.Summary;
            Close();
        };
        Closed += (_, _) => gallery.CloseImages();
        return gallery;
    }

    /// <summary>Offers the edit only without a contradicting human rejection.</summary>
    private WrapPanel CreateActions(PersonProposal pair, bool last)
    {
        var buttons = new WrapPanel();
        if (!pair.Conflict || pair.Correction)
        {
            var accept = new Button { Content = pair.Correction ? "Associer à la personne 2…" : "Prévisualiser la fusion…", Margin = new Thickness(5) };
            accept.Click += (_, _) => DialogResult = true;
            buttons.Children.Add(accept);
        }
        if (!last)
        {
            var next = new Button { Content = "Suivante", Margin = new Thickness(5) };
            next.Click += (_, _) => { Advance = true; Close(); };
            buttons.Children.Add(next);
        }
        buttons.Children.Add(new Button { Content = "Fermer", IsCancel = true, Margin = new Thickness(5) });
        return buttons;
    }

    /// <summary>Explains the evidence and both identities of a suggestion.</summary>
    private static string Describe(PersonProposal pair) =>
        $"{(pair.Correction ? "Autre identité mieux étayée" : "Meilleurs ancrages réciproques")} · " +
        $"cosinus des portraits {pair.Score:F4} · meilleur score brut {pair.BestReferenceScore:F4}\n" +
        (pair.Correction ? "" : $"{pair.SupportingAnchors} paires solides · ") +
        (pair.Conflict ? "Attention, rejet humain connu" : "Aucun rejet contradictoire relevé") +
        $"\n1. {Label(pair.Left)}\n2. {Label(pair.Right)}";

    /// <summary>Identifies one side of a suggestion.</summary>
    private static string Label(PersonEndpoint side) => $"{side.Name ?? "Anonyme"} ({side.Person.ToString("N")[..8]}) · " +
        $"{(side.Unknown ? "inconnue" : "visible")} · {side.Count} occurrences · {(side.Human ? "humaine" : "automatique")}";
}
