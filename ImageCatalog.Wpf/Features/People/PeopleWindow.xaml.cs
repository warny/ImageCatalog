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
    private readonly PeopleCountsService<(long People, long Unnamed, long AnonymousFaces, long IgnoredFaces, long Unknown)> counts;
    private readonly System.Windows.Threading.DispatcherTimer countTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };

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
        ConnectContexts();
        catalog.PropertyChanged += OnCampaignChanged;
        Actions.RestoreCollapseState("PeopleRibbonCollapsed");
        foreach (var list in new[] { People, Names, ViewerFaces, PhotoAssociations, Photos })
            list.SelectionChanged += (_, _) => RefreshEdits();
        ConnectGallery();
        Details.SelectionChanged += (_, _) => RefreshEdits();
        ConnectRefreshTimers();
        store.PeopleChanged += OnPeopleChanged;
        Loaded += (_, _) => UiTasks.Start(InitializeAsync, errors);
        Closed += (_, _) => Release();
    }

    /// <summary>Follows the directory or detail area that last received a pointer or keyboard interaction.</summary>
    private void ConnectContexts()
    {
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
    }

    /// <summary>Applies the saved gallery preferences, then follows its changes and selection.</summary>
    private void ConnectGallery()
    {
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
    }

    /// <summary>Delays the refreshes of the page and counts until the catalog is quiet.</summary>
    private void ConnectRefreshTimers()
    {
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
    }

    /// <summary>Stops every subscription, timer and read owned by the window.</summary>
    private void Release()
    {
        RetireMenu();
        gallerySaveTimer.Stop();
        Faces.CloseImages();
        UiTasks.Start(catalog.Connection.Settings.SavePeopleGalleryAsync, errors);
        refreshTimer.Stop();
        countTimer.Stop();
        workspace.Store.PeopleChanged -= OnPeopleChanged;
        catalog.PropertyChanged -= OnCampaignChanged;
        reads.Dispose();
        fallbackReads.Dispose();
        AssociationPreview.SetPhoto(null, null, []);
        lifetime.Cancel();
        foreach (var request in portraits.Values) request.Cancel();
        lifetime.Dispose();
        workspace.Dispose();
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
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send, () => RetireSource(change.PhotographPath));
        if (change.Kind == CatalogPeopleChangeKind.Portrait)
            Dispatcher.BeginInvoke(() => ReloadPortraits(change.FaceOccurrenceIds));
        if (catalog.IsIndexing)
        {
            Interlocked.Exchange(ref countsPending, 1);
            if (catalog.IsIndexing) return;
        }
        Dispatcher.BeginInvoke(() => ScheduleRefresh(countsChanged: change.Kind is not CatalogPeopleChangeKind.Portrait));
    }

    /// <summary>Removes the regions and pixels of a photograph whose detection changed.</summary>
    private void RetireSource(string? path)
    {
        if (lifetime.IsCancellationRequested) return;
        technicalGeneration++;
        activeComparison?.Close();
        Faces.RetireSource(path);
        AssociationPreview.RetireSource(path);
        workspace.ValidationImages.InvalidateSource(path);
    }

    /// <summary>Reloads the displayed portraits that were just written.</summary>
    private void ReloadPortraits(IReadOnlyCollection<Guid> occurrences)
    {
        if (lifetime.IsCancellationRequested) return;
        foreach (var id in occurrences) Faces.ReloadOccurrence(id);
        if (ViewerFaces.SelectedItem is FaceRow selected && occurrences.Contains(selected.Summary.FaceOccurrenceId))
            UpdateViewerSelection();
    }

    /// <summary>Restarts the refresh delays, or defers them until the current campaign completes.</summary>
    private void ScheduleRefresh(bool countsChanged)
    {
        if (lifetime.IsCancellationRequested) return;
        if (catalog.IsIndexing) { Interlocked.Exchange(ref countsPending, 1); return; }
        refreshTimer.Stop();
        refreshTimer.Start();
        if (!countsChanged) return;
        counts.Invalidate();
        countTimer.Stop();
        countTimer.Start();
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
