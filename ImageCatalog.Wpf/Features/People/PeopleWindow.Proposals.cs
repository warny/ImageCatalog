using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Core;
using ImageCatalog.Index;

namespace ImageCatalog.Wpf.Features.People;

public partial class PeopleWindow
{
    /// <summary>Loads just the two supporting portraits and delegates approved edits to existing transactions.</summary>
    private async Task ShowProposalsAsync(PersonAnalysis analysis)
    {
        var token = lifetime.Token;
        var store = workspace.Store;
        for (int i = 0; i < analysis.Suggestions.Count && !token.IsCancellationRequested; i++)
        {
            var pair = analysis.Suggestions[i];
            var rows = await Task.Run(() => ((PersonEndpoint[])[pair.Left, pair.Right]).Select(endpoint =>
                store.ListOccurrences(new(ExactOccurrence: endpoint.Face)).SingleOrDefault()).ToArray(), token);
            if (rows[0] is not { } left || rows[1] is not { } right || !await Task.Run(() => store.IsAnalysisCurrent(analysis), token))
            {
                Status.Text = "Le catalogue a changé. Relancez la recherche.";
                return;
            }
            if (!catalog.CanRunRecognition || token.IsCancellationRequested) return;
            string Label(PersonEndpoint e) => $"{e.Name ?? "Anonyme"} ({e.Person.ToString("N")[..8]}) · " +
                $"{(e.Unknown ? "inconnue" : "visible")} · {e.Count} occurrences · {(e.Human ? "humaine" : "automatique")}";
            var panel = new StackPanel { Margin = new Thickness(16) };
            var dialog = new Window { Owner = this, Title = $"Suggestion {i + 1} / {analysis.Suggestions.Count}",
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 850, Height = 590,
                Content = new ScrollViewer { Content = panel } };
            var reason = pair.Correction ? "Autre identité mieux étayée" : "Meilleurs ancrages réciproques";
            panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text =
                $"{reason} · cosinus des portraits {pair.Score:F4} · meilleur score brut {pair.BestReferenceScore:F4}\n" +
                (pair.Correction ? "" : $"{pair.SupportingAnchors} paires solides · ") +
                (pair.Conflict ? "Attention, rejet humain connu" : "Aucun rejet contradictoire relevé") +
                $"\n1. {Label(pair.Left)}\n2. {Label(pair.Right)}" });
            var gallery = new FacePortraitGallery { Height = 355 };
            gallery.ConfigureImages(workspace.ValidationImages, new(FaceValidationMode.Faces));
            gallery.Sort.IsEnabled = false;
            gallery.SetPage([new FaceRow(left, "1"), new FaceRow(right, "2")]);
            CatalogOccurrenceSummary? open = null;
            gallery.PhotographRequested += () => { open = gallery.SelectedFace?.Summary; dialog.Close(); };
            dialog.Closed += (_, _) => gallery.CloseImages();
            panel.Children.Add(gallery);
            var buttons = new WrapPanel();
            panel.Children.Add(buttons);
            var accept = new Button { Content = pair.Correction ? "Associer à la personne 2…" : "Prévisualiser la fusion…", Margin = new Thickness(5) };
            accept.Click += (_, _) => dialog.DialogResult = true;
            if (pair.Conflict && !pair.Correction)
                panel.Children.Add(new TextBlock { Text = "Conflit humain · examinez les rejets dans la fiche avant toute fusion manuelle." });
            else buttons.Children.Add(accept);
            bool advance = false;
            if (i + 1 < analysis.Suggestions.Count)
            {
                var next = new Button { Content = "Suivante", Margin = new Thickness(5) };
                next.Click += (_, _) => { advance = true; dialog.Close(); };
                buttons.Children.Add(next);
            }
            buttons.Children.Add(new Button { Content = "Fermer", IsCancel = true, Margin = new Thickness(5) });
            if (dialog.ShowDialog() != true)
            {
                if (advance) continue;
                if (open != null) await ShowPhotoAsync(open.PhotographId, open.FaceOccurrenceId);
                return;
            }
            if (editing || !catalog.CanRunRecognition) return;
            editing = catalog.IsPeopleEditing = true;
            catalog.Refresh();
            RefreshEdits();
            try
            {
                if (!await Task.Run(() => store.IsAnalysisCurrent(analysis), token))
                {
                    Status.Text = "Suggestion périmée. Relancez la recherche.";
                    return;
                }
                if (!pair.Correction) await ReviewMergeAsync(pair.Left.Person, pair.Right.Person, reads.NavigationGeneration, analysis);
                else if (MessageBox.Show(this, "Transférer le premier visage et rejeter son ancienne identité pour ce visage ?",
                    "Associer à une personne", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
                {
                    await Task.Run(() => store.AcceptCorrection(analysis, pair, left, token), token);
                    await ReloadAsync();
                }
            }
            finally
            {
                editing = catalog.IsPeopleEditing = false;
                catalog.Refresh();
                RefreshEdits();
            }
            return;
        }
    }
}
