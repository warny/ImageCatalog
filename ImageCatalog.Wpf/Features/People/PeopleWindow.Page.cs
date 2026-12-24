using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

public partial class PeopleWindow
{
    /// <summary>Freezes the filters and pages read outside the dispatcher.</summary>
    private sealed record PageRequest(Guid? Owner, FaceCategory Category, WorkspaceTab Tab, Guid? Photo, Guid? RequestedFace,
        PersonState? State, bool? Named, string Search, CatalogOccurrenceQuery Occurrences, int PeopleOffset, long Cursor, bool IncludeHistorical);

    /// <summary>Captures filters on the dispatcher and publishes only the latest asynchronous page.</summary>
    private async Task ReloadAsync()
    {
        RetireMenu();
        if (lifetime.IsCancellationRequested) return;
        long generation = technicalGeneration;
        using var request = reads.Begin(lifetime.Token);
        var page = CapturePage();
        Status.Text = "Chargement…";
        try
        {
            var result = await Task.Run(() => workspace.ReadPage(page.Search, page.Named, page.PeopleOffset, page.Owner,
                page.Category is FaceCategory.Person or FaceCategory.Candidates, page.Occurrences, page.Cursor, page.Photo, PageSize,
                page.IncludeHistorical, (int)page.Tab, request.Token, page.State), request.Token);
            if (!reads.IsCurrent(request) || generation != technicalGeneration) return;
            publishing = true;
            try
            {
                PublishDirectory(page, result);
                PublishPhotos(result);
                PublishViewer(page, result);
                nextPhotoCursor = result.NextCursor;
                ScopeTitle.Text = DescribeScope(page, result);
                Status.Text = $"{result.Faces.Count} visage(s) sur cette page";
                reads.Publish(request);
            }
            finally
            {
                publishing = false;
                RefreshEdits();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { reads.Finish(request); }
    }

    /// <summary>Reads every control that defines the current page.</summary>
    private PageRequest CapturePage()
    {
        var owner = person?.PersonId;
        var tab = VisibleTab;
        var chosenPhoto = tab == WorkspaceTab.Viewer ? photo : null;
        var requestedFace = chosenPhoto.HasValue ? focusedViewerOccurrence : null;
        bool anonymous = category == FaceCategory.Anonymous;
        var occurrences = new CatalogOccurrenceQuery(chosenPhoto, category == FaceCategory.Person ? owner : null,
            HistoryFilter.SelectedIndex == 2 ? null : HistoryFilter.SelectedIndex == 0,
            anonymous ? true : null, IgnoredFilter.SelectedIndex == 2 ? null : IgnoredFilter.SelectedIndex == 1,
            faceOffset, PageSize, (RootFilter.SelectedItem as RootRow)?.Id,
            string.IsNullOrWhiteSpace(FileFilter.Text) ? null : FileFilter.Text.Trim(),
            VerificationPending: anonymous && HistoryFilter.SelectedIndex == 0 && IgnoredFilter.SelectedIndex == 0 ? false : null,
            FromDate: FormatDate(CapturedFrom.SelectedDate), ToDate: FormatDate(CapturedTo.SelectedDate),
            Sort: Faces.OccurrenceOrder, FocusedOccurrence: requestedFace ?? (ViewerFaces.SelectedItem as FaceRow)?.Summary.FaceOccurrenceId,
            CandidatePerson: category == FaceCategory.Candidates ? owner : null, AmbiguousOnly: category == FaceCategory.Ambiguous);
        return new(owner, category, tab, chosenPhoto, requestedFace,
            StateFilter.SelectedIndex == 2 ? null : (PersonState)StateFilter.SelectedIndex,
            NamesFilter.SelectedIndex == 0 ? null : NamesFilter.SelectedIndex == 1, PersonSearch.Text,
            occurrences, peopleOffset, photoCursors[^1], HistoricalPhotos.IsChecked == true);
    }

    /// <summary>Formats a date filter as stored in the catalog.</summary>
    private static string? FormatDate(DateTime? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Publishes the directory, the faces of the page and the names, keeping their selections.</summary>
    private void PublishDirectory(PageRequest page, PeoplePage result)
    {
        People.ItemsSource = result.People;
        People.SelectedItem = result.People.FirstOrDefault(row => row.Summary.PersonId == page.Owner);
        person = (People.SelectedItem as PersonRow)?.Summary;
        ActivePortrait.Content = People.SelectedItem;
        ActivePerson.Text = person is null ? "Aucune personne sélectionnée" :
            $"{new PersonRow(person).Label} · {person.PhotographCount} photo(s) courante(s) · {person.HistoricalPhotographCount} historique(s) · {person.OccurrenceCount} visage(s) · {person.FragileAssociations} fragile(s) · {person.AssociationsToReview} à réexaminer · {person.Candidacies} candidature(s), historique inclus";
        if (page.Tab == WorkspaceTab.Faces) Faces.SetPage(result.Faces);
        Guid? selectedName = (Names.SelectedItem as CatalogPersonName)?.PersonNameId;
        Names.ItemsSource = result.Names;
        Names.SelectedItem = result.Names.FirstOrDefault(name => name.PersonNameId == selectedName);
    }

    /// <summary>Publishes the associated photographs and keeps the selected one when it is still listed.</summary>
    private void PublishPhotos(PeoplePage result)
    {
        var photoSelection = selectedPhoto?.Location.PhotographId;
        photoPage = result.Photos;
        Photos.ItemsSource = photoPage;
        SetSelectedPhoto(photoPage.FirstOrDefault(row => row.Location.PhotographId == photoSelection));
        Photos.SelectedItem = selectedPhoto;
        ChangePhotoLayout(this, new RoutedEventArgs());
    }

    /// <summary>Publishes the displayed photograph with its links and regions, honoring a pending navigation target.</summary>
    private void PublishViewer(PageRequest page, PeoplePage result)
    {
        var selectedLinks = PhotoAssociations.SelectedItems.OfType<AssociationRow>()
            .Select(row => row.Association.PersonAssociationId).ToHashSet();
        PhotoAssociations.ItemsSource = result.Associations;
        foreach (var link in result.Associations.Where(row => selectedLinks.Contains(row.Association.PersonAssociationId)))
            PhotoAssociations.SelectedItems.Add(link);
        var selectedRegions = ViewerFaces.SelectedItems.OfType<FaceRow>().Select(face => face.Summary.FaceOccurrenceId).ToHashSet();
        ViewerFaces.ItemsSource = page.Tab == WorkspaceTab.Viewer ? result.Faces : [];
        foreach (var face in result.Faces.Where(face => selectedRegions.Contains(face.Summary.FaceOccurrenceId)))
            ViewerFaces.SelectedItems.Add(face);
        if (page.RequestedFace is { } occurrence && result.Faces.Any(row => row.Summary.FaceOccurrenceId == occurrence))
        {
            ViewerFaces.SelectedItems.Clear();
            SelectViewerRegion(occurrence);
            focusedViewerOccurrence = null;
        }
        viewedContentVersion = result.FocusedPhoto?.Location.ContentVersion;
        AssociationPreview.SetPhoto(result.FocusedPhoto, result.ViewerGeometry, page.Tab == WorkspaceTab.Viewer ? result.Faces : []);
        UpdateViewerSelection();
    }

    /// <summary>Names the photograph, person or category displayed.</summary>
    private string DescribeScope(PageRequest page, PeoplePage result) =>
        page.Tab == WorkspaceTab.Viewer ? result.FocusedPhoto?.Location.RelativePath ?? "Photographie" : page.Category switch
        {
            FaceCategory.Person => person is null ? "Sélectionnez une personne" : new PersonRow(person).Label,
            FaceCategory.Ambiguous => "Ambiguïtés actuelles",
            FaceCategory.Candidates => $"Candidatures · {person?.PrimaryName ?? "Sans nom"}",
            FaceCategory.Ignored => "Visages ignorés",
            _ => "Visages à identifier"
        };

    /// <summary>Selects and reveals the exact region of an occurrence.</summary>
    private void SelectViewerRegion(Guid id)
    {
        ViewerFaces.SelectedItem = ViewerFaces.Items.OfType<FaceRow>().FirstOrDefault(face => face.Summary.FaceOccurrenceId == id);
        if (ViewerFaces.SelectedItem is { } row) ViewerFaces.ScrollIntoView(row);
    }

    /// <summary>Ignores transient deselections while replacing the rows of a projection.</summary>
    private void ViewerSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!publishing && AssociationPreview is not null) UpdateViewerSelection();
    }

    /// <summary>Uses the actual selection independently of the one-shot navigation target.</summary>
    private void UpdateViewerSelection()
    {
        fallbackReads.Cancel();
        var ids = ViewerFaces.SelectedItems.OfType<FaceRow>().Select(face => face.Summary.FaceOccurrenceId).ToArray();
        AssociationPreview.Highlight(ids);
        if (ids.Length == 1) UiTasks.Start(() => LoadFallbackAsync(ids[0]), errors);
    }

    /// <summary>Publishes a portrait only for the latest selection of this workspace.</summary>
    private async Task LoadFallbackAsync(Guid id)
    {
        using var request = fallbackReads.Begin(lifetime.Token);
        try
        {
            var bitmap = await workspace.Portraits.ReadAsync(id, request.Token);
            if (fallbackReads.IsCurrent(request)) AssociationPreview.SetFallback(id, bitmap);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { fallbackReads.Finish(request); }
    }
}
