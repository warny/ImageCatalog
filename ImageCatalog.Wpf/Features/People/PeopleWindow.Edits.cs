using System.Windows;
using ImageCatalog.Core;
using ImageCatalog.Index;

namespace ImageCatalog.Wpf.Features.People;

public partial class PeopleWindow
{
    /// <summary>Checks an operation against the connected catalog and the visible selection.</summary>
    private bool CanEdit(string operation)
    {
        if (!catalog.CanRunRecognition || catalog.Connection.FaceCatalog?.Store.CatalogId != workspace.Store.CatalogId) return false;
        if (operation != "create" && (publishing || !reads.SelectionIsCurrent)) return false;
        var identity = (People.SelectedItem as PersonRow)?.Summary;
        bool personSelected = identity is not null;
        return operation switch
        {
            "create" => true,
            "rename" or "identity" or "merge" or "merge-history" or "alias" or "clear-portrait" => personSelected,
            "promote" or "remove-name" or "edit-alias" => VisibleTab == WorkspaceTab.Names && Names.SelectedItem is CatalogPersonName { IsPrimary: false },
            "whole" => VisibleTab == WorkspaceTab.Viewer && photo.HasValue && viewedContentVersion.HasValue && personSelected,
            "photo-dissociate" or "photo-reassign" => VisibleTab == WorkspaceTab.Viewer && PhotoAssociations.SelectedItems.Count > 0 &&
                PhotoAssociations.SelectedItems.Cast<AssociationRow>().All(row => row.Association.Expectation?.PhotographId == photo && photo.HasValue),
            _ => PeopleActions.Allows(operation, identity?.State, identity?.PersonId, VisibleFaces().Select(face => face.Summary).ToArray())
        };
    }

    /// <summary>Lists the faces selected in the visible gallery or viewer.</summary>
    private IEnumerable<FaceRow> VisibleFaces() => VisibleTab switch
    {
        WorkspaceTab.Faces => Faces.SelectedFaces,
        WorkspaceTab.Viewer => ViewerFaces.SelectedItems.OfType<FaceRow>(),
        _ => []
    };

    /// <summary>Holds the shared editing state for the whole duration of an edit.</summary>
    private async Task ExecuteEditAsync(string operation)
    {
        if (!CanEdit(operation)) return;
        editing = true;
        catalog.IsPeopleEditing = true;
        catalog.Refresh();
        RefreshEdits();
        try { await EditAsync(operation); }
        catch (Exception error) when (!lifetime.IsCancellationRequested && error is System.IO.IOException or InvalidOperationException)
        {
            await ReloadAsync();
            Status.Text = error.Message;
            throw;
        }
        finally
        {
            editing = false;
            catalog.IsPeopleEditing = false;
            catalog.Refresh();
            RefreshEdits();
        }
    }

    /// <summary>Snapshots the dialog on its dispatcher before scheduling the transactional catalog write.</summary>
    internal static Task CommitMergeAsync(CatalogStore store, PersonMergePreview preview, PersonMergeReview dialog,
        CancellationToken token)
    {
        dialog.VerifyAccess();
        var decisions = dialog.Decisions;
        return Task.Run(() => store.MergePeople(preview, decisions, token), token);
    }

    /// <summary>Obtains a preview before any dialog and revalidates it when the user confirms.</summary>
    private async Task ReviewMergeAsync(Guid source, Guid destination, long navigation, PersonAnalysis? analysis = null)
    {
        var token = lifetime.Token;
        while (!token.IsCancellationRequested)
        {
            var preview = await Task.Run(() => analysis == null ? workspace.Store.PreviewPersonMerge(source, destination)
                : workspace.Store.PreviewConsolidation(analysis, source, destination), token);
            if (!EditNavigationIsCurrent(navigation)) return;
            var dialog = new PersonMergeReview(preview) { Owner = this };
            if (dialog.ShowDialog() == true && EditNavigationIsCurrent(navigation))
            {
                await CommitMergeAsync(workspace.Store, preview, dialog, token);
                if (!EditNavigationIsCurrent(navigation)) return;
                person = new(destination, preview.Target.PrimaryName, null, 0);
                await ReloadAsync();
                return;
            }
            if (!dialog.Swap) return;
            (source, destination) = (destination, source);
        }
    }

    /// <summary>Shows the latest journal entry and offers guarded undo for a merge.</summary>
    private async Task ShowHistoryAsync(Guid identity, long navigation)
    {
        var entries = await Task.Run(() => workspace.Store.PersonOperations(identity), lifetime.Token);
        if (!EditNavigationIsCurrent(navigation)) return;
        if (entries.Count == 0) { Status.Text = "Aucune fusion ou scission enregistrée."; return; }
        var latest = entries[0];
        string history = string.Join("\n", entries.Take(12).Select(entry =>
            $"{new DateTime(entry.CreatedUtc, DateTimeKind.Utc).ToLocalTime():g} · {(entry.IsSplit ? "Scission" : "Fusion")} · " +
            $"{entry.SourcePersonId.ToString("N")[^6..]} → {entry.TargetPersonId.ToString("N")[^6..]}" +
            (entry.IsUndone ? " · Annulée" : "")));
        if (!latest.IsSplit && !latest.IsUndone && MessageBox.Show(this, history + "\n\nAnnuler exactement la dernière fusion ?",
            "Historique", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes && EditNavigationIsCurrent(navigation))
        {
            var token = lifetime.Token;
            await Task.Run(() => workspace.Store.UndoPersonMerge(latest.OperationId, token), token);
            await ReloadAsync();
        }
        else if (latest.IsSplit || latest.IsUndone) MessageBox.Show(this, history, "Historique");
    }

    /// <summary>Checks that an awaited preview or confirmation still refers to the same navigation.</summary>
    private bool EditNavigationIsCurrent(long generation) =>
        !lifetime.IsCancellationRequested && reads.SelectionIsCurrent && reads.NavigationGeneration == generation;

    /// <summary>Captures the visible selections before any await or dialog.</summary>
    private PeopleEdit CaptureEdit(string operation)
    {
        // Link operations observe only the selected associations, even if unrelated viewer faces are selected.
        bool photoLinks = operation.StartsWith("photo-", StringComparison.Ordinal);
        var selected = photoLinks ? [] : VisibleFaces().Select(row => row.Summary).ToArray();
        var links = (photoLinks
            ? PhotoAssociations.SelectedItems.OfType<AssociationRow>().Select(row => row.Association.Expectation)
            : selected.Select(face => face.Expectation)).OfType<PersonAssociationExpectation>().ToArray();
        return new(operation, reads.NavigationGeneration, selected, links, (People.SelectedItem as PersonRow)?.Summary,
            Names.SelectedItem as CatalogPersonName, photo, viewedContentVersion);
    }

    /// <summary>Dispatches a validated editor action with confirmation for destructive and bulk operations.</summary>
    private async Task EditAsync(string operation)
    {
        var edit = CaptureEdit(operation);
        if (RunDedicatedEdit(edit) is { } dedicated)
        {
            await dedicated;
            return;
        }
        if (operation is "attach" or "photo-reassign" or "merge")
        {
            if (ChooseTarget(edit) is not { } targeted) return;
            edit = targeted;
        }
        if (operation == "merge" && edit is { Owner: { } source, Target: { } destination })
        {
            await ReviewMergeAsync(source, destination, edit.Navigation);
            return;
        }
        if (edit.LacksSelection) { Status.Text = "Sélectionnez au moins un élément compatible."; return; }
        if (operation == "rename" && edit.Owner is { } renamed)
        {
            if (await ObserveNameAsync(edit, renamed) is not { } observed) return;
            edit = edit with { ObservedIdentity = observed };
        }
        if (operation is "create" or "create-attach" or "split" or "rename")
        {
            var input = new PersonNameDialog("Nom de la personne", operation != "rename", edit.ObservedIdentity?.DisplayName) { Owner = this };
            if (input.ShowDialog() != true) return;
            edit = edit with { Text = input.Value };
        }
        if (operation != "create" && !EditNavigationIsCurrent(edit.Navigation)) return;
        await SubmitAsync(edit);
    }

    /// <summary>Starts an operation that owns its dialogs and transaction.</summary>
    /// <returns>Null for an operation that follows the common submission.</returns>
    private Task? RunDedicatedEdit(PeopleEdit edit) => edit.Operation switch
    {
        "candidates" => NavigateAsync(WorkspaceTab.Faces, FaceCategory.Candidates),
        "veto" => CorrectVetoAsync(edit.Selected.Single(), edit.Navigation),
        "review" => ReviewCandidatesAsync(edit.Selected.Single(), edit.Navigation),
        "unknown" or "visible" or "delete" when edit.Person is { } chosen => ChangeLifecycleAsync(chosen, edit.Operation, edit.Navigation),
        "alias" or "edit-alias" when edit.Owner is { } owner => EditNameVariantAsync(edit, owner),
        "identity" when edit.Owner is { } owner => EditIdentityAsync(owner, edit.Navigation),
        "merge-history" when edit.Owner is { } owner => ShowHistoryAsync(owner, edit.Navigation),
        _ => null
    };

    /// <summary>Asks for the destination of an association, a reassignment or a merge.</summary>
    private PeopleEdit? ChooseTarget(PeopleEdit edit)
    {
        bool merge = edit.Operation == "merge";
        if (merge && edit.Owner is null) { Status.Text = "Sélectionnez la personne source."; return null; }
        if (edit.LacksSelection) { Status.Text = "Sélectionnez des éléments à associer."; return null; }
        var picker = new PersonPicker(workspace.Store, workspace.Portraits,
            merge ? "Choisir la destination de la fusion" : "Choisir une personne", merge ? edit.Owner : null, errors) { Owner = this };
        if (picker.ShowDialog() != true || !EditNavigationIsCurrent(edit.Navigation)) return null;
        return edit with { Target = picker.SelectedPerson, TargetLabel = picker.SelectedLabel };
    }

    /// <summary>Adds or modifies a secondary name.</summary>
    private async Task EditNameVariantAsync(PeopleEdit edit, Guid owner)
    {
        var original = edit.Operation == "edit-alias" ? edit.Name : null;
        var dialog = new PersonNameVariantDialog(original) { Owner = this };
        if (dialog.ShowDialog() != true || !EditNavigationIsCurrent(edit.Navigation)) return;
        var value = dialog.Value;
        var token = lifetime.Token;
        await Task.Run(() => workspace.Store.SaveNameVariant(owner, original, value.Display,
            value.Kind, value.From, value.To, token), token);
        await ReloadAsync();
    }

    /// <summary>Edits the identity observed before the dialog was opened.</summary>
    private async Task EditIdentityAsync(Guid owner, long navigation)
    {
        var token = lifetime.Token;
        var observed = await Task.Run(() => workspace.Store.ReadPersonIdentity(owner), token);
        if (!EditNavigationIsCurrent(navigation)) return;
        var dialog = new PersonIdentityDialog(observed) { Owner = this };
        if (dialog.ShowDialog() != true || !EditNavigationIsCurrent(navigation)) return;
        var values = dialog.Value;
        await Task.Run(() => workspace.Store.SavePersonIdentity(owner, observed, values, token), token);
        await ReloadAsync();
    }

    /// <summary>Requires the displayed primary name to be the stored one before renaming.</summary>
    private async Task<PersonIdentity?> ObserveNameAsync(PeopleEdit edit, Guid owner)
    {
        var token = lifetime.Token;
        var observed = await Task.Run(() => workspace.Store.ReadPersonIdentity(owner), token);
        if (!EditNavigationIsCurrent(edit.Navigation)) return null;
        if (observed.DisplayName == edit.Person?.PrimaryName) return observed;
        await ReloadAsync();
        Status.Text = "Le nom principal a changé. Vérifiez la personne puis relancez le renommage.";
        return null;
    }

    /// <summary>Prepares, confirms and writes an edit whose choices are complete.</summary>
    private async Task SubmitAsync(PeopleEdit edit)
    {
        if (edit.Operation == "confirm-auto")
        {
            await Task.Run(() => workspace.Store.ConfirmAutomaticFaces(edit.Selected, lifetime.Token), lifetime.Token);
            await ReloadAsync();
            return;
        }
        if (edit.Operation == "repair-portrait" && edit.Faces is [var face])
        {
            await Task.Run(() => workspace.Store.RepairPortraitAsync(face, new ImageCatalog.Faces.FacePreviewExtractor(), lifetime.Token), lifetime.Token);
            return;
        }
        var changes = workspace.PrepareEdit(edit, lifetime.Token);
        if (changes is null) { Status.Text = "Complétez la sélection et choisissez une personne si nécessaire."; return; }
        if (edit.RequiresConfirmation && MessageBox.Show(this, edit.DescribeImpact(), "Confirmer la modification",
            MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        if (edit.Operation != "create" && !EditNavigationIsCurrent(edit.Navigation)) return;
        await WriteAsync(edit, changes);
    }

    /// <summary>Runs the transaction with the workspace disabled and selects any resulting person.</summary>
    private async Task WriteAsync(PeopleEdit edit, Func<Guid?> changes)
    {
        reads.Cancel();
        Workspace.IsEnabled = false;
        try
        {
            var result = await Task.Run(changes, lifetime.Token);
            if (lifetime.IsCancellationRequested) return;
            if (result is { } personId && reads.NavigationGeneration == edit.Navigation) person = new(personId, edit.Text, null, 0);
            foreach (var request in portraits.Values.ToArray()) request.Cancel();
            await ReloadAsync();
        }
        finally { Workspace.IsEnabled = true; }
    }
}
