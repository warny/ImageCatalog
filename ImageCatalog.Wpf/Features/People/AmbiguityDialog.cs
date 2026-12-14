using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Shows the recorded comparison portraits without substituting a person's current representative.</summary>
internal sealed class AmbiguityDialog : Window
{
    internal Guid? CorrectRejection { get; private set; }
    internal Guid? Candidate { get; private set; }
    internal bool Other { get; private set; }
    internal bool Create { get; private set; }
    internal bool Accept { get; private set; }
    internal CatalogOccurrenceSummary? OpenFace { get; private set; }

    /// <summary>Builds a bounded, read-only view of the target and the two leading identities.</summary>
    internal AmbiguityDialog(AmbiguityReview review, PeopleWorkspace workspace, IErrorPresenter errors)
    {
        Title = "Examiner les candidatures";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 970;
        Height = 670;
        var panel = new StackPanel { Margin = new Thickness(18) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        bool current = review.CanResolve;
        bool exhausted = review.ManualReview && review.Target.CanAssociate &&
            !review.Candidates.Any(c => c.Person == c.ActiveId && !c.Rejected);
        string diagnostic = review.CandidatesRemoved
            ? "Preuve historique incomplète · une ou plusieurs candidatures ont été supprimées."
            : review.Invalidated ? "Preuve historique invalidée par la perte d’une référence."
            : !review.Current ? "Évaluation historique · validité automatique non établie." : "";
        string comparison = review.Current ? "Écart" : "Écart historique entre les candidats d’origine";
        List<string> reasons = [];
        if (review.Causes.HasFlag(AmbiguityCause.Margin)) reasons.Add("Marge insuffisante");
        if (review.Causes.HasFlag(AmbiguityCause.Tie)) reasons.Add("Égalité");
        if (review.Causes.HasFlag(AmbiguityCause.Anchor)) reasons.Add("Ancrage insuffisant");
        if (review.Causes.HasFlag(AmbiguityCause.Unavailable)) reasons.Add("Références indisponibles");
        if (reasons.Count == 0) reasons.Add("Motif historique indisponible");
        panel.Children.Add(new TextBlock
        {
            Text = (review.Current ? "Dernière évaluation" : exhausted ? "Aucune candidature admissible · visage libre" :
                review.ManualReview && current ? "Examen manuel · preuve historique" : "Évaluation historique") +
                $" · {review.EvaluatedUtc:u} · {string.Join(" · ", reasons)}\n" +
                (diagnostic.Length == 0 ? "" : diagnostic + "\n") +
                $"Politique v{review.PolicyVersion} · admission {review.Admission:F5} · marge requise {review.RequiredMargin:F5} · " +
                $"{comparison} {review.Margin?.ToString("F5") ?? "indisponible"}\nFournisseur {review.Provider} · génération {review.Generation}\n" +
                $"Cible {review.Target.RelativePath} · détection {review.Target.Confidence:P0} · {ValidationPresentation.Badge(review.Target)}",
            TextWrapping = TextWrapping.Wrap, FontSize = 14
        });
        var gallery = new FacePortraitGallery { Height = 355 };
        gallery.ConfigureImages(workspace.ValidationImages, new(FaceValidationMode.Faces));
        gallery.Sort.IsEnabled = false;
        var evidence = review.Candidates.SelectMany(c => c.References).Select(r => r.Face)
            .OfType<CatalogOccurrenceSummary>().Prepend(review.Target).DistinctBy(f => f.FaceOccurrenceId)
            .Select(f => new FaceRow(f, f == review.Target ? "Cible" : f.PersonName ?? "Référence")).ToArray();
        gallery.SetPage(evidence);
        gallery.PhotographRequested += () =>
        {
            if (gallery.SelectedFace is not { } row) return;
            OpenFace = row.Summary;
            DialogResult = true;
        };
        panel.Children.Add(gallery);
        Closed += (_, _) => gallery.CloseImages();
        var portraits = workspace.Portraits;
        var lifetime = new CancellationTokenSource();
        var pages = new WrapPanel();
        var back = new Button { Content = "Revenir aux références" };
        var previous = new Button { Content = "Précédente" };
        var next = new Button { Content = "Suivante" };
        var scope = new TextBlock { Margin = new Thickness(6) };
        foreach (var control in new Control[] { back, previous, next }) pages.Children.Add(control);
        pages.Children.Add(scope);
        pages.Visibility = Visibility.Collapsed;
        panel.Children.Add(pages);
        int generation = 0, offset = 0;
        Guid person = default;
        string heading = "";
        const int size = 40;
        void Browse(int start)
        {
            int request = ++generation;
            Guid owner = person;
            var ct = lifetime.Token;
            UiTasks.Start(async () =>
            {
                var rows = await Task.Run(() => workspace.Store.ListOccurrences(new(PersonId: owner, Offset: start, Limit: size + 1)), ct);
                if (ct.IsCancellationRequested || generation != request) return;
                offset = start;
                pages.Visibility = Visibility.Visible;
                previous.IsEnabled = start > 0;
                next.IsEnabled = rows.Count > size;
                scope.Text = $"{heading} · page {1 + start / size}";
                gallery.SetPage(rows.Take(size).Select(f => new FaceRow(f, heading)).ToArray());
            }, errors);
        }
        previous.Click += (_, _) => Browse(offset - size);
        next.Click += (_, _) => Browse(offset + size);
        back.Command = new Command(() =>
        {
            generation++;
            pages.Visibility = Visibility.Collapsed;
            gallery.SetPage(evidence);
            (Content as ScrollViewer)?.ScrollToHome();
        });
        Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
        if (review.Target.CanAssociate)
        {
            var alternatives = new WrapPanel();
            var other = new Button { Content = "Choisir une autre personne", Margin = new Thickness(4) };
            var create = new Button { Content = "Créer une personne sans nom et associer", Margin = new Thickness(4) };
            other.Click += (_, _) => { Other = true; DialogResult = true; };
            create.Click += (_, _) => { Create = true; DialogResult = true; };
            alternatives.Children.Add(other);
            alternatives.Children.Add(create);
            panel.Children.Add(alternatives);
        }
        foreach (var candidate in review.Candidates)
        {
            panel.Children.Add(new Separator());
            string label = candidate.Name ?? "Sans nom";
            label += $" · {candidate.Person.ToString("N")[^6..]}" + (candidate.State switch
            {
                PersonState.Unknown => " · Inconnue",
                _ => ""
            });
            if (candidate.Rank is { } rank) label = $"Rang {rank} · " + label;
            if (candidate.ActiveId is { } redirect && redirect != candidate.Person) label += $" → {redirect:N}";
            if (candidate.Rejected) label += " · Rejetée";
            var menu = new ContextMenu();
            var card = new StackPanel { Focusable = true, ContextMenu = menu, Background = System.Windows.Media.Brushes.Transparent };
            System.Windows.Automation.AutomationProperties.SetName(card, label);
            panel.Children.Add(card);
            card.Children.Add(new TextBlock { Text = label, FontSize = 16, FontWeight = FontWeights.SemiBold });
            var strip = new WrapPanel();
            if (candidate.Portrait is { } representative)
            {
                var image = new Image { Width = 100, Height = 100, ToolTip = "Portrait représentatif actuel, hors comparaison" };
                var identity = new StackPanel();
                identity.Children.Add(image);
                identity.Children.Add(new TextBlock { Text = "Portrait actuel" });
                strip.Children.Add(identity);
                var token = lifetime.Token;
                UiTasks.Start(async () =>
                {
                    try
                    {
                        var bitmap = await portraits.ReadAsync(representative, token);
                        if (!token.IsCancellationRequested) image.Source = bitmap;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                }, errors);
            }
            foreach (var reference in candidate.References)
            {
                string role = reference.Anchor ? "Ancrage" : "Référence";
                if (reference.Best == true) role += " · Meilleure";
                if (!reference.Current) role += " · Historique";
                string score = reference.Cosine is { } value ? $"Cosinus {value:F5}" : "Score historique indisponible";
                if (reference.Face is { } face)
                    strip.Children.Add(Portrait(face, $"{role} · {score}", portraits, errors, lifetime.Token));
                else strip.Children.Add(new TextBlock { Text = $"{role} indisponible · {reference.Occurrence:N}" });
            }
            if (candidate.ActiveId is { } active)
            {
                var browse = new Button { Content = "Voir les visages de cette personne", Margin = new Thickness(5) };
                browse.Command = new Command(() =>
                {
                    person = active;
                    heading = label;
                    Browse(0);
                    (Content as ScrollViewer)?.ScrollToHome();
                });
                menu.Items.Add(new MenuItem { Header = "Consulter la personne", Command = new Command(
                    () => PeopleWindow.ShowIdentityAsync(this, workspace, active), errors: errors) });
                menu.Items.Add(new MenuItem { Header = browse.Content, Command = browse.Command });
                strip.Children.Add(browse);
            }
            menu.Items.Add(new MenuItem { Header = "Consulter les références exactes", Command = back.Command });
            if (candidate.Rejected && candidate.ActiveId is Guid owner)
                menu.Items.Add(new MenuItem { Header = "Corriger un rejet", Command = new Command(() =>
                {
                    CorrectRejection = owner;
                    DialogResult = true;
                }) });
            card.Children.Add(strip);
            if (candidate.ActiveId != candidate.Person || candidate.Rejected || !current) continue;
            var actions = new WrapPanel();
            foreach (bool accept in new[] { true, false })
            {
                var button = new Button { Content = accept ? "Confirmer cette personne" : "Rejeter cette candidature",
                    Margin = new Thickness(4), Padding = new Thickness(8, 4, 8, 4) };
                button.Command = new Command(() => { Candidate = candidate.Person; Accept = accept; DialogResult = true; });
                menu.Items.Add(new MenuItem { Header = button.Content, Command = button.Command });
                actions.Children.Add(button);
            }
            card.Children.Add(actions);
        }
        panel.Children.Add(new Button { Content = "Fermer", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right });
    }

    /// <summary>Loads just the frozen SQLite portrait and provides navigation to its precise occurrence.</summary>
    private Button Portrait(CatalogOccurrenceSummary face, string title, PeoplePortraitLoader portraits, IErrorPresenter errors,
        CancellationToken token)
    {
        var panel = new StackPanel();
        var image = new Image { Width = 108, Height = 108 };
        var caption = new TextBlock { Text = $"{title}\n{face.RelativePath} · {face.FaceOccurrenceId.ToString("N")[^6..]}",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 285 };
        panel.Children.Add(image);
        panel.Children.Add(caption);
        var button = new Button { Content = panel, Margin = new Thickness(4), ToolTip = "Ouvrir cette occurrence" };
        button.Click += (_, _) => { OpenFace = face; DialogResult = true; };
        UiTasks.Start(async () =>
        {
            try
            {
                var bitmap = await portraits.ReadAsync(face.FaceOccurrenceId, token);
                if (token.IsCancellationRequested) return;
                image.Source = bitmap;
                if (bitmap is null) caption.Text += "\nPortrait absent";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }, errors);
        return button;
    }
}
