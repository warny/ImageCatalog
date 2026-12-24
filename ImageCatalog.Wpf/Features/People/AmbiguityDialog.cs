using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Shows the recorded comparison portraits without substituting a person's current representative.</summary>
internal sealed class AmbiguityDialog : Window
{
    private readonly AmbiguityReview review;
    private readonly PeopleWorkspace workspace;
    private readonly IErrorPresenter errors;
    private readonly CancellationToken token;
    private readonly ScrollViewer viewer;
    private readonly PersonFaceBrowser browser;

    internal Guid? CorrectRejection { get; private set; }
    internal Guid? Candidate { get; private set; }
    internal bool Other { get; private set; }
    internal bool Create { get; private set; }
    internal bool Accept { get; private set; }
    internal CatalogOccurrenceSummary? OpenFace { get; private set; }

    /// <summary>Builds a bounded, read-only view of the target and the two leading identities.</summary>
    internal AmbiguityDialog(AmbiguityReview review, PeopleWorkspace workspace, IErrorPresenter errors)
    {
        this.review = review;
        this.workspace = workspace;
        this.errors = errors;
        var lifetime = new CancellationTokenSource();
        token = lifetime.Token;
        Title = "Examiner les candidatures";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 970;
        Height = 670;
        var panel = new StackPanel { Margin = new Thickness(18) };
        Content = viewer = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(new TextBlock
        {
            Text = AmbiguityPresentation.Summarize(review), TextWrapping = TextWrapping.Wrap, FontSize = 14
        });
        var evidence = ListEvidence();
        var gallery = CreateGallery(evidence);
        panel.Children.Add(gallery);
        browser = new PersonFaceBrowser(workspace, gallery, evidence, viewer.ScrollToHome, errors, token);
        panel.Children.Add(browser);
        Closed += (_, _) =>
        {
            gallery.CloseImages();
            lifetime.Cancel();
            lifetime.Dispose();
        };
        if (review.Target.CanAssociate) panel.Children.Add(CreateAlternatives());
        foreach (var candidate in review.Candidates)
        {
            panel.Children.Add(new Separator());
            panel.Children.Add(CreateCard(candidate));
        }
        panel.Children.Add(new Button { Content = "Fermer", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right });
    }

    /// <summary>Collects the target followed by each distinct reference still available.</summary>
    private FaceRow[] ListEvidence() => review.Candidates.SelectMany(candidate => candidate.References).Select(reference => reference.Face)
        .OfType<CatalogOccurrenceSummary>().Prepend(review.Target).DistinctBy(face => face.FaceOccurrenceId)
        .Select(face => new FaceRow(face, face == review.Target ? "Cible" : face.PersonName ?? "Référence")).ToArray();

    /// <summary>Shows the compared faces in their recorded order.</summary>
    private FacePortraitGallery CreateGallery(FaceRow[] evidence)
    {
        var gallery = new FacePortraitGallery { Height = 355 };
        gallery.ConfigureImages(workspace.ValidationImages, new(FaceValidationMode.Faces));
        gallery.Sort.IsEnabled = false;
        gallery.SetPage(evidence);
        gallery.PhotographRequested += () =>
        {
            if (gallery.SelectedFace is { } row) Open(row.Summary);
        };
        return gallery;
    }

    /// <summary>Offers the associations that ignore the recorded candidates.</summary>
    private WrapPanel CreateAlternatives()
    {
        var alternatives = new WrapPanel();
        var other = new Button { Content = "Choisir une autre personne", Margin = new Thickness(4) };
        var create = new Button { Content = "Créer une personne sans nom et associer", Margin = new Thickness(4) };
        other.Click += (_, _) => { Other = true; DialogResult = true; };
        create.Click += (_, _) => { Create = true; DialogResult = true; };
        alternatives.Children.Add(other);
        alternatives.Children.Add(create);
        return alternatives;
    }

    /// <summary>Presents one candidate with its references, consultation commands and decisions.</summary>
    private StackPanel CreateCard(AmbiguousCandidate candidate)
    {
        string label = AmbiguityPresentation.Label(candidate);
        var menu = new ContextMenu();
        var card = new StackPanel { Focusable = true, ContextMenu = menu, Background = System.Windows.Media.Brushes.Transparent };
        System.Windows.Automation.AutomationProperties.SetName(card, label);
        card.Children.Add(new TextBlock { Text = label, FontSize = 16, FontWeight = FontWeights.SemiBold });
        var strip = CreateReferences(candidate);
        if (candidate.ActiveId is { } active) AddConsultation(menu, strip, active, label);
        menu.Items.Add(new MenuItem { Header = "Consulter les références exactes", Command = browser.Back });
        if (candidate.Rejected && candidate.ActiveId is Guid owner)
            menu.Items.Add(new MenuItem { Header = "Corriger un rejet", Command = new Command(() =>
            {
                CorrectRejection = owner;
                DialogResult = true;
            }) });
        card.Children.Add(strip);
        if (candidate.ActiveId == candidate.Person && !candidate.Rejected && review.CanResolve)
            card.Children.Add(CreateDecisions(menu, candidate.Person));
        return card;
    }

    /// <summary>Lines up the current portrait, outside the comparison, and the recorded references.</summary>
    private WrapPanel CreateReferences(AmbiguousCandidate candidate)
    {
        var strip = new WrapPanel();
        if (candidate.Portrait is { } representative)
        {
            var image = new Image { Width = 100, Height = 100, ToolTip = "Portrait représentatif actuel, hors comparaison" };
            var identity = new StackPanel();
            identity.Children.Add(image);
            identity.Children.Add(new TextBlock { Text = "Portrait actuel" });
            strip.Children.Add(identity);
            LoadPortrait(representative, bitmap => image.Source = bitmap);
        }
        foreach (var reference in candidate.References)
        {
            string role = AmbiguityPresentation.DescribeRole(reference);
            if (reference.Face is { } face)
                strip.Children.Add(CreatePortrait(face, $"{role} · {AmbiguityPresentation.DescribeScore(reference)}"));
            else strip.Children.Add(new TextBlock { Text = $"{role} indisponible · {reference.Occurrence:N}" });
        }
        return strip;
    }

    /// <summary>Adds the read-only commands of a candidate that still leads to an active person.</summary>
    private void AddConsultation(ContextMenu menu, WrapPanel strip, Guid active, string label)
    {
        var browse = new Button { Content = "Voir les visages de cette personne", Margin = new Thickness(5) };
        browse.Command = new Command(() =>
        {
            browser.Show(active, label);
            viewer.ScrollToHome();
        });
        menu.Items.Add(new MenuItem { Header = "Consulter la personne", Command = new Command(
            () => PeopleWindow.ShowIdentityAsync(this, workspace, active), errors: errors) });
        menu.Items.Add(new MenuItem { Header = browse.Content, Command = browse.Command });
        strip.Children.Add(browse);
    }

    /// <summary>Offers the confirmation and the rejection of an admissible candidate.</summary>
    private WrapPanel CreateDecisions(ContextMenu menu, Guid person)
    {
        var actions = new WrapPanel();
        foreach (bool accept in new[] { true, false })
        {
            var button = new Button { Content = accept ? "Confirmer cette personne" : "Rejeter cette candidature",
                Margin = new Thickness(4), Padding = new Thickness(8, 4, 8, 4) };
            button.Command = new Command(() => { Candidate = person; Accept = accept; DialogResult = true; });
            menu.Items.Add(new MenuItem { Header = button.Content, Command = button.Command });
            actions.Children.Add(button);
        }
        return actions;
    }

    /// <summary>Loads just the frozen SQLite portrait and provides navigation to its precise occurrence.</summary>
    private Button CreatePortrait(CatalogOccurrenceSummary face, string title)
    {
        var panel = new StackPanel();
        var image = new Image { Width = 108, Height = 108 };
        var caption = new TextBlock { Text = $"{title}\n{face.RelativePath} · {face.FaceOccurrenceId.ToString("N")[^6..]}",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 285 };
        panel.Children.Add(image);
        panel.Children.Add(caption);
        var button = new Button { Content = panel, Margin = new Thickness(4), ToolTip = "Ouvrir cette occurrence" };
        button.Click += (_, _) => Open(face);
        LoadPortrait(face.FaceOccurrenceId, bitmap =>
        {
            image.Source = bitmap;
            if (bitmap is null) caption.Text += "\nPortrait absent";
        });
        return button;
    }

    /// <summary>Reads a stored portrait and publishes it only while the dialog is open.</summary>
    private void LoadPortrait(Guid occurrence, Action<System.Windows.Media.ImageSource?> publish) => UiTasks.Start(async () =>
    {
        try
        {
            var bitmap = await workspace.Portraits.ReadAsync(occurrence, token);
            if (!token.IsCancellationRequested) publish(bitmap);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }, errors);

    /// <summary>Closes the dialog to show the photograph of an exact occurrence.</summary>
    private void Open(CatalogOccurrenceSummary face)
    {
        OpenFace = face;
        DialogResult = true;
    }
}
