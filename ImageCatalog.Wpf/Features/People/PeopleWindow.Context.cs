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
    internal ContextMenu? ActiveMenu { get; private set; }

    /// <summary>Retires detached menus when a selection or its backing projection changes.</summary>
    private void RetireMenu()
    {
        Interlocked.Increment(ref menuVersion);
        if (ActiveMenu is { } menu) menu.IsOpen = false;
    }

    /// <summary>Builds only the requested menu and delegates to the original dispatcher commands.</summary>
    private void ShowMenu(FrameworkElement host, bool keyboard, params string[] ids)
    {
        RefreshEdits();
        if (!MenuAvailable()) return;
        long version = Interlocked.Read(ref menuVersion);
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
            bool Available() => version == Interlocked.Read(ref menuVersion) && MenuAvailable() && item.Command.CanExecute(null);
            menu.Items.Add(new MenuItem
            {
                Header = item.Label, ToolTip = item.Description, Tag = id,
                Icon = new System.Windows.Shapes.Path { Data = Geometry.Parse(item.IconPath), Stroke = SystemColors.MenuTextBrush,
                    Stretch = Stretch.Uniform, Width = 16, Height = 16, StrokeThickness = 1.5 },
                Command = new Command(() => item.Command.Execute(null), Available, errors)
            });
        }
        ActiveMenu = menu;
        menu.Closed += (_, _) => { if (ActiveMenu == menu) ActiveMenu = null; };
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
        foreach (bool folder in new[] { false, true })
            Add(folder ? "photo.folder" : "photo.original", folder ? "Ouvrir le dossier" : "Ouvrir l’original",
                folder ? RibbonIcon.Folder : RibbonIcon.Photo,
                () => PersonPhotoViewer.OpenPath(selectedPhoto!.Location.AbsolutePath!, folder, Status),
                () => selectedPhoto?.Location.AbsolutePath is not null);
        Add("face.photo", "Ouvrir la photographie", RibbonIcon.Photo, () =>
        {
            var face = VisibleTab == WorkspaceTab.Faces ? Faces.SelectedFace : ViewerFaces.SelectedItem as FaceRow;
            if (face is not null) UiTasks.Start(() => ShowPhotoAsync(face.Summary.PhotographId, face.Summary.FaceOccurrenceId), errors);
        }, () => VisibleTab == WorkspaceTab.Faces ? Faces.SelectedFaces.Count() == 1 : ViewerFaces.SelectedItems.Count == 1);
        foreach (bool links in new[] { true, false })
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
        Add("link.identity", "Consulter la personne", RibbonIcon.Identity, () =>
        {
            var id = ((AssociationRow)PhotoAssociations.SelectedItem).Association.PersonId;
            UiTasks.Start(() => ShowIdentityAsync(this, workspace, id), errors);
        }, () => PhotoAssociations.SelectedItems.Count == 1);

        foreach (FrameworkElement host in new FrameworkElement[] { People, Photos, PhotoGridRows, Faces, ViewerFaces, AssociationPreview, PhotoAssociations })
            RegisterMenu(host, (source, keyboard) => OpenMenuAsync(host, source, keyboard));
    }

    /// <summary>Reads identity information outside the dispatcher without changing directory filters.</summary>
    internal static async Task ShowIdentityAsync(Window owner, PeopleWorkspace workspace, Guid id)
    {
        var info = await Task.Run(() => workspace.Store.ReadPersonIdentity(id));
        if (owner.IsVisible) MessageBox.Show(owner, string.Join(Environment.NewLine,
            new[] { info.DisplayName ?? "Sans nom", info.FirstName, info.LastName, info.BirthDate, info.Notes }
                .Where(s => !string.IsNullOrWhiteSpace(s))), "Identité");
    }

    /// <summary>Targets the item under the pointer or keyboard, including verified overlay buttons.</summary>
    internal async Task OpenMenuAsync(FrameworkElement host, DependencyObject source, bool keyboard)
    {
        RetireMenu();
        if (!reads.SelectionIsCurrent || reads.IsReading || publishing || !catalog.CanRunRecognition) return;
        var container = host is ListBox list ? ItemsControl.ContainerFromElement(list, source) as ListBoxItem : null;
        Button? button = null;
        for (DependencyObject? node = source; node is Visual && node != host; node = VisualTreeHelper.GetParent(node))
            if (node is Button found) { button = found; break; }
        if (host == People)
        {
            if (container?.Content is not PersonRow row) return;
            directoryContext = true;
            People.SelectedItem = row;
            long generation = reads.NavigationGeneration;
            await selectionRead;
            if (generation != reads.NavigationGeneration || person?.PersonId != row.Summary.PersonId || !directoryContext) return;
            ShowMenu(People, keyboard, "people.identity", "people.faces", "people.photos", "people.names", "people.candidates",
                "", "people.merge", "people.merge-history", person.State == PersonState.Unknown ? "people.visible" : "people.unknown",
                "", "people.delete");
            return;
        }
        directoryContext = false;
        if (host == Photos || host == PhotoGridRows)
        {
            if ((host == Photos ? container?.Content : button?.DataContext) is not PhotoRow item || !photoPage.Contains(item)) return;
            Photos.SelectedItem = item;
            SetSelectedPhoto(item);
            ShowMenu(host, keyboard, "photo.original", "photo.folder", "", "photo.viewer", "photo.faces", "photo.links");
            return;
        }
        if (host == Faces)
        {
            if (!Faces.SelectContext(button?.DataContext, keyboard)) return;
        }
        else
        {
            Guid? occurrence = null;
            if (host == PhotoAssociations && container?.Content is AssociationRow link)
            {
                if (link.Association.Expectation is not { } observation) return;
                occurrence = observation.FaceOccurrenceId;
                if (occurrence is null)
                {
                    if (!PhotoAssociations.SelectedItems.Contains(link) ||
                        PhotoAssociations.SelectedItems.OfType<AssociationRow>().Any(r => r.Association.FaceOccurrenceId is not null))
                    {
                        PhotoAssociations.UnselectAll();
                        PhotoAssociations.SelectedItem = link;
                    }
                    ShowMenu(host, keyboard, "link.identity", "", "people.photo-reassign", "people.photo-dissociate");
                    return;
                }
            }
            else if (host == AssociationPreview) occurrence = button?.Tag as Guid?;
            else if (host == ViewerFaces) occurrence = (container?.Content as FaceRow)?.Summary.FaceOccurrenceId;
            if (occurrence is null || ViewerFaces.Items.OfType<FaceRow>().SingleOrDefault(f =>
                f.Summary.FaceOccurrenceId == occurrence) is not { } face) return;
            if (!ViewerFaces.SelectedItems.Contains(face))
            {
                ViewerFaces.UnselectAll();
                ViewerFaces.SelectedItem = face;
            }
        }
        ShowMenu(host, keyboard, "face.photo", "people.review", "", "people.attach", "people.create-attach",
            "people.confirm-auto", "people.dissociate", "", "people.representative", "people.repair-portrait",
            "people.split", "people.veto", "", "people.ignore", "people.restore");
    }
}
