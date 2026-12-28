using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ImageCatalog.Wpf.Infrastructure;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Features.Ribbon;

namespace ImageCatalog.Wpf.Features.People;

public partial class PeopleWindow
{
    private long menuVersion;
    private Func<bool>? menuCurrent;

    /// <summary>Freezes logical keys only. Recycled containers and keyboard focus are not selection identities.</summary>
    private IEnumerable<Guid?> MenuSelection(FrameworkElement host)
    {
        yield return (People.SelectedItem as PersonRow)?.Summary.PersonId;
        if (host == People) yield break;
        yield return photo;
        yield return selectedPhoto?.Location.PhotographId;
        if (host == PhotoAssociations)
            foreach (AssociationRow link in PhotoAssociations.SelectedItems) yield return link.Association.PersonAssociationId;
        else
            foreach (var face in host == Faces ? Faces.SelectedFaces : ViewerFaces.SelectedItems.OfType<FaceRow>())
                yield return face.Summary.FaceOccurrenceId;
    }

    /// <summary>Refreshes availability without closing a menu whose observed selection is unchanged.</summary>
    internal void RefreshMenu()
    {
        if (ActiveMenu is not { } menu) return;
        if (menuCurrent?.Invoke() != true) { RetireMenu(); return; }
        foreach (var item in menu.Items.OfType<MenuItem>()) (item.Command as Command)?.Refresh();
    }

    internal ContextMenu? ActiveMenu { get; private set; }

    /// <summary>Retires detached menus when a selection or its backing projection changes.</summary>
    private void RetireMenu()
    {
        Interlocked.Increment(ref menuVersion);
        if (ActiveMenu is not { } menu) return;
        // Closed is raised later: a retired menu must not remain the active one in the meantime.
        ActiveMenu = null;
        menuCurrent = null;
        menu.IsOpen = false;
    }

    /// <summary>Builds only the requested menu and delegates to the original dispatcher commands.</summary>
    private void ShowMenu(FrameworkElement host, bool keyboard, params IEnumerable<string> ids)
    {
        RefreshEdits();
        if (!MenuAvailable()) return;
        long version = Interlocked.Read(ref menuVersion);
        long navigation = reads.NavigationGeneration;
        var store = catalog.Connection.FaceCatalog?.Store;
        var keys = MenuSelection(host).ToArray();
        bool Current() => version == Interlocked.Read(ref menuVersion) && navigation == reads.NavigationGeneration &&
            store == catalog.Connection.FaceCatalog?.Store && MenuAvailable() && keys.SequenceEqual(MenuSelection(host));
        var menu = new ContextMenu
        {
            PlacementTarget = host, Placement = keyboard ? PlacementMode.Bottom : PlacementMode.MousePoint
        };
        bool MenuAvailable() => !publishing && !reads.IsReading && !editing && reads.SelectionIsCurrent && catalog.CanRunRecognition &&
            catalog.Connection.FaceCatalog?.Store.CatalogId == workspace.Store.CatalogId && !lifetime.IsCancellationRequested;
        foreach (var id in ids)
        {
            if (id.Length == 0) { menu.Items.Add(new Separator()); continue; }
            var item = commands[id];
            bool Available() => Current() && item.Command.CanExecute(null);
            menu.Items.Add(new MenuItem
            {
                Header = item.Label, ToolTip = item.Description, Tag = id,
                Icon = new System.Windows.Shapes.Path { Data = Geometry.Parse(item.IconPath), Stroke = SystemColors.MenuTextBrush,
                    Stretch = Stretch.Uniform, Width = 16, Height = 16, StrokeThickness = 1.5 },
                Command = new Command(() => item.Command.Execute(null), Available, errors)
            });
        }
        menuCurrent = Current;
        ActiveMenu = menu;
        menu.Closed += (_, _) => { if (ActiveMenu == menu) { ActiveMenu = null; menuCurrent = null; } };
        menu.IsOpen = true;
    }

    /// <summary>Intercepts right-click before ListBox can collapse a multiple selection.</summary>
    private void RegisterMenu(FrameworkElement host, Func<DependencyObject, bool, Task> open)
    {
        host.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source) return;
            e.Handled = true;
            UiTasks.Start(() => open(source, false), errors);
        };
        host.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Apps && !(e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)) return;
            if (e.OriginalSource is not DependencyObject source) return;
            e.Handled = true;
            UiTasks.Start(() => open(source, true), errors);
        };
    }

    private Task selectionRead = Task.CompletedTask;

    /// <summary>Registers one handler per surface, never one menu per virtualized row.</summary>
    private void ConfigureMenus()
    {
        void Add(string id, string label, RibbonIcon icon, Action run, Func<bool> enabled) =>
            commands.Add(id, new(id, label, label, icon, new Command(run, enabled, errors)));
        bool[] choices = [false, true];
        foreach (bool folder in choices)
            Add(folder ? "photo.folder" : "photo.original", folder ? "Ouvrir le dossier" : "Ouvrir l’original",
                folder ? RibbonIcon.Folder : RibbonIcon.Photo,
                () => PersonPhotoViewer.OpenPath(selectedPhoto!.Location.AbsolutePath!, folder, Status),
                () => selectedPhoto?.Location.AbsolutePath is not null);
        Add("face.photo", "Ouvrir la photographie", RibbonIcon.Photo, () =>
        {
            var face = VisibleTab == WorkspaceTab.Faces ? Faces.SelectedFace : ViewerFaces.SelectedItem as FaceRow;
            if (face is not null) UiTasks.Start(() => ShowPhotoAsync(face.Summary.PhotographId, face.Summary.FaceOccurrenceId), errors);
        }, () => CanEdit("face-photo"));
        foreach (bool links in choices)
            Add(links ? "photo.links" : "photo.faces", links ? "Consulter les associations" : "Consulter les visages",
                links ? RibbonIcon.Link : RibbonIcon.Portrait, () =>
                {
                    var id = selectedPhoto!.Location.PhotographId;
                    UiTasks.Start(async () =>
                    {
                        await ShowPhotoAsync(id);
                        if (photo == id && reads.SelectionIsCurrent) (links ? PhotoAssociations : ViewerFaces).Focus();
                    }, errors);
                }, () => selectedPhoto is not null);
        Add("link.focus", "Afficher l’occurrence exacte", RibbonIcon.Portrait, () =>
        {
            var link = ((AssociationRow)PhotoAssociations.SelectedItem).Association.Expectation!;
            UiTasks.Start(async () =>
            {
                await ShowPhotoAsync(link.PhotographId, link.FaceOccurrenceId);
                if (photo == link.PhotographId && reads.SelectionIsCurrent &&
                    (ViewerFaces.SelectedItem as FaceRow)?.Summary.FaceOccurrenceId != link.FaceOccurrenceId)
                    Status.Text = "Cette occurrence est devenue indisponible.";
            }, errors);
        }, () => PhotoAssociations.SelectedItems.Count == 1 &&
            PhotoAssociations.SelectedItem is AssociationRow { Association.Expectation.FaceOccurrenceId: not null });
        Add("link.identity", "Consulter la personne", RibbonIcon.Identity, () =>
        {
            var id = ((AssociationRow)PhotoAssociations.SelectedItem).Association.PersonId;
            UiTasks.Start(() => ShowIdentityAsync(this, workspace, id), errors);
        }, () => PhotoAssociations.SelectedItems.Count == 1);

        FrameworkElement[] hosts = [People, Photos, PhotoGridRows, Faces, ViewerFaces, AssociationPreview, PhotoAssociations];
        foreach (var host in hosts)
            RegisterMenu(host, (source, keyboard) => OpenMenuAsync(host, source, keyboard));
    }

    /// <summary>Reads identity information outside the dispatcher without changing directory filters.</summary>
    internal static async Task ShowIdentityAsync(Window owner, PeopleWorkspace workspace, Guid id)
    {
        var info = await Task.Run(() => workspace.Store.ReadPersonIdentity(id));
        string?[] details = [info.DisplayName ?? "Sans nom", info.FirstName, info.LastName, info.BirthDate, info.Notes];
        if (owner.IsVisible) MessageBox.Show(owner, string.Join(Environment.NewLine,
            details.Where(s => !string.IsNullOrWhiteSpace(s))), "Identité");
    }

    /// <summary>Targets the item under the pointer or keyboard, including verified overlay buttons.</summary>
    internal async Task OpenMenuAsync(FrameworkElement host, DependencyObject source, bool keyboard)
    {
        RetireMenu();
        if (publishing || !catalog.CanRunRecognition || lifetime.IsCancellationRequested) return;
        if (host != People && (!reads.SelectionIsCurrent || reads.IsReading)) return;
        var container = host is ListBox list ? ItemsControl.ContainerFromElement(list, source) as ListBoxItem : null;
        if (host == People)
        {
            if (container?.Content is PersonRow row) await OpenPersonMenuAsync(row, keyboard);
            return;
        }
        directoryContext = false;
        var button = FindButton(host, source);
        if (host == Photos || host == PhotoGridRows)
            OpenPhotoMenu(host, host == Photos ? container?.Content : button?.DataContext, keyboard);
        else if (host == PhotoAssociations && container?.Content is AssociationRow link) OpenLinkMenu(link, keyboard);
        else if (host == Faces ? Faces.SelectContext(button?.DataContext, keyboard) : SelectMenuFace(
            host == AssociationPreview ? button?.Tag as Guid? :
            host == ViewerFaces ? (container?.Content as FaceRow)?.Summary.FaceOccurrenceId : null))
            ShowMenu(host, keyboard, "face.photo", "people.review", "", "people.attach", "people.create-attach",
                "people.confirm-auto", "people.dissociate", "", "people.representative", "people.repair-portrait",
                "people.split", "people.veto", "", "people.ignore", "people.restore");
    }

    /// <summary>Finds the innermost button between the source and its surface.</summary>
    private static Button? FindButton(FrameworkElement host, DependencyObject source)
    {
        for (DependencyObject? node = source; node is Visual && node != host; node = VisualTreeHelper.GetParent(node))
            if (node is Button found) return found;
        return null;
    }

    /// <summary>Selects a person and opens its menu once the dependent page is read.</summary>
    private async Task OpenPersonMenuAsync(PersonRow row, bool keyboard)
    {
        directoryContext = true;
        People.SelectedItem = row;
        long generation = reads.NavigationGeneration;
        // SelectionChanged starts the read synchronously. Capture the intent after its invalidations.
        long intent = Interlocked.Read(ref menuVersion);
        await selectionRead;
        if (intent != Interlocked.Read(ref menuVersion) || lifetime.IsCancellationRequested) return;
        if (generation != reads.NavigationGeneration || person?.PersonId != row.Summary.PersonId || !directoryContext) return;
        ShowMenu(People, keyboard, "people.identity", "people.faces", "people.photos", "people.names", "people.candidates",
            "", "people.merge", "people.merge-history", person.State == PersonState.Unknown ? "people.visible" : "people.unknown",
            "", "people.delete");
    }

    /// <summary>Selects a photograph of the current page and opens its menu.</summary>
    private void OpenPhotoMenu(FrameworkElement host, object? content, bool keyboard)
    {
        if (content is not PhotoRow item || !photoPage.Contains(item)) return;
        Photos.SelectedItem = item;
        SetSelectedPhoto(item);
        ShowMenu(host, keyboard, "photo.original", "photo.folder", "", "photo.viewer", "photo.faces", "photo.links");
    }

    /// <summary>Opens the menu of a photograph link, keeping a multiple selection that contains it.</summary>
    private void OpenLinkMenu(AssociationRow link, bool keyboard)
    {
        if (link.Association.Expectation is not { } observation || observation.PhotographId != photo)
        {
            Status.Text = "Association indisponible · actualisez la fiche photo.";
            return;
        }
        if (!PhotoAssociations.SelectedItems.Contains(link))
        {
            PhotoAssociations.UnselectAll();
            PhotoAssociations.SelectedItem = link;
        }
        string[] consultation = observation.FaceOccurrenceId.HasValue ? ["link.identity", "link.focus"] : ["link.identity"];
        ShowMenu(PhotoAssociations, keyboard, [.. consultation, "", "people.photo-reassign", "people.photo-dissociate"]);
    }

    /// <summary>Targets a face of the displayed photograph, keeping a multiple selection that contains it.</summary>
    private bool SelectMenuFace(Guid? occurrence)
    {
        if (occurrence is null || ViewerFaces.Items.OfType<FaceRow>().SingleOrDefault(face =>
            face.Summary.FaceOccurrenceId == occurrence) is not { } target) return false;
        if (ViewerFaces.SelectedItems.Contains(target)) return true;
        ViewerFaces.UnselectAll();
        ViewerFaces.SelectedItem = target;
        return true;
    }
}
