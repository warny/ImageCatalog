using System.Windows;
using ImageCatalog.Core;

namespace ImageCatalog.Wpf.Features.People;

public partial class PeopleWindow
{
    /// <summary>Confirms lifecycle impact on the dispatcher and writes only the reviewed version.</summary>
    private async Task ChangeLifecycleAsync(CatalogPersonSummary person, string operation, long navigation)
    {
        var token = lifetime.Token;
        var review = await Task.Run(() => workspace.Store.ReviewPersonState(person.PersonId), token);
        if (!EditNavigationIsCurrent(navigation) || review.State != person.State) return;
        var next = operation switch
        {
            "unknown" => PersonState.Unknown,
            _ => PersonState.Active
        };
        var message = operation switch
        {
            "delete" => $"Supprimer définitivement {review.Name ?? person.PersonId.ToString()} et {review.Redirects} identité(s) absorbée(s) ?\n" +
                $"{review.Links} lien(s) sur {review.Photos} photo(s), dont {review.Confirmed} validé(s) humainement.\n" +
                "Les photographies, visages, portraits et embeddings seront conservés. Les visages libérés pourront former de nouvelles identités.\n" +
                "Cette suppression est irréversible. Pour masquer la personne, le classement comme inconnue est réversible.",
            "unknown" => "Masquer cette personne dans le répertoire courant ? Ses liens et ses références de reconnaissance seront conservés.",
            _ => "Réintégrer cette personne dans le répertoire courant ?"
        };
        if (MessageBox.Show(this, message, new PersonRow(person).Label, MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes || !EditNavigationIsCurrent(navigation)) return;
        if (operation == "delete") await Task.Run(() => workspace.Store.DeletePerson(review, token), token);
        else await Task.Run(() => workspace.Store.ChangePersonState(review, next, token), token);
        if (!EditNavigationIsCurrent(navigation)) return;
        ClearDirectorySelection();
        peopleOffset = 0;
        await ReloadAsync();
    }

    /// <summary>Offers each durable rejection independently, including those from previous evaluations.</summary>
    private async Task CorrectVetoAsync(CatalogOccurrenceSummary face, long navigation, Guid? active = null)
    {
        var token = lifetime.Token;
        var entries = await Task.Run(() => workspace.Store.ListRejections(face.FaceOccurrenceId, active), token);
        if (!EditNavigationIsCurrent(navigation)) return;
        if (entries.Count == 0) { Status.Text = "Aucun rejet enregistré pour ce visage."; return; }
        foreach (var item in entries)
        {
            var result = MessageBox.Show(this, $"Lever le rejet de {item.Name ?? "Sans nom"} ({item.Person}) pour {face.RelativePath} ?\n" +
                "Aucune attribution immédiate. Non passe au rejet suivant.", "Corriger un rejet", MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question, MessageBoxResult.Cancel);
            if (result == MessageBoxResult.Cancel || !EditNavigationIsCurrent(navigation)) return;
            if (result != MessageBoxResult.Yes) continue;
            await Task.Run(() => workspace.Store.WithdrawRejection(item, token, active), token);
            if (EditNavigationIsCurrent(navigation)) await ReloadAsync();
            return;
        }
    }

    private AmbiguityDialog? activeComparison;

    /// <summary>Displays saved comparisons and revalidates the chosen pair inside the transaction.</summary>
    private async Task ReviewCandidatesAsync(CatalogOccurrenceSummary face, long navigation)
    {
        var token = lifetime.Token;
        var review = await Task.Run(() => workspace.Store.ReadAmbiguity(face.FaceOccurrenceId), token);
        if (!EditNavigationIsCurrent(navigation)) return;
        var dialog = new AmbiguityDialog(review, workspace, errors) { Owner = this };
        activeComparison = dialog;
        try { if (dialog.ShowDialog() != true || !EditNavigationIsCurrent(navigation)) return; }
        finally { activeComparison = null; }
        if (dialog.CorrectRejection is Guid candidate)
        {
            await CorrectVetoAsync(face, navigation, candidate);
            return;
        }
        if (dialog.OpenFace is { } selected)
        {
            await ShowPhotoAsync(selected.PhotographId, selected.FaceOccurrenceId);
            return;
        }
        if (dialog.Other || dialog.Create)
        {
            if (dialog.Other)
            {
                var picker = new PersonPicker(workspace.Store, workspace.Portraits, "Choisir une personne", null, errors) { Owner = this };
                if (picker.ShowDialog() != true || picker.SelectedPerson is not { } target || !EditNavigationIsCurrent(navigation)) return;
                await Task.Run(() => workspace.Store.AssignFaces(target, [review.Target], token), token);
            }
            else await Task.Run(() => workspace.Store.CreatePersonWithFaces(null, [review.Target.FaceOccurrenceId], [review.Target], token), token);
            if (EditNavigationIsCurrent(navigation)) await ReloadAsync();
            return;
        }
        if (dialog.Candidate is not { } person) return;
        bool accept = dialog.Accept;
        await Task.Run(() => workspace.Store.ResolveAmbiguity(review, person, accept, token), token);
        if (!EditNavigationIsCurrent(navigation)) return;
        if (!accept && review.Candidates.Any(c => c.Person != person && c.ActiveId == c.Person && !c.Rejected))
        {
            // Reopen from a fresh read so the next decision has its own optimistic token.
            await ReviewCandidatesAsync(face, navigation);
        }
        if (EditNavigationIsCurrent(navigation)) await ReloadAsync();
    }
}
