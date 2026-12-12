using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Shows the recorded comparison portraits without substituting a person's current representative.</summary>
internal sealed class AmbiguityDialog : Window
{
    internal Guid? Candidate { get; private set; }
    internal bool Accept { get; private set; }
    internal CatalogOccurrenceSummary? OpenFace { get; private set; }

    /// <summary>Builds a bounded, read-only view of the target and the two leading identities.</summary>
    internal AmbiguityDialog(AmbiguityReview review, PeoplePortraitLoader portraits, IErrorPresenter errors)
    {
        Title = "Examiner les candidatures";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 740;
        Height = 670;
        var panel = new StackPanel { Margin = new Thickness(18) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        bool current = review.Target.AutomaticStatus == AutomaticFaceStatus.Ambiguous && review.Target.CanAssociate;
        string reason = review.Margin is { } margin && (margin == 0 || margin < review.RequiredMargin)
            ? $"Candidats trop proches · écart {margin:F5} · marge requise {review.RequiredMargin:F5}"
            : $"Similarité insuffisante avec la référence d’ancrage · admission {review.Admission:F5}";
        panel.Children.Add(new TextBlock { Text = current ? reason : "Évaluation historique · consultation seule\n" + reason,
            TextWrapping = TextWrapping.Wrap, FontSize = 16, FontWeight = FontWeights.SemiBold });
        var lifetime = new CancellationTokenSource();
        Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
        panel.Children.Add(Portrait(review.Target, "Visage à identifier", portraits, errors, lifetime.Token));
        foreach (var candidate in review.Candidates)
        {
            panel.Children.Add(new Separator());
            string label = candidate.Name ?? "Sans nom";
            label += $" · {candidate.Person.ToString("N")[^6..]}" + (candidate.State switch
            {
                PersonState.Unknown => " · Inconnue",
                PersonState.Deleted => " · Supprimée",
                _ => ""
            });
            panel.Children.Add(new TextBlock { Text = label, FontSize = 16, FontWeight = FontWeights.SemiBold });
            var strip = new WrapPanel();
            foreach (var reference in candidate.References)
            {
                string role = reference.Anchor ? "Ancrage" : "Référence";
                string score = reference.Cosine is { } value ? $"Cosinus {value:F5}" : "Cosinus non conservé";
                if (reference.Face is { } face)
                    strip.Children.Add(Portrait(face, $"{role} · {score}", portraits, errors, lifetime.Token));
                else strip.Children.Add(new TextBlock { Text = $"{role} indisponible · {reference.Occurrence:N}" });
            }
            panel.Children.Add(strip);
            if (!current) continue;
            var actions = new WrapPanel();
            foreach (bool accept in new[] { true, false })
            {
                var button = new Button { Content = accept ? "Confirmer cette personne" : "Rejeter cette candidature",
                    Margin = new Thickness(4), Padding = new Thickness(8, 4, 8, 4) };
                button.Click += (_, _) => { Candidate = candidate.Person; Accept = accept; DialogResult = true; };
                actions.Children.Add(button);
            }
            panel.Children.Add(actions);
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
