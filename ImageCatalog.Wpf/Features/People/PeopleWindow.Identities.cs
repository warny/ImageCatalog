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
            "delete" => PersonState.Deleted,
            _ => PersonState.Active
        };
        var message = operation switch
        {
            "delete" => $"Retirer {review.Links} lien(s) sur {review.Photos} photo(s) ? Les visages seront libérés. Une réaffectation peut empêcher la restauration.",
            "undelete" => "Restaurer la personne, son classement et les liens encore compatibles ? En cas de conflit, aucune modification ne sera faite.",
            "unknown" => "Masquer cette personne dans le répertoire courant ? Ses liens et ses références de reconnaissance seront conservés.",
            _ => "Réintégrer cette personne dans le répertoire courant ?"
        };
        if (MessageBox.Show(this, message, new PersonRow(person).Label, MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes || !EditNavigationIsCurrent(navigation)) return;
        await Task.Run(() => workspace.Store.ChangePersonState(review, next, token), token);
        if (!EditNavigationIsCurrent(navigation)) return;
        ClearDirectorySelection();
        peopleOffset = 0;
        await ReloadAsync();
    }

    /// <summary>Displays saved comparisons and revalidates the chosen pair inside the transaction.</summary>
    private async Task ReviewCandidatesAsync(CatalogOccurrenceSummary face, long navigation)
    {
        var token = lifetime.Token;
        var review = await Task.Run(() => workspace.Store.ReadAmbiguity(face.FaceOccurrenceId), token);
        if (!EditNavigationIsCurrent(navigation)) return;
        var dialog = new AmbiguityDialog(review, workspace.Portraits, errors) { Owner = this };
        if (dialog.ShowDialog() != true || !EditNavigationIsCurrent(navigation)) return;
        if (dialog.OpenFace is { } selected)
        {
            await ShowPhotoAsync(selected.PhotographId, selected.FaceOccurrenceId);
            return;
        }
        if (dialog.Candidate is not { } person) return;
        bool accept = dialog.Accept;
        await Task.Run(() => workspace.Store.ResolveAmbiguity(review, person, accept, token), token);
        if (EditNavigationIsCurrent(navigation)) await ReloadAsync();
    }
}
