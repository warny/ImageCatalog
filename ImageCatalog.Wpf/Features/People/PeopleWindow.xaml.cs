using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Infrastructure;
using ImageCatalog.Wpf.Features.Ribbon;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Hosts a virtualized workspace whose reads and transactional edits use a fixed, validated catalog.</summary>
public partial class PeopleWindow : Window
{
    private const int PageSize = 60;
    private readonly PeopleWorkspace workspace;
    private readonly IErrorPresenter errors;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<Image, CancellationTokenSource> portraits = [];
    private readonly PeopleReadCoordinator reads = new();
    private readonly System.Windows.Threading.DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private CatalogPersonSummary? person;
    private readonly PeopleReadCoordinator fallbackReads = new();
    private long technicalGeneration;
    private Guid? focusedViewerOccurrence;
    private readonly System.Windows.Threading.DispatcherTimer gallerySaveTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private Guid? photo;
    private FaceCategory category = FaceCategory.Anonymous;
    private WorkspaceTab VisibleTab => (WorkspaceTab)Details.SelectedIndex;
    private int peopleOffset, faceOffset;
    private readonly List<long> photoCursors = [0];
    private long nextPhotoCursor;
    private bool publishing;
    private bool editing;
    private readonly List<Command> editCommands = [];
    private readonly PeopleCountsService<(long People, long Unnamed, long AnonymousFaces, long IgnoredFaces, long Unknown)> counts;
    private readonly System.Windows.Threading.DispatcherTimer countTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private RibbonTab? personTools, faceTools, photoTools;

    private PhotoRow? selectedPhoto;
    private long? viewedContentVersion;
    private IReadOnlyList<PhotoRow> photoPage = [];
    public static readonly DependencyProperty PhotoTileWidthProperty = DependencyProperty.Register(
        nameof(PhotoTileWidth), typeof(double), typeof(PeopleWindow), new PropertyMetadata(168d));
    public static readonly DependencyProperty PhotoTileHeightProperty = DependencyProperty.Register(
        nameof(PhotoTileHeight), typeof(double), typeof(PeopleWindow), new PropertyMetadata(112d));

    public double PhotoTileWidth => (double)GetValue(PhotoTileWidthProperty);
    public double PhotoTileHeight => (double)GetValue(PhotoTileHeightProperty);

    private readonly CatalogWorkspaceViewModel catalog;
    private readonly List<Command> campaignCommands = [];

    /// <summary>Composes presentation with the validated store and starts an independent read session.</summary>
    internal PeopleWindow(CatalogWorkspaceViewModel catalog, CatalogStore store, FaceDetectionCache faces,
        FaceDetectionRestoreService restore, IErrorPresenter errors)
    {
        this.errors = errors;
        this.catalog = catalog;
        workspace = new(store, catalog, faces, restore);
        counts = new(() =>
        {
            var c = store.PeopleCounts();
            return (c.People, c.Unnamed, c.AnonymousFaces, c.IgnoredFaces, store.UnknownPeopleCount());
        });
        InitializeComponent();
        DataContext = workspace;
        CampaignControls.DataContext = catalog;
        ConfigureRibbon();
        ConfigureMenus();
        FrameworkElement[] areas = [People, Faces, ViewerFaces, Photos, PhotoGridRows, PhotoAssociations, AssociationPreview, Names];
        foreach (var area in areas)
        {
            void Activate()
            {
                if (directoryContext == (area == People)) return;
                directoryContext = area == People;
                RefreshEdits();
            }
            area.PreviewMouseDown += (_, _) => Activate();
            area.GotKeyboardFocus += (_, _) => Activate();
        }
        catalog.PropertyChanged += OnCampaignChanged;
        Actions.RestoreCollapseState("PeopleRibbonCollapsed");
        foreach (var list in new[] { People, Names, ViewerFaces, PhotoAssociations, Photos })
            list.SelectionChanged += (_, _) => RefreshEdits();
        var settings = catalog.Connection.Settings;
        Faces.ConfigureImages(workspace.ValidationImages, settings.Current.PeopleGallery);
        Faces.PreferencesChanged += value =>
        {
            settings.UpdatePeopleGallery(value);
            gallerySaveTimer.Stop();
            gallerySaveTimer.Start();
        };
        gallerySaveTimer.Tick += (_, _) =>
        {
            gallerySaveTimer.Stop();
            UiTasks.Start(settings.SavePeopleGalleryAsync, errors);
        };
        Faces.SortChanged += () =>
        {
            if (VisibleTab != WorkspaceTab.Faces) return;
            reads.Navigate();
            RefreshEdits();
            UiTasks.Start(ReloadAsync, errors);
        };
        Faces.SelectionUpdated += RefreshEdits;
        Faces.PhotographRequested += OpenFacePhoto;
        Details.SelectionChanged += (_, _) => RefreshEdits();
        refreshTimer.Tick += (_, _) =>
        {
            refreshTimer.Stop();
            if (workspace.IsIndexing) Interlocked.Exchange(ref countsPending, 1);
            else if (Workspace.IsEnabled) UiTasks.Start(ReloadAsync, errors);
        };
        countTimer.Tick += (_, _) =>
        {
            if (workspace.IsIndexing) return;
            countTimer.Stop();
            UiTasks.Start(RefreshCountsAsync, errors);
        };
        store.PeopleChanged += OnPeopleChanged;
        Loaded += (_, _) => UiTasks.Start(InitializeAsync, errors);
        Closed += (_, _) =>
        {
            RetireMenu();
            gallerySaveTimer.Stop();
            Faces.CloseImages();
            UiTasks.Start(settings.SavePeopleGalleryAsync, errors);
            refreshTimer.Stop();
            countTimer.Stop();
            store.PeopleChanged -= OnPeopleChanged;
            catalog.PropertyChanged -= OnCampaignChanged;
            reads.Dispose();
            fallbackReads.Dispose();
            AssociationPreview.SetPhoto(null, null, []);
            lifetime.Cancel();
            foreach (var request in portraits.Values) request.Cancel();
            lifetime.Dispose();
            workspace.Dispose();
        };
    }

    /// <summary>Reads registered roots and shows the initial page.</summary>
    private async Task InitializeAsync()
    {
        UiTasks.Start(RefreshCountsAsync, errors);
        var roots = await Task.Run(() => workspace.Store.ListStorageRoots(limit: 1000), lifetime.Token);
        if (lifetime.IsCancellationRequested) return;
        RootFilter.ItemsSource = new[] { new RootRow(null, "Toutes les racines") }
            .Concat(roots.Select(root => new RootRow(root.StorageRootId, root.RootPath))).ToArray();
        RootFilter.SelectedIndex = 0;
        await ReloadAsync();
    }

    /// <summary>Shows pending counts separately and retains the last valid values while refreshing.</summary>
    private Task RefreshCountsAsync() => counts.RefreshAsync((value, loading) =>
    {
        string summary = value is { } known
            ? $"Actives {known.People + known.Unknown} · Inconnues {known.Unknown}\nVisibles {known.People}  ·  Sans nom {known.Unnamed}\nÀ identifier {known.AnonymousFaces}  ·  Ignorés {known.IgnoredFaces}"
            : "Compteurs indisponibles";
        CountPanel.Text = loading ? value.HasValue ? summary + "\nActualisation…" : "Calcul des compteurs…" : summary;
    }, lifetime.Token);

    /// <summary>Opens the association scope for an image already available in the main gallery.</summary>
    internal async Task OpenPhotoAsync(string path)
    {
        refreshTimer.Stop();
        InvalidateNavigation();
        long navigation = reads.NavigationGeneration;
        try
        {
            var id = await Task.Run(() => workspace.Store.FindPhotographId(path), lifetime.Token);
            if (lifetime.IsCancellationRequested || reads.NavigationGeneration != navigation) return;
            if (id is null)
            {
                await ReloadAsync();
                Status.Text = "Cette photo doit d’abord être indexée dans le catalogue.";
                return;
            }
            await ShowPhotoAsync(id.Value);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    /// <summary>Uses the chosen photograph as the source for face and whole-photo editing.</summary>
    private Task ShowPhotoAsync(Guid id, Guid? occurrence = null)
    {
        photo = id;
        focusedViewerOccurrence = occurrence;
        viewedContentVersion = null;
        faceOffset = 0;
        HistoryFilter.SelectedIndex = 2;
        IgnoredFilter.SelectedIndex = 2;
        return NavigateAsync(WorkspaceTab.Viewer);
    }

    /// <summary>Coalesces committed edits and index updates into one refresh of the current page.</summary>
    private void OnPeopleChanged(CatalogPeopleChange change)
    {
        Interlocked.Increment(ref menuVersion);
        Dispatcher.BeginInvoke(RefreshMenu);
        if (change.Kind == CatalogPeopleChangeKind.Portrait)
            foreach (var face in change.FaceOccurrenceIds) workspace.Portraits.Invalidate(face);
        if (change.Kind == CatalogPeopleChangeKind.Detection)
        {
            var path = change.PhotographPath;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send, new Action(() =>
            {
                if (lifetime.IsCancellationRequested) return;
                technicalGeneration++;
                activeComparison?.Close();
                Faces.RetireSource(path);
                AssociationPreview.RetireSource(path);
                workspace.ValidationImages.InvalidateSource(path);
            }));
        }
        if (change.Kind == CatalogPeopleChangeKind.Portrait)
            Dispatcher.BeginInvoke(() =>
            {
                if (lifetime.IsCancellationRequested) return;
                foreach (var id in change.FaceOccurrenceIds) Faces.ReloadOccurrence(id);
                if (ViewerFaces.SelectedItem is FaceRow selected && change.FaceOccurrenceIds.Contains(selected.Summary.FaceOccurrenceId))
                    UpdateViewerSelection();
            });
        if (catalog.IsIndexing)
        {
            Interlocked.Exchange(ref countsPending, 1);
            if (catalog.IsIndexing) return;
        }
        Dispatcher.BeginInvoke(() =>
        {
            if (lifetime.IsCancellationRequested) return;
            if (catalog.IsIndexing) { Interlocked.Exchange(ref countsPending, 1); return; }
            refreshTimer.Stop();
            refreshTimer.Start();
            if (change.Kind is not CatalogPeopleChangeKind.Portrait)
            {
                counts.Invalidate();
                countTimer.Stop();
                countTimer.Start();
            }
        });
    }

    /// <summary>Loads newly visible projections only for a deliberate tab change.</summary>
    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && ReferenceEquals(e.OriginalSource, Details) && !publishing)
        {
            InvalidateNavigation();
            UiTasks.Start(ReloadAsync, errors);
        }
    }

    /// <summary>Debounces the name search and invalidates the preceding query immediately.</summary>
    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        peopleOffset = 0;
        InvalidateNavigation();
        ClearDirectorySelection();
        refreshTimer.Stop();
        refreshTimer.Start();
    }

    /// <summary>Resets the directory page and selection when changing lifecycle categories.</summary>
    private void ChangeStateFilter(object sender, SelectionChangedEventArgs args)
    {
        if (!IsLoaded || publishing) return;
        ClearDirectorySelection();
        Refresh(sender, args);
    }

    /// <summary>Restarts the current pages with the new filters.</summary>
    private void Refresh(object sender, RoutedEventArgs e)
    {
        refreshTimer.Stop();
        if (sender == this)
        {
            counts.Invalidate();
            UiTasks.Start(RefreshCountsAsync, errors);
        }
        if (peopleOffset != 0 || faceOffset != 0 || photoCursors.Count > 1 || sender != this)
            InvalidateNavigation();
        peopleOffset = faceOffset = 0;
        photoCursors.Clear();
        photoCursors.Add(0);
        UiTasks.Start(ReloadAsync, errors);
    }

    /// <summary>Allows keyboard search without requerying SQLite for every keystroke.</summary>
    private void SearchOnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Refresh(sender, e);
    }

    /// <summary>Updates the person selection while retaining the current workspace scope.</summary>
    private void SelectPerson(object sender, SelectionChangedEventArgs e)
    {
        if (publishing) return;
        InvalidateNavigation();
        directoryContext = true;
        person = (People.SelectedItem as PersonRow)?.Summary;
        if (person is not null && VisibleTab == WorkspaceTab.Faces) category = FaceCategory.Person;
        faceOffset = 0;
        photoCursors.Clear();
        photoCursors.Add(0);
        selectionRead = ReloadAsync();
        UiTasks.Start(() => selectionRead, errors);
    }

    /// <summary>Clears the editable person and dependent selections before replacing their directory page.</summary>
    private void ClearDirectorySelection()
    {
        publishing = true;
        try
        {
            person = null;
            People.SelectedItem = null;
            Names.ItemsSource = null;
            Photos.ItemsSource = null;
            photoPage = [];
            SetSelectedPhoto(null);
            ChangePhotoLayout(this, new RoutedEventArgs());
            if (category == FaceCategory.Person) Faces.SetPage([]);
            photoCursors.Clear();
            photoCursors.Add(0);
        }
        finally { publishing = false; }
        RefreshEdits();
    }

    /// <summary>Discards selection tied to the previous projection and disables dependent commands.</summary>
    private void InvalidateNavigation()
    {
        reads.Navigate();
        bool wasPublishing = publishing;
        publishing = true;
        try
        {
            Faces.SetPage([]);
            Names.ItemsSource = null;
            ViewerFaces.ItemsSource = null;
            fallbackReads.Cancel();
            AssociationPreview.SetPhoto(null, null, []);
            PhotoAssociations.ItemsSource = null;
            SetSelectedPhoto(null);
            Photos.SelectedItem = null;
            viewedContentVersion = null;
        }
        finally { publishing = wasPublishing; }
        RefreshEdits();
    }

    /// <summary>Pages the relevant list without materializing the full catalog.</summary>
    private void Page(object sender, RoutedEventArgs e)
    {
        int visibleFaces = Faces.Count;
        InvalidateNavigation();
        switch ((sender as Button)?.Tag)
        {
            case "people-": if (peopleOffset > 0) { peopleOffset -= PageSize; ClearDirectorySelection(); } break;
            case "people+": if (People.Items.Count == PageSize) { peopleOffset += PageSize; ClearDirectorySelection(); } break;
            case "faces-": faceOffset = int.Max(0, faceOffset - PageSize); break;
            case "faces+": if (visibleFaces == PageSize) faceOffset += PageSize; break;
            case "photos-": if (photoCursors.Count > 1) photoCursors.RemoveAt(photoCursors.Count - 1); break;
            case "photos+": if (photoPage.Count == PageSize) photoCursors.Add(nextPhotoCursor); break;
        }
        UiTasks.Start(ReloadAsync, errors);
    }

    /// <summary>Changes to anonymous faces, person faces or photograph-specific editing.</summary>
    private void SwitchScope(object sender, RoutedEventArgs e)
    {
        string requested = (sender as Button)?.Tag as string ?? "anonymous";
        if (requested is "photo" or "selected-photo")
        {
            if (!reads.SelectionIsCurrent) return;
            Guid? chosen = requested == "selected-photo" && VisibleTab == WorkspaceTab.Photos
                ? selectedPhoto?.Location.PhotographId : VisibleTab switch
                {
                    WorkspaceTab.Faces => Faces.SelectedFace?.Summary.PhotographId,
                    WorkspaceTab.Viewer => photo,
                    _ => null
                };
            if (chosen is { } id) UiTasks.Start(() => ShowPhotoAsync(id), errors);
            else Status.Text = "Sélectionnez un visage ou une photographie.";
            return;
        }
        UiTasks.Start(() => NavigateAsync(WorkspaceTab.Faces,
            requested == "person" ? FaceCategory.Person : FaceCategory.Anonymous), errors);
    }

    /// <summary>Updates the tab and resets face filters as one navigation transition.</summary>
    private Task NavigateAsync(WorkspaceTab tab, FaceCategory? faces = null)
    {
        InvalidateNavigation();
        publishing = true;
        try
        {
            if (faces is { } target)
            {
                var transition = PeopleNavigation.ToFaces(target);
                tab = transition.Tab;
                category = target;
                faceOffset = 0;
                HistoryFilter.SelectedIndex = transition.Current == true ? 0 : 2;
                IgnoredFilter.SelectedIndex = transition.Ignored == true ? 1 : 0;
                RootFilter.SelectedIndex = 0;
                FileFilter.Clear();
                CapturedFrom.SelectedDate = CapturedTo.SelectedDate = null;
            }
            Details.SelectedIndex = (int)tab;
        }
        finally { publishing = false; }
        return ReloadAsync();
    }

    /// <summary>Opens the photograph behind the selected face.</summary>
    private void OpenFacePhoto()
    {
        if (!reads.SelectionIsCurrent) return;
        if (Faces.SelectedFace is FaceRow face) UiTasks.Start(() => ShowPhotoAsync(face.Summary.PhotographId, face.Summary.FaceOccurrenceId), errors);
    }

    /// <summary>Opens the selected associated photo in the same workspace.</summary>
    private void OpenAssociatedPhoto(object sender, MouseButtonEventArgs e)
    {
        if (reads.SelectionIsCurrent && Photos.SelectedItem is PhotoRow row) UiTasks.Start(() => ShowPhotoAsync(row.Location.PhotographId), errors);
    }

    /// <summary>Switches between the virtualized tile and detailed presentations.</summary>
    private void ChangePhotoMode(object sender, RoutedEventArgs e)
    {
        if (Photos is null || PhotoGridRows is null) return;
        bool detailed = PhotoDetailsMode.IsChecked == true;
        Photos.Visibility = detailed ? Visibility.Visible : Visibility.Collapsed;
        PhotoGridRows.Visibility = detailed ? Visibility.Collapsed : Visibility.Visible;
        if (detailed) Photos.SelectedItem = selectedPhoto;
    }

    /// <summary>Reflows the photo page into bounded virtualized rows based on viewport and zoom.</summary>
    private void ChangePhotoLayout(object sender, RoutedEventArgs e)
    {
        if (PhotoGridRows is null || PhotoZoom is null) return;
        SetValue(PhotoTileWidthProperty, PhotoZoom.Value);
        SetValue(PhotoTileHeightProperty, PhotoZoom.Value * 2 / 3);
        double width = PhotoGridRows.ActualWidth - SystemParameters.VerticalScrollBarWidth - 10;
        int columns = int.Max(1, (int)(width / (PhotoTileWidth + 26)));
        PhotoGridRows.ItemsSource = photoPage.Chunk(columns).ToArray();
    }

    internal Action<string>? EditMetadata { set => workspace.EditMetadata = value; }

    /// <summary>Uses the shared editor for the sole current gallery selection.</summary>
    private void EditSelectedPhoto(object sender, RoutedEventArgs e)
    {
        if (reads.SelectionIsCurrent && selectedPhoto?.Thumbnail is { } photo) workspace.EditMetadata?.Invoke(photo.FullPath);
    }

    /// <summary>Captures the photograph selected in the detailed presentation.</summary>
    private void SelectDetailedPhoto(object sender, SelectionChangedEventArgs e)
    {
        if (!publishing && VisibleTab == WorkspaceTab.Photos) SetSelectedPhoto(Photos.SelectedItem as PhotoRow);
    }

    /// <summary>Captures the photograph selected in the gallery before any edit.</summary>
    private void SelectPhotoTile(object sender, RoutedEventArgs e)
    {
        if (reads.SelectionIsCurrent && sender is Button { DataContext: PhotoRow chosen }) SetSelectedPhoto(chosen);
    }

    /// <summary>Opens the selected gallery tile in the photograph viewer.</summary>
    private void OpenPhotoTile(object sender, MouseButtonEventArgs e)
    {
        if (reads.SelectionIsCurrent && sender is Button { DataContext: PhotoRow row }) UiTasks.Start(() => ShowPhotoAsync(row.Location.PhotographId), errors);
    }

    /// <summary>Keeps one stable photo selection across presentations and exposes it beside the zoom control.</summary>
    private void SetSelectedPhoto(PhotoRow? row)
    {
        selectedPhoto = row;
        EditPhoto.IsEnabled = row?.Thumbnail != null && workspace.EditMetadata != null;
        SelectedPhotoLabel.Text = row?.Location.RelativePath ?? "";
        RefreshEdits();
    }

    /// <summary>Captures filters on the dispatcher and publishes only the latest asynchronous page.</summary>
    private async Task ReloadAsync()
    {
        RetireMenu();
        if (lifetime.IsCancellationRequested) return;
        long generation = technicalGeneration;
        using var request = reads.Begin(lifetime.Token);
        var owner = person?.PersonId;
        var current = category;
        var tab = VisibleTab;
        var chosenPhoto = tab == WorkspaceTab.Viewer ? photo : null;
        var requestedFace = chosenPhoto.HasValue ? focusedViewerOccurrence : null;
        PersonState? state = StateFilter.SelectedIndex == 2 ? null : (PersonState)StateFilter.SelectedIndex;
        bool? named = NamesFilter.SelectedIndex == 0 ? null : NamesFilter.SelectedIndex == 1;
        string search = PersonSearch.Text;
        var occurrences = new CatalogOccurrenceQuery(chosenPhoto, current == FaceCategory.Person ? owner : null,
            HistoryFilter.SelectedIndex == 2 ? null : HistoryFilter.SelectedIndex == 0,
            current == FaceCategory.Anonymous ? true : null, IgnoredFilter.SelectedIndex == 2 ? null : IgnoredFilter.SelectedIndex == 1,
            faceOffset, PageSize, (RootFilter.SelectedItem as RootRow)?.Id,
            string.IsNullOrWhiteSpace(FileFilter.Text) ? null : FileFilter.Text.Trim(),
            VerificationPending: current == FaceCategory.Anonymous && HistoryFilter.SelectedIndex == 0 && IgnoredFilter.SelectedIndex == 0 ? false : null,
            FromDate: CapturedFrom.SelectedDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            ToDate: CapturedTo.SelectedDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            Sort: Faces.OccurrenceOrder, FocusedOccurrence: requestedFace ?? (ViewerFaces.SelectedItem as FaceRow)?.Summary.FaceOccurrenceId,
            CandidatePerson: current == FaceCategory.Candidates ? owner : null, AmbiguousOnly: current == FaceCategory.Ambiguous);
        var left = peopleOffset;
        long cursor = photoCursors[^1];
        bool includeHistorical = HistoricalPhotos.IsChecked == true;
        Status.Text = "Chargement…";
        try
        {
            var result = await Task.Run(() => workspace.ReadPage(search, named, left, owner, current is FaceCategory.Person or FaceCategory.Candidates, occurrences, cursor,
                chosenPhoto, PageSize, includeHistorical, (int)tab, request.Token, state), request.Token);
            if (!reads.IsCurrent(request) || generation != technicalGeneration) return;
            publishing = true;
            try
            {
                People.ItemsSource = result.People;
                People.SelectedItem = result.People.FirstOrDefault(row => row.Summary.PersonId == owner);
                person = (People.SelectedItem as PersonRow)?.Summary;
                ActivePortrait.Content = People.SelectedItem;
                ActivePerson.Text = person is null ? "Aucune personne sélectionnée" :
                    $"{new PersonRow(person).Label} · {person.PhotographCount} photo(s) courante(s) · {person.HistoricalPhotographCount} historique(s) · {person.OccurrenceCount} visage(s) · {person.FragileAssociations} fragile(s) · {person.AssociationsToReview} à réexaminer · {person.Candidacies} candidature(s), historique inclus";
                if (tab == WorkspaceTab.Faces) Faces.SetPage(result.Faces);
                Guid? selectedName = (Names.SelectedItem as CatalogPersonName)?.PersonNameId;
                Names.ItemsSource = result.Names;
                Names.SelectedItem = result.Names.FirstOrDefault(name => name.PersonNameId == selectedName);
                var photoSelection = selectedPhoto?.Location.PhotographId;
                photoPage = result.Photos;
                Photos.ItemsSource = photoPage;
                SetSelectedPhoto(photoPage.FirstOrDefault(row => row.Location.PhotographId == photoSelection));
                Photos.SelectedItem = selectedPhoto;
                ChangePhotoLayout(this, new RoutedEventArgs());
                var selectedLinks = PhotoAssociations.SelectedItems.OfType<AssociationRow>()
                    .Select(row => row.Association.PersonAssociationId).ToHashSet();
                PhotoAssociations.ItemsSource = result.Associations;
                foreach (var link in result.Associations.Where(row => selectedLinks.Contains(row.Association.PersonAssociationId)))
                    PhotoAssociations.SelectedItems.Add(link);
                var selectedRegions = ViewerFaces.SelectedItems.OfType<FaceRow>().Select(face => face.Summary.FaceOccurrenceId).ToHashSet();
                ViewerFaces.ItemsSource = tab == WorkspaceTab.Viewer ? result.Faces : [];
                foreach (var face in result.Faces.Where(face => selectedRegions.Contains(face.Summary.FaceOccurrenceId)))
                    ViewerFaces.SelectedItems.Add(face);
                if (requestedFace is { } occurrence && result.Faces.Any(row => row.Summary.FaceOccurrenceId == occurrence))
                {
                    ViewerFaces.SelectedItems.Clear();
                    SelectViewerRegion(occurrence);
                    focusedViewerOccurrence = null;
                }
                viewedContentVersion = result.FocusedPhoto?.Location.ContentVersion;
                AssociationPreview.SetPhoto(result.FocusedPhoto, result.ViewerGeometry, tab == WorkspaceTab.Viewer ? result.Faces : []);
                UpdateViewerSelection();
                nextPhotoCursor = result.NextCursor;
                ScopeTitle.Text = tab == WorkspaceTab.Viewer ? result.FocusedPhoto?.Location.RelativePath ?? "Photographie" :
                    current == FaceCategory.Person ? person is null ? "Sélectionnez une personne" : new PersonRow(person).Label :
                    current == FaceCategory.Ambiguous ? "Ambiguïtés actuelles" :
                    current == FaceCategory.Candidates ? $"Candidatures · {person?.PrimaryName ?? "Sans nom"}" :
                    current == FaceCategory.Ignored ? "Visages ignorés" : "Visages à identifier";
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

    /// <summary>Groups the existing presentation commands without placing database logic in the ribbon.</summary>
    private void ConfigureRibbon()
    {
        RibbonItem EditItem(string id, string label, RibbonIcon icon, string description)
        {
            var command = new Command(() => ExecuteEditAsync(id), () => !editing && CanEdit(id), errors);
            editCommands.Add(command);
            return new("people." + id, label, description, icon, command);
        }

        Actions.Tabs.Add(new("Accueil", [new("Répertoire", [
            new("people.refresh", "Actualiser les personnes", "Relit la page et les compteurs du catalogue connecté.", RibbonIcon.Refresh, new Command(() => Refresh(this, new RoutedEventArgs()))),
            new("people.search", "Rechercher une personne", "Place le curseur dans la recherche par nom ou alias.", RibbonIcon.Search, new Command(() => PersonSearch.Focus())),
            EditItem("create", "Créer une personne", RibbonIcon.AddPerson, "Ajoute une identité distincte au catalogue. Le nom est facultatif."),
            new("people.anonymous", "Visages à identifier", "Affiche les visages courants, vérifiés et sans association.", RibbonIcon.Detect,
                new Command(() => NavigateAsync(WorkspaceTab.Faces, FaceCategory.Anonymous), errors: errors)),
            new("people.ambiguous", "Visages ambigus", "Affiche les ambiguïtés actuelles et les examens manuels à poursuivre.", RibbonIcon.Search,
                new Command(() => NavigateAsync(WorkspaceTab.Faces, FaceCategory.Ambiguous), errors: errors)),
            new("people.ignored", "Visages ignorés", "Affiche les visages exclus de la file d’identification.", RibbonIcon.Ignore,
                new Command(() => NavigateAsync(WorkspaceTab.Faces, FaceCategory.Ignored), errors: errors))
        ])]));
        Actions.Tabs.Add(new("Personnes", [new("Identité", [
            EditItem("rename", "Renommer la personne", RibbonIcon.Pencil, "Remplace le nom principal de la personne sélectionnée et conserve le nom précédent."),
            EditItem("identity", "Fiche d’identité", RibbonIcon.Identity, "Modifie les nom, prénom, date de naissance et notes de la personne sélectionnée."),
            new("people.names", "Noms et alias", "Affiche les variantes de nom de la personne sélectionnée.", RibbonIcon.List,
                new Command(() => NavigateAsync(WorkspaceTab.Names), errors: errors))
        ]), new("Alias", [
            EditItem("alias", "Ajouter un alias", RibbonIcon.AddAlias, "Ajoute un nom secondaire et ses éventuelles dates de validité."),
            EditItem("edit-alias", "Modifier le nom secondaire", RibbonIcon.Pencil, "Modifie la variante sélectionnée en conservant son identifiant."),
            EditItem("promote", "Définir comme nom principal", RibbonIcon.Check, "Favorise la variante sélectionnée et conserve l’ancien nom."),
            EditItem("remove-name", "Supprimer le nom secondaire", RibbonIcon.Trash, "Supprime la variante sélectionnée après confirmation.")
        ]), new("Classement", [
            EditItem("unknown", "Déclarer comme inconnue", RibbonIcon.Ignore, "Masque la personne sans modifier ses associations."),
            EditItem("visible", "Remettre à identifier", RibbonIcon.Restore, "Réintègre la personne au répertoire courant."),
            EditItem("delete", "Supprimer la personne", RibbonIcon.Trash, "Supprime définitivement cette identité et les personnes absorbées.")
        ]), new("Organisation", [
            EditItem("merge", "Fusionner les personnes", RibbonIcon.Merge, "Choisit une seconde personne et présente les effets avant validation."),
            EditItem("split", "Scinder la personne", RibbonIcon.Split, "Transfère les visages sélectionnés de la personne vers une nouvelle identité."),
            EditItem("merge-history", "Historique des fusions", RibbonIcon.History, "Consulte le journal de la personne sélectionnée et propose l’annulation quand elle est possible."),
            EditItem("representative", "Choisir le portrait", RibbonIcon.Portrait, "Utilise le visage sélectionné comme portrait de la personne associée."),
            EditItem("clear-portrait", "Retirer le portrait", RibbonIcon.RemovePortrait, "Efface le choix du portrait de la personne sélectionnée et conserve ses associations.")
        ])]));
        Actions.Tabs.Add(new("Associations", [new("Visages", [
            EditItem("attach", "Associer à une personne", RibbonIcon.Link, "Associe la sélection à une personne, en transférant les liens existants."),
            EditItem("create-attach", "Créer et associer", RibbonIcon.CreateAndAssociate, "Crée une identité et lui associe les visages sélectionnés dans la même transaction."),
            EditItem("confirm-auto", "Confirmer l’association automatique", RibbonIcon.Check, "Valide manuellement les liens automatiques sélectionnés."),
            EditItem("dissociate", "Dissocier les visages", RibbonIcon.Unlink, "Retire les associations confirmées des visages sélectionnés en préservant les occurrences."),
            EditItem("ignore", "Ignorer les visages", RibbonIcon.Ignore, "Écarte les visages sélectionnés de la file de revue."),
            EditItem("restore", "Rétablir les visages", RibbonIcon.Restore, "Retire le statut ignoré des visages sélectionnés.")
        ]), new("Validation", [
            EditItem("candidates", "Visages candidats", RibbonIcon.Search, "Liste les visages ambigus pour cette personne."),
            EditItem("review", "Examiner les candidatures", RibbonIcon.List, "Compare le visage aux références exactes et accepte ou rejette une candidature."),
            EditItem("veto", "Corriger un rejet", RibbonIcon.Restore, "Retire un rejet explicite sans attribuer le visage.")
        ]), new("Photographie", [
            new("photo.viewer", "Ouvrir la fiche photo", "Affiche le visualiseur et les associations de la photographie sélectionnée.", RibbonIcon.Photo,
                new Command(() => SwitchScope(new Button { Tag = VisibleTab == WorkspaceTab.Photos ? "selected-photo" : "photo" }, new RoutedEventArgs()))),
            EditItem("whole", "Confirmer la présence sur la photo", RibbonIcon.Check, "Confirme la présence de la personne sur l’ensemble de la photographie."),
            EditItem("photo-dissociate", "Retirer la présence", RibbonIcon.RemovePresence, "Retire les liens sélectionnés dans la fiche de la photographie après confirmation."),
            EditItem("photo-reassign", "Réaffecter les liens photo", RibbonIcon.Reassign, "Transfère les liens sélectionnés dans la fiche photo à une autre personne.")
        ])]));
        Actions.Tabs.Add(new("Traitements", [new("Catalogue", [
            Treatment("catalog.index-people", "Détecter et indexer les visages", "Actualise les détections et les portraits du périmètre.", RibbonIcon.Index, CatalogTreatment.Detect),
            Treatment("people.sync-xmp", "Synchroniser les personnes dans les XMP", "Applique les options XMP du périmètre sélectionné.", RibbonIcon.Refresh, CatalogTreatment.SyncPeople),
            Treatment("people.embeddings", "Calculer les embeddings", "Calcule les représentations manquantes ou obsolètes avec SFace.", RibbonIcon.Portrait, CatalogTreatment.Represent),
            Treatment("people.group", "Regrouper les personnes", "Utilise les représentations enregistrées et la politique des paramètres.", RibbonIcon.Merge, CatalogTreatment.Group),
            Treatment("people.review-links", "Réexaminer les liens", "Réévalue les liens automatiques sans transfert.", RibbonIcon.Check, CatalogTreatment.Review),
            Treatment("people.consolidate", "Rechercher les rapprochements", "Compare les ancrages sans fusion automatique.", RibbonIcon.Merge, CatalogTreatment.Consolidate),
            Treatment("people.recognize", "Reconnaissance complète", "Enchaîne la détection, les embeddings et le regroupement.", RibbonIcon.Check, CatalogTreatment.Complete),
            new("people.recognition-settings", "Paramètres de reconnaissance", "Configure le modèle SFace et les seuils.", RibbonIcon.Settings,
                catalog.Connection.Settings.Edit),
            EditItem("repair-portrait", "Régénérer le portrait", RibbonIcon.Refresh, "Recrée le portrait du visage sélectionné depuis un original vérifié."),
            new("catalog.index-stop", "Arrêter", "Demande l’arrêt du traitement du catalogue.", RibbonIcon.Stop, workspace.CancelIndex)
        ])]));
        Actions.Tabs.Add(new("Affichage", [new("Vues", [
            new("people.faces", "Visages de la personne", "Affiche les occurrences reliées à la personne sélectionnée.", RibbonIcon.Portrait,
                new Command(() => NavigateAsync(WorkspaceTab.Faces, FaceCategory.Person), errors: errors)),
            new("people.photos", "Photographies associées", "Affiche les photographies de la personne sélectionnée, toutes racines confondues.", RibbonIcon.Photo,
                new Command(() => NavigateAsync(WorkspaceTab.Photos), errors: errors))
        ])]));

        RibbonItem Treatment(string id, string name, string help, RibbonIcon icon, CatalogTreatment treatment)
        {
            var command = new Command(() => RunTreatmentAsync(treatment), () => catalog.CanRunRecognition, errors);
            campaignCommands.Add(command);
            return new(id, name, help, icon, command);
        }

        commands = Actions.Tabs.SelectMany(tab => tab.Groups).SelectMany(group => group.Items)
            .ToDictionary(item => item.CommandId);

        RibbonTab Tools(string title, string group, params string[] ids)
        {
            return new(title, [new(group, ids.Select(id => commands[id]).ToArray())]);
        }

        personTools = Tools("Outils de personne", "Identité sélectionnée", "people.identity", "people.candidates", "people.merge",
            "people.unknown", "people.visible", "people.merge-history", "people.delete");
        faceTools = Tools("Outils de visage", "Régions sélectionnées", "people.attach", "people.review", "people.dissociate", "people.ignore", "people.restore");
        photoTools = Tools("Outils de photographie", "Photographie sélectionnée", "photo.viewer", "people.whole", "people.photo-dissociate");
    }

    private Dictionary<string, RibbonItem> commands = [];
    private bool directoryContext;

    /// <summary>Updates action availability and shows tools only for the visible selection.</summary>
    private void RefreshEdits()
    {
        RefreshMenu();
        if (publishing) return;
        foreach (var command in editCommands) command.Refresh();
        if (!reads.SelectionIsCurrent) { Actions.SetContext(null); return; }
        var context = directoryContext && People.SelectedItem is PersonRow ? personTools :
            VisibleTab == WorkspaceTab.Photos && selectedPhoto is not null ||
            VisibleTab == WorkspaceTab.Viewer && photo.HasValue ? photoTools :
            VisibleTab == WorkspaceTab.Faces && Faces.SelectedFace is not null ? faceTools :
            People.SelectedItem is PersonRow ? personTools : null;
        Actions.SetContext(context);
    }

    /// <summary>Runs a treatment against the selection captured by the shared catalog workspace.</summary>
    private async Task RunTreatmentAsync(CatalogTreatment treatment)
    {
        HashSet<Guid>? selected = null;
        if (treatment == CatalogTreatment.SyncPeople && ExportSelection.IsChecked == true)
        {
            selected = !reads.SelectionIsCurrent ? [] : VisibleTab switch
            {
                WorkspaceTab.Faces => Faces.SelectedFaces.Select(f => f.Summary.PhotographId).ToHashSet(),
                WorkspaceTab.Photos when selectedPhoto != null => [selectedPhoto.Location.PhotographId],
                WorkspaceTab.Viewer when photo.HasValue => [photo.Value],
                _ => []
            };
        }
        var previous = catalog.LastAnalysis;
        await catalog.RunRecognitionAsync(workspace.Store, treatment,
            (RecognitionScope)ScopePicker.SelectedIndex, PickProvider, ExportHuman.IsChecked == true,
            treatment == CatalogTreatment.SyncPeople && ExportSolid.IsChecked == true, ExportIds.IsChecked == true,
            SimulateExport.IsChecked == true, selected, PublicIds.IsChecked == true);
        if (!lifetime.IsCancellationRequested && catalog.LastAnalysis is { Suggestions.Count: > 0 } result &&
            !ReferenceEquals(result, previous) && result.Catalog == workspace.Store.CatalogId)
            await ShowProposalsAsync(result);
    }

    /// <summary>Requires an explicit selection when multiple persisted providers are available.</summary>
    private string? PickProvider(IReadOnlyList<string> identities)
    {
        var choice = new ComboBox { ItemsSource = identities, Margin = new Thickness(12) };
        System.Windows.Automation.AutomationProperties.SetName(choice, "Fournisseur des embeddings");
        var accept = new Button { Content = "Utiliser ce fournisseur", IsDefault = true, IsEnabled = false, Margin = new Thickness(12) };
        var cancel = new Button { Content = "Annuler", IsCancel = true, Margin = new Thickness(12) };
        var body = new StackPanel();
        body.Children.Add(choice);
        body.Children.Add(accept);
        body.Children.Add(cancel);
        var dialog = new Window
        {
            Owner = this, Title = "Fournisseur de regroupement", Content = body, Width = 740,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        choice.SelectionChanged += (_, _) => accept.IsEnabled = choice.SelectedItem is string;
        accept.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true ? choice.SelectedItem as string : null;
    }

    /// <summary>Coalesces campaign publications and refreshes the surviving window once after completion.</summary>
    private void OnCampaignChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(catalog.CanRunRecognition))
        {
            foreach (var command in campaignCommands) command.Refresh();
            RefreshEdits();
        }
        if (args.PropertyName != nameof(catalog.IsIndexing)) return;
        RefreshEdits();
        if (catalog.IsIndexing)
        {
            RetireMenu();
            // A replay can finish without a write notification, even with a stale directory on screen.
            Interlocked.Exchange(ref countsPending, 1);
            return;
        }
        if (Interlocked.Exchange(ref countsPending, 0) == 0) return;
        refreshTimer.Stop();
        countTimer.Stop();
        counts.Invalidate();
        UiTasks.Start(RefreshAfterCampaignAsync, errors);
    }

    /// <summary>Refreshes counts and the selected projection after committed writes.</summary>
    private async Task RefreshAfterCampaignAsync()
    {
        await ReloadAsync();
        if (!lifetime.IsCancellationRequested) await RefreshCountsAsync();
    }

    private int countsPending;

    private bool CanEdit(string operation)
    {
        if (!catalog.CanRunRecognition || catalog.Connection.FaceCatalog?.Store.CatalogId != workspace.Store.CatalogId) return false;
        if (operation != "create" && (publishing || !reads.SelectionIsCurrent)) return false;
        var identity = (People.SelectedItem as PersonRow)?.Summary;
        bool personSelected = identity is not null;
        var faces = (VisibleTab switch { WorkspaceTab.Faces => Faces.SelectedFaces, WorkspaceTab.Viewer => ViewerFaces.SelectedItems.OfType<FaceRow>(), _ => Enumerable.Empty<FaceRow>() }).ToArray();
        return operation switch
        {
            "create" => true,
            "rename" or "identity" or "merge" or "merge-history" or "alias" or "clear-portrait" => personSelected,
            "promote" or "remove-name" or "edit-alias" => VisibleTab == WorkspaceTab.Names && Names.SelectedItem is CatalogPersonName { IsPrimary: false },
            "whole" => VisibleTab == WorkspaceTab.Viewer && photo.HasValue && viewedContentVersion.HasValue && personSelected,
            "photo-dissociate" or "photo-reassign" => VisibleTab == WorkspaceTab.Viewer && PhotoAssociations.SelectedItems.Count > 0 &&
                PhotoAssociations.SelectedItems.Cast<AssociationRow>().All(row => row.Association.Expectation?.PhotographId == photo && photo.HasValue),
            _ => PeopleActions.Allows(operation, identity?.State, identity?.PersonId, faces.Select(f => f.Summary).ToArray())
        };
    }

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

    /// <summary>Dispatches a validated editor action with confirmation for destructive and bulk operations.</summary>
    private async Task EditAsync(string operation)
    {
        long navigation = reads.NavigationGeneration;
        var selected = (VisibleTab switch { WorkspaceTab.Faces => Faces.SelectedFaces, WorkspaceTab.Viewer => ViewerFaces.SelectedItems.OfType<FaceRow>(), _ => Enumerable.Empty<FaceRow>() }).Select(row => row.Summary).ToArray();
        // Link operations observe only the selected associations, even if unrelated viewer faces are selected.
        if (operation.StartsWith("photo-", StringComparison.Ordinal)) selected = [];
        Guid[] faces = selected.Select(face => face.FaceOccurrenceId).ToArray();
        var links = operation.StartsWith("photo-", StringComparison.Ordinal)
            ? PhotoAssociations.SelectedItems.OfType<AssociationRow>().Select(row => row.Association.Expectation).OfType<PersonAssociationExpectation>().ToArray()
            : selected.Select(face => face.Expectation).OfType<PersonAssociationExpectation>().ToArray();
        var selectedOwner = (People.SelectedItem as PersonRow)?.Summary;
        Guid? owner = selectedOwner?.PersonId;
        Guid? target = null;
        string? destinationLabel = null;
        var name = Names.SelectedItem as CatalogPersonName;
        var currentPhoto = photo;
        var observedPhoto = viewedContentVersion;
        if (operation == "candidates")
        {
            await NavigateAsync(WorkspaceTab.Faces, FaceCategory.Candidates);
            return;
        }
        if (operation == "veto")
        {
            await CorrectVetoAsync(selected.Single(), navigation);
            return;
        }
        if (operation == "review")
        {
            await ReviewCandidatesAsync(selected.Single(), navigation);
            return;
        }
        if (selectedOwner is not null && operation is "unknown" or "visible" or "delete")
        {
            await ChangeLifecycleAsync(selectedOwner, operation, navigation);
            return;
        }
        if (operation is "attach" or "photo-reassign" or "merge")
        {
            if (operation == "merge" && owner is null) { Status.Text = "Sélectionnez la personne source."; return; }
            if (operation == "attach" && faces.Length == 0 || operation == "photo-reassign" && links.Length == 0)
            { Status.Text = "Sélectionnez des éléments à associer."; return; }
            var picker = new PersonPicker(workspace.Store, workspace.Portraits, operation == "merge" ? "Choisir la destination de la fusion" : "Choisir une personne",
                operation == "merge" ? owner : null, errors) { Owner = this };
            if (picker.ShowDialog() != true || !EditNavigationIsCurrent(navigation)) return;
            target = picker.SelectedPerson;
            destinationLabel = picker.SelectedLabel;
        }
        if (operation == "merge" && owner is { } source && target is { } destination)
        {
            await ReviewMergeAsync(source, destination, navigation);
            return;
        }
        if (operation is "alias" or "edit-alias" && owner is { } namedOwner)
        {
            var original = operation == "edit-alias" ? name : null;
            var dialog = new PersonNameVariantDialog(original) { Owner = this };
            if (dialog.ShowDialog() == true && EditNavigationIsCurrent(navigation))
            {
                var value = dialog.Value;
                var token = lifetime.Token;
                await Task.Run(() => workspace.Store.SaveNameVariant(namedOwner, original, value.Display,
                    value.Kind, value.From, value.To, token), token);
                await ReloadAsync();
            }
            return;
        }
        if (operation == "identity" && owner is { } profileOwner)
        {
            var token = lifetime.Token;
            var observed = await Task.Run(() => workspace.Store.ReadPersonIdentity(profileOwner), token);
            if (!EditNavigationIsCurrent(navigation)) return;
            var dialog = new PersonIdentityDialog(observed) { Owner = this };
            if (dialog.ShowDialog() == true && EditNavigationIsCurrent(navigation))
            {
                var values = dialog.Value;
                await Task.Run(() => workspace.Store.SavePersonIdentity(profileOwner, observed, values, token), token);
                await ReloadAsync();
            }
            return;
        }
        if (operation == "merge-history" && owner is { } identity)
        {
            await ShowHistoryAsync(identity, navigation);
            return;
        }
        if (operation is "create-attach" or "attach" or "ignore" or "restore" && faces.Length == 0 ||
            operation is "split" or "dissociate" or "photo-dissociate" or "photo-reassign" && links.Length == 0)
        { Status.Text = "Sélectionnez au moins un élément compatible."; return; }
        PersonIdentity? observedIdentity = null;
        if (operation == "rename" && owner is { } renameOwner)
        {
            var token = lifetime.Token;
            observedIdentity = await Task.Run(() => workspace.Store.ReadPersonIdentity(renameOwner), token);
            if (!EditNavigationIsCurrent(navigation)) return;
            if (observedIdentity.DisplayName != selectedOwner?.PrimaryName)
            {
                await ReloadAsync();
                Status.Text = "Le nom principal a changé. Vérifiez la personne puis relancez le renommage.";
                return;
            }
        }
        string? text = null;
        if (operation is "create" or "create-attach" or "split" or "rename")
        {
            var input = new PersonNameDialog("Nom de la personne",
                operation is "create" or "create-attach" or "split",
                observedIdentity?.DisplayName) { Owner = this };
            if (input.ShowDialog() != true) return;
            text = input.Value;
        }
        if (operation != "create" && !EditNavigationIsCurrent(navigation)) return;
        if (operation == "confirm-auto")
        {
            await Task.Run(() => workspace.Store.ConfirmAutomaticFaces(selected, lifetime.Token), lifetime.Token);
            await ReloadAsync();
            return;
        }
        if (operation == "repair-portrait" && faces.Length == 1)
        {
            await Task.Run(() => workspace.Store.RepairPortraitAsync(faces[0], new ImageCatalog.Faces.FacePreviewExtractor(), lifetime.Token), lifetime.Token);
            return;
        }
        var changes = workspace.PrepareEdit(operation, operation == "attach" ? target : owner, target, currentPhoto, name, text, faces, links, selected, selectedOwner?.ExplicitRepresentativeFaceId, observedPhoto, observedIdentity, lifetime.Token);
        if (changes is null) { Status.Text = "Complétez la sélection et choisissez une personne si nécessaire."; return; }
        if (operation is "merge" or "split" or "dissociate" or "photo-dissociate" or "remove-name" or "ignore" or "photo-reassign" ||
            operation == "attach" && links.Length > 0 ||
            faces.Length > 1 && operation is "attach" or "create-attach" or "restore")
        {
            string detail = operation == "attach"
                ? $"Associer à {destinationLabel} ?\n" +
                    $"{selected.Count(f => f.PersonId == null)} nouveau(x) · {selected.Count(f => f.PersonId == target && !f.IsHumanConfirmed)} à confirmer · " +
                    $"{selected.Count(f => f.PersonId == target && f.IsHumanConfirmed)} inchangé(s)\n" +
                    $"{selected.Count(f => f.PersonId != null && f.PersonId != target)} transfert(s), dont " +
                    $"{selected.Count(f => f.PersonId != target && f.IsHumanConfirmed)} confirmé(s) manuellement. Les anciennes identités seront rejetées pour ces visages."
                : $"Appliquer cette modification à {int.Max(1, int.Max(faces.Length, links.Length))} élément(s) ?";
            if (MessageBox.Show(this, detail, "Confirmer la modification", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
        }
        if (operation != "create" && !EditNavigationIsCurrent(navigation)) return;
        reads.Cancel();
        Workspace.IsEnabled = false;
        try
        {
            var result = await Task.Run(changes, lifetime.Token);
            if (lifetime.IsCancellationRequested) return;
            if (result is { } personId && reads.NavigationGeneration == navigation) person = new(personId, text, null, 0);
            foreach (var request in portraits.Values.ToArray()) request.Cancel();
            await ReloadAsync();
        }
        finally { Workspace.IsEnabled = true; }
    }

    /// <summary>Loads a stored or reconstructable portrait only while its image container is realized.</summary>
    private void LoadPortrait(object sender, RoutedEventArgs e)
    {
        if (sender is Image image) UiTasks.Start(() => SetPortraitAsync(image), errors);
    }

    /// <summary>Cancels a realized image request if the item is unloaded.</summary>
    private void UnloadPortrait(object sender, RoutedEventArgs e)
    {
        if (sender is Image image) CancelPortrait(image);
    }

    /// <summary>Replaces a recycled image request with the newly bound item.</summary>
    private void ChangePortrait(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Image { IsLoaded: true } image) return;
        UiTasks.Start(() => SetPortraitAsync(image), errors);
    }

    /// <summary>Loads outside the dispatcher and checks the current container before assigning pixels.</summary>
    private async Task SetPortraitAsync(Image image)
    {
        CancelPortrait(image);
        if (image.DataContext is not IPortraitRow { PortraitId: { } id }) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        portraits[image] = request;
        try
        {
            var bitmap = await workspace.Portraits.ReadAsync(id, request.Token);
            if (!request.IsCancellationRequested && portraits.GetValueOrDefault(image) == request)
                image.Source = bitmap;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (portraits.GetValueOrDefault(image) == request) portraits.Remove(image); }
    }

    /// <summary>Clear pixels and cancel the outstanding request when recycling an image.</summary>
    private void CancelPortrait(Image image)
    {
        if (portraits.Remove(image, out var request)) request.Cancel();
        image.Source = null;
    }
}
