using System.IO;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Features.People;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Features.Ribbon;

namespace ImageCatalog.Wpf.WindowsTests;

internal static partial class Program
{
    /// <summary>Exercises the production WPF-to-worker handoff with real conflict controls and SQLite.</summary>
    private static async Task CheckMergeDispatcherAsync(string folder)
    {
        var store = CatalogStore.Create(Path.Combine(folder, "merge.imc"));
        foreach (bool conflicts in new[] { false, true })
        {
            var source = conflicts ? store.CreatePerson("1970-01-01", "Source") : store.CreatePerson();
            var target = conflicts ? store.CreatePerson("1980-01-01", "Destination") : store.CreatePerson();
            if (conflicts)
            {
                store.AddPersonName(source, "Nom source", primary: true);
                store.AddPersonName(target, "Nom destination", primary: true);
            }
            var preview = store.PreviewPersonMerge(source, target);
            var dialog = new PersonMergeReview(preview);
            try
            {
                var panel = (StackPanel)((ScrollViewer)dialog.Content).Content;
                var choices = panel.Children.OfType<ComboBox>().ToArray();
                Check(choices.Length == (conflicts ? 2 : 0), "Only conflicting fields need decisions.");
                if (conflicts)
                {
                    choices[0].SelectedIndex = (int)PersonMergeChoice.Source;
                    choices[1].SelectedIndex = (int)PersonMergeChoice.Combine;
                    panel.Children.OfType<CheckBox>().Single().IsChecked = true;
                }
                await PeopleWindow.CommitMergeAsync(store, preview, dialog, default);
                Check(store.ResolvePersonId(source) == target && store.PersonOperations(source).Count == 1,
                    "The worker commits the reviewed merge exactly once without reading dispatcher controls.");
                if (conflicts)
                {
                    var merged = store.ReadPersonIdentity(target);
                    Check(merged.BirthDate == "1970-01-01" && merged.Notes?.Contains("Source") == true &&
                        merged.Notes.Contains("Destination") && merged.DisplayName == "Nom source",
                        "The transaction receives the selected birth date, combined notes and source name.");
                }
            }
            finally { dialog.Close(); }
        }
    }

    /// <summary>Checks the actual WPF workspace, asynchronous catalog load and virtualized selection controls.</summary>
    private static async Task CheckPeopleWorkspaceAsync(bool background)
    {
        var folder = Directory.CreateTempSubdirectory("imagecatalog-people-window-");
        try
        {
            await CheckMergeDispatcherAsync(folder.FullName);
            var store = CatalogStore.Create(Path.Combine(folder.FullName, "people.imc"));
            string imagePath = Path.Combine(folder.FullName, "validation.png");
            using (var picture = new ImageMagick.MagickImage(ImageMagick.MagickColors.Coral, 120, 80))
                picture.Write(imagePath);
            var root = store.GetOrAddRoot(folder.FullName);
            await new CatalogIndexer(store, root).RunAsync([imagePath], default);
            var photo = store.FindPhotographId(imagePath)!.Value;
            var detected = store.ImportDetection(photo, PhotoFaceDetection.FromInference(imagePath, SourceStamp.Read(imagePath),
                120, 80, "test-model", [new(new(.1f, .2f, .2f, .4f), .82f), new(new(.6f, .2f, .2f, .4f), .91f)]));
            foreach (var face in detected)
                await store.RepairPortraitAsync(face.FaceOccurrenceId, new ImageCatalog.Faces.FacePreviewExtractor(), default);
            var jeanne = store.CreatePersonWithFaces("Jeanne", detected.Select(face => face.FaceOccurrenceId).ToArray());
            store.CreatePersonWithFaces(null, []);
            using var directory = new DirectorySession(new DirectoryBrowser());
            var errors = new PeopleErrorPresenter();
            var settings = new SettingsViewModel(new PreferencesStore(Path.Combine(folder.FullName, "preferences.json")),
                new PeopleSettingsDialog(), errors);
            using var catalog = new CatalogWorkspaceViewModel(new PeopleCatalogLocation(store.Path), directory, settings, errors);
            await catalog.Connection.InitializeAsync();
            var window = new PeopleWindow(catalog, store, new FaceDetectionCache(),
                new FaceDetectionRestoreService("test-model"), errors) { ShowActivated = !background };
            try
            {
                window.Show();
                var people = (ListBox)window.FindName("People");
                var faces = (FacePortraitGallery)window.FindName("Faces");
                var rows = (ListBox)faces.FindName("Rows");
                await WaitAsync(() => people.Items.Count == 2);
                var state = (ComboBox)window.FindName("StateFilter");
                Check(state.Items.Count == 3 && state.SelectedIndex == 0, "Directory visibility is independent of name availability.");
                state.SelectedIndex = 1;
                await WaitAsync(() => people.Items.Count == 0);
                await Task.Run(() => store.ChangePersonState(store.ReviewPersonState(jeanne), PersonState.Unknown));
                await WaitAsync(() => people.Items.Count == 1 && ((PersonRow)people.Items[0]).Summary.PersonId == jeanne);
                state.SelectedIndex = 2;
                await WaitAsync(() => people.Items.Count == 2);
                await Task.Run(() => store.ChangePersonState(store.ReviewPersonState(jeanne), PersonState.Active));
                await WaitAsync(() => people.Items.OfType<PersonRow>().All(row => row.Summary.State == PersonState.Active) && people.Items.Count == 2);
                state.SelectedIndex = 0;
                await WaitAsync(() => people.Items.Count == 2);
                var pendingRibbon = (RibbonView)window.FindName("Actions");
                var pendingEdit = pendingRibbon.VisibleTabs[1].Groups.SelectMany(group => group.Items)
                    .Single(item => item.CommandId == "people.identity");
                people.SelectedIndex = 0;
                Check(!pendingEdit.Command.CanExecute(null), "Editing remains unavailable before the new person's page publishes.");
                await WaitAsync(() => ((RibbonView)window.FindName("Actions")).VisibleTabs.Count > 5);
                Check(VirtualizingPanel.GetIsVirtualizing(rows) &&
                    VirtualizingPanel.GetVirtualizationMode(rows) == VirtualizationMode.Recycling,
                    "People workspace uses native multi-selection and virtualized recycling.");
                var presentation = (ComboBox)faces.FindName("Presentation");
                var crop = (Slider)faces.FindName("Crop");
                var zoom = (Slider)faces.FindName("Zoom");
                Check(presentation.Items.Count == 3 && presentation.SelectedIndex == 0 && crop.IsEnabled,
                    "Validation starts with expanded portraits and enables its independent crop slider.");
                presentation.SelectedIndex = 2;
                Check(!crop.IsEnabled && zoom.IsEnabled, "Full photos keep tile sizing without enabling the crop slider.");
                presentation.SelectedIndex = 0;
                Check(crop.IsEnabled && faces.FindName("Sort") is ComboBox { Items.Count: 3 },
                    "Expanded portraits restore the crop control and expose the three sort modes.");
                var ribbon = (RibbonView)window.FindName("Actions");
                Check(ribbon.VisibleTabs.Take(5).Select(tab => tab.Title).SequenceEqual(
                    ["Accueil", "Personnes", "Associations", "Traitements", "Affichage"]),
                    "The People ribbon exposes the five command tabs.");
                var commands = ribbon.VisibleTabs.Take(5).SelectMany(tab => tab.Groups).SelectMany(group => group.Items).ToArray();
                Check(commands.Select(item => item.CommandId).Distinct().Count() == commands.Length &&
                    commands.All(item => !string.IsNullOrWhiteSpace(item.CommandId) && !string.IsNullOrWhiteSpace(item.Label) &&
                        !string.IsNullOrWhiteSpace(item.Description) && item.Description != item.Label &&
                        !System.Windows.Media.Geometry.Parse(item.IconPath).IsEmpty()),
                    "Every ribbon command has a distinct ID, meaningful help and a valid vector icon.");
                Check(new[] { "unknown", "visible", "delete", "review", "candidates", "attach", "veto" }
                    .All(id => commands.Any(item => item.CommandId == "people." + id)) &&
                    !commands.Any(item => item.CommandId is "people.reassign" or "people.undelete"),
                    "Lifecycle and review commands are available and face assignment has a single entry point.");
                var delete = commands.Single(item => item.CommandId == "people.delete");
                Check(pendingRibbon.VisibleTabs.Last().Groups.SelectMany(g => g.Items).Contains(delete),
                    "The person tools reuse the permanent deletion command.");
                if (!background)
                {
                    window.Activate();
                    await WaitAsync(() => window.IsActive && people.ItemContainerGenerator.ContainerFromIndex(1) is ListBoxItem { IsVisible: true });
                    var target = (ListBoxItem)people.ItemContainerGenerator.ContainerFromIndex(1);
                    var expectedPerson = ((PersonRow)target.Content).Summary.PersonId;
                    NativeInput.RightClick(window, target);
                    await WaitAsync(() => window.ActiveMenu?.IsOpen == true);
                    Check(((PersonRow)people.SelectedItem).Summary.PersonId == expectedPerson &&
                        window.ActiveMenu!.Items.OfType<MenuItem>().Last() is { Tag: "people.delete", IsEnabled: true },
                        "Right-click changes the actual person before offering permanent deletion.");
                    window.ActiveMenu!.IsOpen = false;
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        await WaitAsync(() => window.ActiveMenu is null && window.IsActive);
                        people.UpdateLayout();
                        var selectedRow = (ListBoxItem)people.ItemContainerGenerator.ContainerFromIndex(people.SelectedIndex);
                        selectedRow.Focus();
                        await WaitAsync(() => selectedRow.IsKeyboardFocused);
                        if (attempt == 0) NativeInput.Press(window, selectedRow, Key.Apps);
                        else NativeInput.ShiftF10(window, selectedRow);
                        await WaitAsync(() => window.ActiveMenu?.IsOpen == true);
                        var popup = window.ActiveMenu!;
                        var firstAction = popup.Items.OfType<MenuItem>().First();
                        await WaitAsync(() => firstAction.IsVisible);
                        firstAction.Focus();
                        await WaitAsync(() => firstAction.IsKeyboardFocused);
                        window.RefreshMenu();
                        NativeInput.Press(window, firstAction, Key.Down);
                        await WaitAsync(() => popup.IsKeyboardFocusWithin && !firstAction.IsKeyboardFocused);
                        Check(popup.IsOpen && ((PersonRow)people.SelectedItem).Summary.PersonId == expectedPerson,
                            "Keyboard navigation inside the menu preserves the actual identity.");
                        popup.IsOpen = false;
                    }
                }
                people.UpdateLayout();
                var firstRow = (ListBoxItem)people.ItemContainerGenerator.ContainerFromIndex(0);
                var otherRow = (ListBoxItem)people.ItemContainerGenerator.ContainerFromIndex(1);
                var previous = window.OpenMenuAsync(people, (ListBoxItem)people.ItemContainerGenerator.ContainerFromIndex(1 - people.SelectedIndex), false);
                var latest = window.OpenMenuAsync(people, people.SelectedIndex == 1 ? firstRow : otherRow, true);
                await Task.WhenAll(previous, latest);
                var observedMenu = window.ActiveMenu!;
                window.RefreshMenu();
                Check(observedMenu.IsOpen && window.ActiveMenu == observedMenu,
                    "The last menu survives a command refresh after overlapping requests.");
                var staleDelete = observedMenu.Items.OfType<MenuItem>().Last().Command;
                people.SelectedIndex = 1 - people.SelectedIndex;
                Check(!observedMenu.IsOpen && !staleDelete.CanExecute(null), "A stale menu cannot target the next person.");
                await WaitAsync(() => pendingEdit.Command.CanExecute(null));
                var treatments = commands.Where(item => item.CommandId is "catalog.index-people" or "people.embeddings"
                    or "people.group" or "people.recognize" or "people.review-links" or "people.consolidate").ToArray();
                var scope = (ComboBox)window.FindName("ScopePicker");
                Check(treatments.Length == 6 && scope.Items.Count == 3 && scope.SelectedIndex == 0 &&
                    commands.Any(item => item.CommandId == "people.recognition-settings"),
                    "The native workspace exposes all treatments, scopes and recognition settings.");
                Check(commands.Any(item => item.CommandId == "people.sync-xmp") &&
                    window.FindName("SimulateExport") is CheckBox { IsChecked: true } &&
                    window.FindName("ExportHuman") is CheckBox { IsChecked: true } &&
                    window.FindName("ExportSolid") is CheckBox { IsChecked: false } &&
                    window.FindName("ExportIds") is CheckBox { IsChecked: false },
                    "Identity synchronization starts in simulation mode without automatic links or identifiers.");
                var settingsWindow = new SettingsWindow(new SettingsEditor(settings.Current,
                    new PreferencesStore(Path.Combine(folder.FullName, "recognition-settings.json"))));
                Check(settingsWindow.FindName("SFaceModelBox") is TextBox && settingsWindow.FindName("AdmissionBox") is TextBox &&
                    settingsWindow.FindName("ReliableBox") is TextBox && settingsWindow.FindName("MarginBox") is TextBox,
                    "The native settings expose the model path and all numeric thresholds.");
                var tabs = (TabControl)settingsWindow.FindName("SettingsTabs");
                Check(tabs.Items.Cast<TabItem>().Select(tab => tab.Header.ToString()).SequenceEqual(
                    ["Moteur de description", "Détection des visages", "Fichiers", "Prompts"]),
                    "Settings expose four directly accessible tabs.");
                Check(settingsWindow.FindName("ReductionModel") is ComboBox { IsEditable: true } &&
                    settingsWindow.FindName("ReductionThink") is ComboBox { Items.Count: > 1 },
                    "Separate text model and thinking controls are available without a server.");
                tabs.SelectedItem = settingsWindow.FindName("PromptsTab");
                tabs.Measure(new System.Windows.Size(700, 560));
                tabs.Arrange(new System.Windows.Rect(0, 0, 700, 560));
                foreach (string field in (string[])["AnalysisBox", "SynthesisBox", "RevisionBox"])
                {
                    var box = (TextBox)settingsWindow.FindName(field);
                    Check(box.ActualHeight > 0 && box.ActualWidth > 0 && box.AcceptsReturn && !box.IsReadOnly,
                        $"The Prompts tab lays out {field} without expanding another control.");
                }
                settingsWindow.Close();
                scope.SelectedIndex = 2;
                var connected = catalog.Connection.FaceCatalog!.Store;
                await catalog.RunCatalogOperationAsync(connected, (_, _) => Task.FromResult("Succès initial"));
                IProgress<CampaignProgress>? delayed = null;
                try
                {
                    await catalog.RunCatalogOperationAsync(connected, (_, updates) =>
                    {
                        delayed = updates;
                        throw new InvalidOperationException("Échec contrôlé");
                    });
                }
                catch (InvalidOperationException failure) when (failure.Message == "Échec contrôlé") { }
                delayed!.Report(new("Notification tardive"));
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Check(catalog.LastCampaignReport!.Contains("Échec contrôlé") && !catalog.LastCampaignReport.Contains("Succès initial") &&
                    catalog.Status.Contains("Échec contrôlé"), "A failed attempt replaces success and ignores queued updates.");
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var operation = catalog.RunCatalogOperationAsync(catalog.Connection.FaceCatalog!.Store, async (token, progress) =>
                {
                    progress.Report(new("Test de la progression", 2, 4));
                    entered.SetResult();
                    await Task.Delay(Timeout.Infinite, token);
                    return "Terminé";
                }, new CampaignRun(connected, "Test", "Dossier initial"));
                await entered.Task;
                await WaitAsync(() => catalog.Progress is { Done: 2, Total: 4 });
                Check(!delete.Command.CanExecute(null) && treatments.All(item => !item.Command.CanExecute(null)) && !scope.IsEnabled &&
                    !catalog.Open.CanExecute(null) && catalog.Cancel.CanExecute(null), "A campaign disables competing commands and leaves Stop enabled.");
                window.Close();
                Check(catalog.IsIndexing, "Closing People leaves the campaign owned by the shared workspace.");
                await catalog.Cancel.ExecuteAsync();
                await operation;
                Check(catalog.LastCampaignReport!.Contains("Dossier initial") && catalog.LastCampaignReport.Contains("Annulé"),
                    "Cancellation retains the original scope even after window closure.");
                Check(!catalog.IsIndexing && catalog.Status.Contains("annulé"), "Stop waits for the operation to unwind after the People window closes.");
                window = new PeopleWindow(catalog, catalog.Connection.FaceCatalog!.Store, new FaceDetectionCache(),
                    new FaceDetectionRestoreService("test-model"), errors) { ShowActivated = !background };
                window.Show();
                people = (ListBox)window.FindName("People");
                await WaitAsync(() => people.Items.Count == 2);
                people.SelectedIndex = 0;
                ribbon = (RibbonView)window.FindName("Actions");
                await WaitAsync(() => ribbon.VisibleTabs.Count > 5);
                Check(ribbon.VisibleTabs.Last().Title == "Outils de personne", "The visible person selection exposes contextual tools.");
                ribbon.IsCollapsed = true;
                Check(ribbon.IsCollapsed && window.FindName("AssociationPreview") is PersonPhotoViewer,
                    "The shared ribbon can collapse and the photograph viewer is available.");
                var edit = ribbon.VisibleTabs[1].Groups.SelectMany(group => group.Items).Single(item => item.Label == "Fiche d’identité");
                Check(edit.Command.CanExecute(null), "An identity edit is enabled for a selected catalog entry.");
                people.SelectedItem = people.Items.OfType<PersonRow>().Single(row => row.Summary.PersonId == jeanne);
                ribbon.Tabs.SelectMany(tab => tab.Groups).SelectMany(group => group.Items)
                    .Single(item => item.CommandId == "people.faces").Command.Execute(null);
                var reopenedFaces = (FacePortraitGallery)window.FindName("Faces");
                await WaitAsync(() => reopenedFaces.Count == 2);
                var activeStore = catalog.Connection.FaceCatalog!.Store;
                long beforeBrowsing = activeStore.WriteCount;
                if (!background)
                {
                    window.Activate();
                    await WaitAsync(() => window.IsActive);
                    foreach (string name in new[] { "Crop", "Zoom" })
                    {
                        var slider = (Slider)reopenedFaces.FindName(name);
                        slider.Focus();
                        await WaitAsync(() => slider.IsKeyboardFocused);
                        double initial = slider.Value;
                        NativeInput.Press(window, slider, Key.Up);
                        await WaitAsync(() => slider.Value > initial);
                        Check(!reopenedFaces.SelectedFaces.Any(), "Slider keys must not select an occurrence.");
                    }
                    foreach (string name in new[] { "Sort", "Presentation" })
                    {
                        var combo = (ComboBox)reopenedFaces.FindName(name);
                        combo.Focus();
                        await WaitAsync(() => combo.IsKeyboardFocused);
                        NativeInput.Press(window, combo, Key.Down);
                        await WaitAsync(() => combo.SelectedIndex == 1);
                        Check(!reopenedFaces.SelectedFaces.Any(), "Selector keys must not select an occurrence.");
                        NativeInput.Press(window, combo, Key.Up);
                        await WaitAsync(() => combo.SelectedIndex == 0);
                    }
                }
                var second = store.ListOccurrences(new(PhotographId: photo))
                    .Single(row => row.FaceOccurrenceId == detected[1].FaceOccurrenceId);
                string accessibleName = new FaceRow(second, "Jeanne").Label;
                await WaitAsync(() => Controls<Button>(reopenedFaces).Any(button =>
                    System.Windows.Automation.AutomationProperties.GetName(button) == accessibleName));
                var cell = Controls<Button>(reopenedFaces).First(button =>
                    System.Windows.Automation.AutomationProperties.GetName(button) == accessibleName);
                if (!background)
                {
                    cell.Focus();
                    await WaitAsync(() => cell.IsKeyboardFocused);
                    NativeInput.Press(window, cell, Key.Home);
                    await WaitAsync(() => reopenedFaces.SelectedFace is not null);
                    var firstId = reopenedFaces.SelectedFace!.Summary.FaceOccurrenceId;
                    NativeInput.Press(window, cell, Key.End);
                    await WaitAsync(() => reopenedFaces.SelectedFace?.Summary.FaceOccurrenceId != firstId);
                }
                cell.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                if (!background)
                {
                    cell.Focus();
                    NativeInput.Move(window, cell);
                    await WaitAsync(() => cell.IsMouseOver && cell.IsKeyboardFocused);
                }
                Check(cell.BorderThickness.Left == 3 && cell.BorderBrush is System.Windows.Media.SolidColorBrush outline &&
                    outline.Color == System.Windows.Media.Color.FromRgb(29, 77, 128),
                    "The selection outline wins over focus and hover.");
                Check(Controls<DockPanel>(cell).Any(panel => panel.Background is System.Windows.Media.SolidColorBrush brush &&
                    brush.Color == System.Windows.Media.Colors.White), "A selected human portrait retains its white decision background.");
                var reopenedPresentation = (ComboBox)reopenedFaces.FindName("Presentation");
                for (int mode = 0; mode < 3; mode++)
                {
                    reopenedPresentation.SelectedIndex = mode;
                    reopenedFaces.UpdateLayout();
                    var tile = Controls<Button>(reopenedFaces).First(b =>
                        System.Windows.Automation.AutomationProperties.GetName(b) == accessibleName);
                    await window.OpenMenuAsync(reopenedFaces, tile, true);
                    Check(window.ActiveMenu!.Items.OfType<MenuItem>().Count(item => item.Tag is "people.attach") == 1,
                        "Every presentation exposes exactly one assignment command.");
                    window.ActiveMenu.IsOpen = false;
                    cell = tile;
                }
                Check(reopenedFaces.SelectedFace?.Summary.FaceOccurrenceId == second.FaceOccurrenceId,
                    "Changing presentation twice preserves the exact selected occurrence.");
                cell.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
                    System.Windows.Input.MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
                var viewerFaces = (ListBox)window.FindName("ViewerFaces");
                await WaitAsync(() => viewerFaces.SelectedItem is FaceRow row && row.Summary.FaceOccurrenceId == second.FaceOccurrenceId);
                Check(viewerFaces.Items.Count == 2, "Opening a gallery cell selects its precise region among multiple faces on the photo.");
                var viewer = (PersonPhotoViewer)window.FindName("AssociationPreview");
                await WaitAsync(() => Controls<Canvas>(viewer).Any(canvas => canvas.Children.OfType<Button>().Count() == 2));
                var region = Controls<Button>(viewer).First(b => b.Tag is Guid id && id == second.FaceOccurrenceId);
                await window.OpenMenuAsync(viewer, region, true);
                Check(window.ActiveMenu!.Items.OfType<MenuItem>().Any(item => item.Tag is "people.attach"),
                    "A verified region exposes the face actions.");
                window.ActiveMenu.IsOpen = false;
                viewerFaces.SelectAll();
                var rowContainer = (ListBoxItem)viewerFaces.ItemContainerGenerator.ContainerFromIndex(0);
                await window.OpenMenuAsync(viewerFaces, rowContainer, false);
                Check(viewerFaces.SelectedItems.Count == 2 && !window.ActiveMenu!.Items.OfType<MenuItem>()
                    .Single(item => item.Tag is "people.review").IsEnabled, "Context retains multiple selection.");
                window.ActiveMenu!.IsOpen = false;
                viewerFaces.SelectedItem = null;
                viewerFaces.UnselectAll();
                viewerFaces.SelectedItem = viewerFaces.Items.OfType<FaceRow>().Single(r => r.Summary.FaceOccurrenceId == second.FaceOccurrenceId);
                var links = (ListBox)window.FindName("PhotoAssociations");
                links.UpdateLayout();
                var linkRow = (ListBoxItem)links.ItemContainerGenerator.ContainerFromIndex(0);
                var projected = viewerFaces.ItemsSource;
                viewerFaces.ItemsSource = null;
                await window.OpenMenuAsync(links, linkRow, true);
                Check(window.ActiveMenu!.Items.OfType<MenuItem>().Count(item => item.IsEnabled &&
                    item.Tag is "link.focus" or "link.identity" or "people.photo-reassign" or "people.photo-dissociate") == 4,
                    "An observed link retains all relational commands and exact navigation outside the face page.");
                links.SelectAll();
                Check(window.ActiveMenu is null, "A real change in association selection retires the menu.");
                viewerFaces.ItemsSource = projected;
                viewerFaces.SelectedItem = viewerFaces.Items.OfType<FaceRow>().Single(r => r.Summary.FaceOccurrenceId == second.FaceOccurrenceId);
                var pixels = Controls<Canvas>(viewer).Single(canvas => canvas.Children.OfType<Image>().Any()).Children.OfType<Image>().Single();
                var preview = pixels.Source;
                Controls<Slider>(viewer).Single().Value = 3;
                await WaitAsync(() => pixels.Source is not null && !ReferenceEquals(preview, pixels.Source));
                Check(activeStore.WriteCount == beforeBrowsing, "Browsing and zooming never write to SQLite.");
                File.Move(imagePath, imagePath + ".offline");
                var index = new CatalogIndexer(activeStore, root);
                Check(index.ProbeAvailability(imagePath) == PhotographAvailability.Missing, "The original becomes unavailable.");
                await WaitAsync(() => viewerFaces.SelectedItem is FaceRow offline &&
                    offline.Summary.ValidationSource?.Availability == PhotographAvailability.Missing && pixels.Source is BitmapImage &&
                    !Controls<Canvas>(viewer).Any(canvas => canvas.Children.OfType<Button>().Any()));
                var fallback = pixels.Source;
                var prior = viewerFaces.ItemsSource;
                activeStore.AddPersonName(jeanne, "Alias de test");
                await WaitAsync(() => !ReferenceEquals(prior, viewerFaces.ItemsSource) && pixels.Source != null);
                Check(ReferenceEquals(fallback, pixels.Source) && viewerFaces.SelectedItem is FaceRow retained &&
                    retained.Summary.FaceOccurrenceId == second.FaceOccurrenceId,
                    "An identity refresh preserves the portrait without restoring obsolete zoom or rectangles.");
                viewerFaces.SelectedItem = viewerFaces.Items.OfType<FaceRow>().Single(row =>
                    row.Summary.FaceOccurrenceId == detected[0].FaceOccurrenceId);
                Check(!ReferenceEquals(fallback, pixels.Source), "Selection changes synchronously remove the previous portrait.");
                await WaitAsync(() => pixels.Source is BitmapImage);
                Check(!ReferenceEquals(fallback, pixels.Source), "The second offline occurrence has its own fallback.");
                ribbon.Tabs.SelectMany(tab => tab.Groups).SelectMany(group => group.Items)
                    .Single(item => item.CommandId == "people.faces").Command.Execute(null);
                await WaitAsync(() => reopenedFaces.Count == 2);
                ((TextBox)window.FindName("PersonSearch")).Text = "introuvable";
                Check(people.SelectedItem is null && ribbon.VisibleTabs.Count == 5, "A new search clears the editable directory selection immediately.");
                people.SelectedIndex = -1;
                Check(!edit.Command.CanExecute(null), "An identity edit is disabled after clearing selection.");
                Check(errors.Last is null, "The people window loads a catalog without binding or operation errors.");
            }
            finally { window.Close(); await settings.SavePeopleGalleryAsync(); }
            var connectionStore = catalog.Connection.FaceCatalog!.Store;
            await catalog.RunCatalogOperationAsync(connectionStore, (_, _) => Task.FromResult("Succès précédent"));
            await catalog.RunCatalogOperationAsync(connectionStore, (_, _) =>
                throw new CatalogConnectionException(connectionStore.Path, new IOException("Perte contrôlée"), connectionStore));
            Check(!catalog.Connection.IsConnected && catalog.CopyReport.CanExecute(null) &&
                catalog.LastCampaignReport!.Contains("Perte contrôlée") && !catalog.LastCampaignReport.Contains("Succès précédent"),
                "Disconnecting leaves a copyable diagnostic for this attempt.");
            await catalog.Connection.SelectAsync(store.Path, false);
            var reopened = catalog.Connection.FaceCatalog!.Store;
            await catalog.RunRecognitionAsync(reopened, CatalogTreatment.Group, RecognitionScope.Catalog, _ => null);
            Check(catalog.LastCampaignReport!.Contains("Aucun fournisseur"), "Missing providers terminate with an explicit report.");
            await catalog.RunCatalogOperationAsync(reopened, (_, _) =>
            {
                File.Move(reopened.Path, reopened.Path + ".offline");
                throw new Microsoft.Data.Sqlite.SqliteException("Incident contrôlé", 10);
            });
            Check(!catalog.Connection.IsConnected && catalog.LastCampaignReport!.Contains("Échec de réouverture") &&
                catalog.LastCampaignReport.Contains("Incident contrôlé"), "A failed reopen retains both diagnostics.");
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Provides a catalog path without changing the saved Windows selection.</summary>
    private sealed class PeopleCatalogLocation(string path) : ICatalogLocation
    {
        /// <inheritdoc />
        public string GetPath() => path;
        /// <inheritdoc />
        public void SetPath(string value) => path = value;
    }

    /// <summary>Captures unexpected errors during the native controls scenario.</summary>
    private sealed class PeopleErrorPresenter : ImageCatalog.Wpf.Infrastructure.IErrorPresenter
    {
        internal Exception? Last { get; private set; }
        /// <inheritdoc />
        public void Show(Exception error) => Last = error;
    }

    /// <summary>Provides an inert settings dialog for the workspace setup.</summary>
    private sealed class PeopleSettingsDialog : ISettingsDialog
    {
        /// <inheritdoc />
        public bool Edit(SettingsEditor editor) => false;
    }
}
