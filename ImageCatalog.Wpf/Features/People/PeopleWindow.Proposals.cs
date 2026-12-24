using System.Windows;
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
            var dialog = new ProposalDialog(pair, left, right, i + 1, analysis.Suggestions.Count, workspace.ValidationImages) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                await AcceptProposalAsync(analysis, pair, left, token);
                return;
            }
            if (dialog.Advance) continue;
            if (dialog.OpenFace is { } open) await ShowPhotoAsync(open.PhotographId, open.FaceOccurrenceId);
            return;
        }
    }

    /// <summary>Holds the shared editing state while an approved suggestion is revalidated and applied.</summary>
    private async Task AcceptProposalAsync(PersonAnalysis analysis, PersonProposal pair, CatalogOccurrenceSummary face, CancellationToken token)
    {
        if (editing || !catalog.CanRunRecognition) return;
        editing = catalog.IsPeopleEditing = true;
        catalog.Refresh();
        RefreshEdits();
        try
        {
            if (!await Task.Run(() => workspace.Store.IsAnalysisCurrent(analysis), token))
            {
                Status.Text = "Suggestion périmée. Relancez la recherche.";
                return;
            }
            if (!pair.Correction) await ReviewMergeAsync(pair.Left.Person, pair.Right.Person, reads.NavigationGeneration, analysis);
            else if (MessageBox.Show(this, "Transférer le premier visage et rejeter son ancienne identité pour ce visage ?",
                "Associer à une personne", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
            {
                await Task.Run(() => workspace.Store.AcceptCorrection(analysis, pair, face, token), token);
                await ReloadAsync();
            }
        }
        finally
        {
            editing = catalog.IsPeopleEditing = false;
            catalog.Refresh();
            RefreshEdits();
        }
    }
}
