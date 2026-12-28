using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Features.StatusBar;
using ImageCatalog.Wpf.Features.Ribbon;
using ImageCatalog.Wpf.Infrastructure;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ImageCatalog.Wpf.Features.Search;

/// <summary>Coordinates one paged catalog view and delegates mutations to the existing workspaces.</summary>
public partial class SearchWindow : Window
{
    private readonly CatalogWorkspaceViewModel catalog;
    private readonly ThumbnailLoader thumbnails;
    private readonly string preferences;
    private Layout? layout;
    private readonly Action<string?> folders;
    private readonly Action<string> edit, linked;
    private readonly Func<Features.Analysis.SearchCampaign,Task> run;
    private readonly DispatcherTimer changes = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private CatalogStore? Store => catalog.Connection.FaceCatalog?.Store;
    private CatalogStore? observed;
    private CancellationTokenSource? active;
    private bool filling, closed, dirty, writing;
    private long writes;
    private const int PageSize = 80;
    private int offset;
    private Tile[] tiles = [];
    private Tile? selected;
    private long total;

    /// <summary>Stores local layout separately from the portable search definition.</summary>
    private sealed record Layout(double Width, double Height, double Left, double Right, int Mode, double Size, int Order, bool Desc);

    /// <summary>Maintains selection independently from virtualized row containers.</summary>
    private sealed class Tile(PhotoHit photo, int mode, int size, double width, ThumbnailLoader loader) : ViewModel
    {
        public PhotoHit Photo => photo;
        public ImageThumbnailViewModel<BitmapSource> Thumbnail { get; } = new(photo.Path,
            photo.Availability == PhotographAvailability.Available ? loader : new OfflineLoader(loader));
        public string Caption => string.IsNullOrWhiteSpace(photo.Title) ? photo.Name : photo.Title;
        public string Subline => photo.Availability == PhotographAvailability.Available ? photo.Date ?? photo.Name :
            photo.Availability == PhotographAvailability.Missing ? "Photo disparue" : "Support indisponible";
        public string More => $"{string.Join(", ",photo.Identities.Values)}  ·  {photo.Keywords}  ·  {photo.Path}";
        public Visibility Detailed => mode == 0 ? Visibility.Collapsed : Visibility.Visible;
        public Dock Side => mode == 1 ? Dock.Left : Dock.Top;
        public double Width => width;
        public double ImageWidth => mode == 1 ? double.Min(110, width/3) : width;
        public double Height => mode == 1 ? 76 : mode == 2 ? width * .7 : size * .72;
        public bool Selected { get; private set; }

        /// <summary>Updates only the visual highlight.</summary>
        internal void Select(bool value) { Selected = value; Notify(nameof(Selected)); }
    }

    /// <summary>Prevents an offline tile from falling through to an original decode.</summary>
    private sealed class OfflineLoader(ThumbnailLoader source) : IThumbnailLoader<BitmapSource>
    {
        /// <inheritdoc />
        public async Task<BitmapSource> LoadAsync(string path, CancellationToken token) =>
            await source.CachedAsync(path, token) ?? throw new IOException("Aucune miniature en cache.");

        /// <summary>A cache miss for a disconnected volume is normal, not a diagnostic per tile.</summary>
        public async IAsyncEnumerable<ThumbnailResult<BitmapSource>> StreamAsync(string path,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            if (await source.CachedAsync(path,token) is { } pixels)
                yield return new(new(path,new(0,0)),pixels,pixels.PixelWidth,pixels.PixelHeight,0,
                    ThumbnailSource.WindowsCache,ThumbnailQuality.Preview);
        }
    }

    /// <summary>Composes the workspace without opening directories or initializing inference engines.</summary>
    internal SearchWindow(CatalogWorkspaceViewModel catalog, ThumbnailLoader thumbnails, string dataPath,
        Command peopleCommand, Action<string?> folders, Action<string> edit, Action<string> linked, Func<Features.Analysis.SearchCampaign,Task> run)
    {
        this.catalog = catalog;
        this.thumbnails = thumbnails;
        this.folders = folders;
        this.edit = edit;
        this.linked = linked;
        this.run = run;
        preferences = Path.Combine(dataPath, "search-layout.json");
        InitializeComponent();
        DataContext = catalog;
        ConfigureRibbon(peopleCommand);
        InitializeCriteria();
        Mode.SelectedIndex = 0;
        thumbnails.OpenAcrossDirectories();
        Gallery.SizeChanged += (_, e) => { if (e.WidthChanged) ArrangeTiles(); };
        Mode.SelectionChanged += (_, _) => ArrangeTiles();
        SizeSlider.ValueChanged += (_, _) => ArrangeTiles();
        changes.Tick += (_, _) =>
        {
            if (observed != null && writes != observed.WriteCount)
            {
                writes = observed.WriteCount;
                dirty = true;
            }
            if (!dirty || active != null || catalog.IsIndexing || catalog.IsAnalysisRunning?.Invoke() == true) return;
            dirty = false;
            RefreshData();
        };
        Loaded += Initialize;
        Closed += Shutdown;
        Closing += PrepareClosing;
    }

    private readonly List<Command> connectedCommands = [];

    /// <summary>Groups application actions using the same ribbon as the folder and people workspaces.</summary>
    private void ConfigureRibbon(Command peopleCommand)
    {
        /// <summary>Rechecks catalog availability on each connection transition.</summary>
        Command Connected(Action action)
        {
            var command = new Command(action, () => Store != null);
            connectedCommands.Add(command);
            return command;
        }
        Actions.RestoreCollapseState("SearchRibbonCollapsed");
        Actions.Tabs.Add(new("Recherche", [
            new("Catalogue", [
                new("catalog.open", "Ouvrir", "Ouvrir ou changer de catalogue", RibbonIcon.Folder, catalog.Open),
                new("catalog.create", "Créer", "Créer un catalogue", RibbonIcon.Index, catalog.Create)]),
            new("Résultats", [
                new("search.run", "Rechercher", "Appliquer les critères", RibbonIcon.Search, Connected(() => QueueSearch(false))),
                new("search.clear", "Effacer", "Réinitialiser les critères", RibbonIcon.Restore, Connected(() => Reset(this,new()))),
                new("search.refresh", "Actualiser", "Actualiser les résultats", RibbonIcon.Refresh, Connected(() => RefreshData())),
                new("search.cancel", "Annuler", "Annuler la recherche", RibbonIcon.Stop, Connected(() => CancelSearch(this,new())))]),
            new("Indexation", [
                new("folder.open", "Répertoires", "Indexer les répertoires", RibbonIcon.Folder, new Command(() => folders(null))),
                new("people.open", "Personnes", "Gérer les personnes", RibbonIcon.People, peopleCommand)]),
            new("Application", [
                new("app.settings", "Paramètres", "Ouvrir les préférences", RibbonIcon.Settings, catalog.Connection.Settings.Edit)])
        ]));
    }

    /// <summary>Restores local preferences before the first query.</summary>
    private async void Initialize(object sender, RoutedEventArgs args)
    {
        try
        {
            if (File.Exists(preferences) && JsonSerializer.Deserialize<Layout>(await File.ReadAllTextAsync(preferences)) is { } saved)
            {
                Width = double.Clamp(saved.Width, MinWidth, double.Max(MinWidth, SystemParameters.WorkArea.Width));
                Height = double.Clamp(saved.Height, MinHeight, double.Max(MinHeight, SystemParameters.WorkArea.Height));
                LeftPane.Width = new(double.Clamp(saved.Left, 205, Width * .32));
                RightPane.Width = new(double.Clamp(saved.Right, 205, Width * .32));
                Mode.SelectedIndex = int.Clamp(saved.Mode,0,2);
                SizeSlider.Value = saved.Size;
                Order.SelectedIndex = int.Clamp(saved.Order,0,5);
                Descending.IsChecked = saved.Desc;
            }
        }
        catch (Exception ex) { Fail(ex); }
        if (closed) return;
        catalog.Connection.PropertyChanged += ConnectionChanged;
        catalog.PropertyChanged += CampaignChanged;
        changes.Start();
        Connect();
    }

    /// <summary>Protects a pending album, then captures the layout while the window still has bounds.</summary>
    private void PrepareClosing(object? sender, CancelEventArgs args)
    {
        if (writing)
        {
            args.Cancel = true;
            Message.Text = "Enregistrement de l’album en cours.";
            return;
        }
        if (RestoreBounds.IsEmpty) return;
        layout = new(RestoreBounds.Width, RestoreBounds.Height, LeftPane.ActualWidth, RightPane.ActualWidth,
            Mode.SelectedIndex, SizeSlider.Value, Order.SelectedIndex, Descending.IsChecked == true);
    }

    /// <summary>Saves the layout captured by the last closing request.</summary>
    private void SaveLayout()
    {
        if (layout == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(preferences)!);
            File.WriteAllText(preferences, JsonSerializer.Serialize(layout));
        }
        catch (Exception ex) { Fail(ex); }
    }

    /// <summary>Releases subscriptions, work and visible pixels before shutdown.</summary>
    private void Shutdown(object? sender, EventArgs args)
    {
        closed = true;
        changes.Stop();
        ClearScope();
        active?.Cancel();
        suggestions?.Cancel();
        catalog.Connection.PropertyChanged -= ConnectionChanged;
        catalog.PropertyChanged -= CampaignChanged;
        if (observed != null) observed.PeopleChanged -= PeopleChanged;
        foreach (var tile in tiles) tile.Thumbnail.Retire();
        _ = thumbnails.CloseDirectoryAsync();
        SaveLayout();
    }

    /// <summary>Queues a single refresh for a burst of committed writes.</summary>
    internal void InvalidateResults() => dirty = true;

    /// <summary>Marshals background notifications to the shared dispatcher.</summary>
    private void PeopleChanged(CatalogPeopleChange change) => Dispatcher.InvokeAsync(InvalidateResults);

    /// <summary>Coalesces the completion of folder campaigns.</summary>
    private void CampaignChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(catalog.IsIndexing) && !catalog.IsIndexing) InvalidateResults();
    }

    /// <summary>Detaches the previous catalog before displaying any new result.</summary>
    private void ConnectionChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(catalog.Connection.FaceCatalog)) Connect();
    }

    /// <summary>Resets catalog-specific identities and selections.</summary>
    private void Connect()
    {
        ClearScope();
        active?.Cancel();
        suggestions?.Cancel();
        if (observed != null) observed.PeopleChanged -= PeopleChanged;
        observed = Store;
        foreach (var command in connectedCommands) command.Refresh();
        writes = observed?.WriteCount ?? 0;
        if (observed != null) observed.PeopleChanged += PeopleChanged;
        thumbnails.InvalidateOriginals(_ => true);
        Roots.ItemsSource = null;
        Albums.ItemsSource = null;
        AlbumName.Clear();
        Term.ItemsSource = null;
        Apply(new(Order: (PhotoOrder)Order.SelectedIndex, Descending: Descending.IsChecked == true));
        offset = 0;
        Display(new(0, []), null);
        Message.Text = "Créez ou ouvrez un catalogue pour rechercher des photos.";
        RefreshData();
    }

    /// <summary>Loads lookup data off the dispatcher and preserves still-selected scopes.</summary>
    private async void RefreshData(Guid? album = null)
    {
        if (Store is not { } store || closed) return;
        long serial = ++lookup;
        try
        {
            var idsToRefresh = people.Select(x => x.Id).Distinct().ToArray();
            var data = await Task.Run(() =>
            {
                List<CatalogStorageRoot> roots = [];
                while (true)
                {
                    var batch = store.ListStorageRoots(roots.Count, 100);
                    roots.AddRange(batch);
                    if (batch.Count < 100) break;
                }
                Dictionary<Guid,string> names = [];
                foreach (var id in idsToRefresh)
                {
                    try { names[id] = store.PersonNames(store.ResolvePersonId(id)).FirstOrDefault()?.DisplayName ?? "Sans nom"; }
                    catch (InvalidOperationException) { names[id] = "Personne supprimée"; }
                }
                return (roots, albums: store.Albums(), names);
            });
            if (Store != store || closed || serial != lookup) return;
            for (int i = 0; i < people.Count; i++)
                if (data.names.TryGetValue(people[i].Id, out var label)) people[i] = (people[i].Group, people[i].Id, label);
            Chips();
            var ids = Roots.SelectedItems.Cast<CatalogStorageRoot>().Select(r => r.StorageRootId).ToHashSet();
            album ??= (Albums.SelectedItem as AlbumInfo)?.Id;
            filling = true;
            Roots.ItemsSource = data.roots;
            foreach (var root in data.roots.Where(r => ids.Contains(r.StorageRootId))) Roots.SelectedItems.Add(root);
            Albums.ItemsSource = data.albums;
            Albums.SelectedItem = data.albums.FirstOrDefault(a => a.Id == album);
            filling = false;
            QueueSearch(false, null, true);
        }
        catch (Exception ex) { filling = false; if (Store == store && serial == lookup) Fail(ex); }
    }
    private long lookup;

    /// <summary>Cancels superseded queries and publishes only the latest generation. A null start keeps the displayed page.</summary>
    private async void QueueSearch(bool delayed = true, int? start = 0, bool preserve = false)
    {
        if (closed || filling || Store is not { } store) return;
        active?.Cancel();
        using var request = new CancellationTokenSource();
        active = request;
        var id = selected?.Photo.Id;
        Next.IsEnabled = Back.IsEnabled = false;
        Message.Text = "Recherche…";
        try
        {
            if (delayed) await Task.Delay(320, request.Token);
            var query = Capture();
            int skip = start ?? offset;
            var page = await Task.Run(() => store.FindPhotos(query, skip, PageSize, request.Token, anchor: preserve ? id : null), request.Token);
            if (active != request || request.IsCancellationRequested || Store != store) return;
            if (page.Offset > 0 && page.Total <= page.Offset) { QueueSearch(false); return; }
            // A cancelled or failed request must leave the displayed page as the reference for navigation.
            offset = page.Offset;
            AcceptScope(query);
            Display(page, id);
            Message.Text = total == 0 ? "Aucune photo ne correspond à ces critères." : $"{total:N0} photographies · catalogue local";
        }
        catch (Exception) when (request.IsCancellationRequested) { }
        catch (Exception ex) { if (active == request) Fail(ex); }
        finally
        {
            if (active == request)
            {
                active = null;
                Back.IsEnabled = offset > 0;
                Next.IsEnabled = tiles.Length > 0 && offset + tiles.Length < total;
            }
        }
    }

    /// <summary>Releases previous realizations and restores selection by persistent identity.</summary>
    private void Display(PhotoPage page, Guid? id)
    {
        total = page.Total;
        ArrangeTiles(page.Photos, id);
        Back.IsEnabled = offset > 0;
        Next.IsEnabled = offset + tiles.Length < total;
        Count.Text = total == 0 ? "0 résultat" : $"{offset + 1} – {offset + tiles.Length} / {total:N0}";
    }

    /// <summary>Virtualizes rows of tiles using the same realization lifetime as the folder gallery.</summary>
    private void ArrangeTiles(List<PhotoHit>? hits = null, Guid? id = null)
    {
        if (closed) return;
        hits ??= tiles.Select(t => t.Photo).ToList();
        id ??= selected?.Photo.Id;
        foreach (var item in tiles) item.Thumbnail.Retire();
        double width = double.Max(150, Gallery.ActualWidth - 48);
        int size = (int)SizeSlider.Value;
        int columns = Mode.SelectedIndex == 0 ? int.Max(1, (int)(width / (size + 12))) : 1;
        tiles = hits.Select(h => new Tile(h, Mode.SelectedIndex, size, width / columns - 12, thumbnails)).ToArray();
        Gallery.ItemsSource = tiles.Chunk(columns).ToArray();
        Select(tiles.FirstOrDefault(t => t.Photo.Id == id) ?? tiles.FirstOrDefault());
    }

    /// <summary>Displays cached metadata independently of original availability.</summary>
    private void Select(Tile? item)
    {

        selected = item;
        Highlight();
        var hit = item?.Photo;
        FileActions.IsEnabled = hit?.Availability == PhotographAvailability.Available;
        Linked.IsEnabled = hit != null;
        Caption.Text = item?.Caption ?? "Aucune sélection";
        Availability.Text = hit?.Availability switch
        {
            PhotographAvailability.Unavailable => "Support indisponible à la dernière vérification",
            PhotographAvailability.Missing => "Photo disparue à la dernière vérification",
            PhotographAvailability.Available => "Accessible à la dernière vérification",
            _ => ""
        };
        Related.Children.Clear();
        Details.Text = "";
        if (hit == null) return;
        foreach (var (id, name) in hit.Identities)
        {
            var button = new Button { Content = name, ToolTip = $"Toutes les photos de {name} · {id}" };
            button.Click += (_, _) =>
            {
                Apply(new(People: new([id], [], [])), new() { [id] = name });
                QueueSearch(false);
            };
            Related.Children.Add(button);
        }
        string analysis = hit.Analysis switch
        {
            AnalysisPresence.Present => "Analyse présente", AnalysisPresence.Absent => "Sans analyse", _ => "Analyse non vérifiée"
        };
        Details.Text = $"{hit.Date ?? "Date inconnue"}\n{hit.Width} × {hit.Height} px · orientation {hit.Orientation}\n{analysis}\n\n" +
            $"{hit.Description}\n\nMots-clés\n{hit.Keywords}\n\n{hit.Path}\n\n";
        if (hit.Facts != null)
        {
            using var json = JsonDocument.Parse(hit.Facts);
            Details.Text += string.Join("\n", json.RootElement.EnumerateObject().Select(f => $"{f.Name} · {f.Value}"));
        }
    }

    /// <summary>Transfers a recycled container to its new thumbnail owner.</summary>
    private void ReplacePreview(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not Image { IsLoaded: true }) return;
        (args.OldValue as ImageThumbnailViewModel<BitmapSource>)?.Unrealize();
        (args.NewValue as ImageThumbnailViewModel<BitmapSource>)?.Realize();
    }

    /// <summary>Attaches only visible preview requests.</summary>
    private void Realize(object sender, RoutedEventArgs args) => ((sender as FrameworkElement)?.DataContext as ImageThumbnailViewModel<BitmapSource>)?.Realize();
    /// <summary>Releases recycled preview requests.</summary>
    private void Release(object sender, RoutedEventArgs args) => ((sender as FrameworkElement)?.DataContext as ImageThumbnailViewModel<BitmapSource>)?.Unrealize();
    /// <summary>Highlights the clicked result.</summary>
    private void SelectPhoto(object sender, RoutedEventArgs args) => Choose((Tile)((Button)sender).DataContext);
    /// <summary>Opens a large preview on double click.</summary>
    private void OpenPhoto(object sender, RoutedEventArgs args) { SelectPhoto(sender,args); Enlarge(sender,args); }
    /// <summary>Runs without debounce.</summary>
    private void SearchNow(object sender, RoutedEventArgs args) => QueueSearch(false);
    /// <summary>Clears the current query.</summary>
    private void Reset(object sender, RoutedEventArgs args) { Apply(new()); QueueSearch(false); }
    /// <summary>Stops a pending query.</summary>
    private void CancelSearch(object sender, RoutedEventArgs args) { collecting?.Cancel(); active?.Cancel(); Message.Text = "Recherche annulée."; }
    /// <summary>Goes to the next page.</summary>
    private void PageNext(object sender, RoutedEventArgs args) => QueueSearch(false, offset + PageSize);
    /// <summary>Goes to the previous page.</summary>
    private void PageBack(object sender, RoutedEventArgs args) => QueueSearch(false, int.Max(0, offset - PageSize));
    /// <summary>Reveals the selected folder.</summary>
    private void OpenFolder(object sender, RoutedEventArgs args) { if (selected != null) folders(Path.GetDirectoryName(selected.Photo.Path)); }
    /// <summary>Delegates to the R7 session.</summary>
    private void Edit(object sender, RoutedEventArgs args) { if (selected != null) edit(selected.Photo.Path); }
    /// <summary>Opens the shared person consultation.</summary>
    private void ShowPeople(object sender, RoutedEventArgs args) { if (selected != null) linked(selected.Photo.Path); }
    /// <summary>Passes the selected file to Explorer without shell interpolation.</summary>
    private void Explorer(object sender, RoutedEventArgs args)
    {
        try { if (selected != null) Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", selected.Photo.Path } }); }
        catch (Exception ex) { Fail(ex); }
    }

    /// <summary>Uses the shared bounded detail decoder only on explicit request.</summary>
    private async void Enlarge(object sender, RoutedEventArgs args)
    {
        if (selected is not { } item || !FileActions.IsEnabled) return;
        var image = new Image { Source = item.Thumbnail.Preview };
        var dialog = new Window { Owner = this, Title = item.Photo.Path, Content = image, Width = 960, Height = 720 };
        using var source = new CancellationTokenSource();
        EventHandler stop = (_, _) => source.Cancel();
        dialog.Closed += stop;
        dialog.Show();
        try
        {
            var stamp = await thumbnails.ProbeAsync(item.Photo.Path,source.Token);
            var result = await thumbnails.ReadDetailAsync(new(item.Photo.Path,stamp), 2048,source.Token);
            if (!source.IsCancellationRequested) image.Source = result.Pixels;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { dialog.Close(); Fail(ex); }
        finally { dialog.Closed -= stop; }
    }

    /// <summary>Shows the selected definition name.</summary>
    private void AlbumSelected(object sender, SelectionChangedEventArgs args)
    {
        if (!filling && Albums.SelectedItem is AlbumInfo item) AlbumName.Text = item.Name;
    }

    /// <summary>Performs an explicit version-checked album operation on the captured store.</summary>
    private async void AlbumAction(object sender, RoutedEventArgs args)
    {
        if (Store is not { } store || writing) return;
        var previous = Albums.SelectedItem as AlbumInfo;
        string action = (string)((Button)sender).Tag;
        string name = AlbumName.Text;
        if (previous == null && action != "new") { Message.Text = "Choisissez un album."; return; }
        if (action == "delete" && MessageBox.Show(this, $"Supprimer l’album « {previous!.Name} » ?", "Albums",
            MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        writing = true;
        try
        {
            if (action == "open")
            {
                var definition = await Task.Run(() => store.ReadAlbum(previous!));
                var names = await Task.Run(() => definition.Search.People is not { } p ? [] :
                    p.All.Concat(p.Any).Concat(p.None).Distinct().ToDictionary(id => id,
                        id => store.PersonNames(store.ResolvePersonId(id)).FirstOrDefault()?.DisplayName ?? id.ToString()));
                if (closed || store != Store) return;
                if (definition.Search.Roots?.Except(Roots.Items.Cast<CatalogStorageRoot>().Select(r => r.StorageRootId)).Any() == true)
                    throw new InvalidOperationException("Une racine de cet album est absente. Actualisez le catalogue.");
                Apply(definition.Search,names);
                Mode.SelectedIndex = definition.View;
                SizeSlider.Value = definition.Size;
                QueueSearch(false);
                return;
            }
            if (action == "delete") await Task.Run(() => store.DeleteAlbum(previous!));
            else
            {
                var definition = action is "rename" or "copy" ? await Task.Run(() => store.ReadAlbum(previous!)) :
                    new AlbumDefinition(Capture(),Mode.SelectedIndex,(int)SizeSlider.Value);
                if (Store != store || closed) return;
                if (action == "copy" && name == previous!.Name) name += " — copie";
                previous = await Task.Run(() => store.SaveAlbum(name, definition, action is "new" or "copy" ? null : previous));
            }
            if (Store != store || closed) return;
            AlbumName.Text = action == "delete" ? "" : name;
            RefreshData(previous?.Id);
        }
        catch (Exception ex) { if (Store == store && !closed) Fail(ex); }
        finally { writing = false; }
    }

    /// <summary>Opens the existing exception history.</summary>
    private void Errors(object sender, RoutedEventArgs args) => new FailureWindow(FailureHistory.Shared.Snapshot()) { Owner = this }.Show();

    /// <summary>Reports failures without disabling other workspaces.</summary>
    private void Fail(Exception error)
    {
        FailureHistory.Shared.Report(error, "Recherche");
        Message.Text = (error switch
        {
            Microsoft.Data.Sqlite.SqliteException => "Erreur SQLite",
            ArgumentException or FormatException or OverflowException => "Requête invalide",
            FileNotFoundException => "Photo disparue",
            IOException => "Accès indisponible",
            _ => "Recherche"
        }) + " · " + error.Message;
    }
}
