using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Features.Search;
using ImageCatalog.Wpf.Features.Settings;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ImageCatalog.Wpf.WindowsTests;

internal static partial class Program
{
    /// <summary>Checks page changes and the layout restored by the next window.</summary>
    private static async Task CheckSearchContinuityAsync(bool background)
    {
        var temp = Directory.CreateTempSubdirectory("imagecatalog-search-pages-");
        try
        {
            string root = temp.FullName;
            var created = CatalogStore.Create(Path.Combine(root, "pages.imc"));
            string[] paths = [.. Enumerable.Range(0, 170).Select(i => Path.Combine(root, $"photo-{i:D3}.png"))];
            using (var picture = new ImageMagick.MagickImage(ImageMagick.MagickColors.Coral, 8, 8)) picture.Write(paths[0]);
            foreach (string copy in paths.Skip(1)) File.Copy(paths[0], copy);
            await new CatalogIndexer(created, created.GetOrAddRoot(root)).RunAsync(paths, default);
            using var directory = new DirectorySession(new DirectoryBrowser());
            var errors = new PeopleErrorPresenter();
            var settings = new SettingsViewModel(new PreferencesStore(Path.Combine(root, "prefs.json")), new PeopleSettingsDialog(), errors);
            using var catalog = new CatalogWorkspaceViewModel(new PeopleCatalogLocation(created.Path), directory, settings, errors);
            await catalog.Connection.InitializeAsync();
            SearchWindow Open() => new(catalog, new ThumbnailLoader(), root, new(() => { }),
                _ => { }, _ => { }, _ => { }, _ => throw new InvalidOperationException("Unexpected inference")) { ShowActivated = !background };

            var window = Open();
            try
            {
                window.Show();
                await CheckPagesAsync(window);
                window.Width = 1111;
                window.Mode.SelectedIndex = 1;
                window.UpdateLayout();
            }
            finally { window.Close(); }
            Check(File.Exists(Path.Combine(root, "search-layout.json")), "Closing saves the search layout.");
            var next = Open();
            try
            {
                next.Show();
                await WaitAsync(() => next.Count.Text.EndsWith("/ 170", StringComparison.Ordinal));
                Check(double.Abs(next.Width - 1111) < 2 && next.Mode.SelectedIndex == 1, "The next window restores the saved layout.");
            }
            finally { next.Close(); }
        }
        finally { temp.Delete(true); }
    }

    /// <summary>Checks that a cancelled page change keeps the displayed page as the starting point of the next one.</summary>
    private static async Task CheckPagesAsync(SearchWindow window)
    {
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var cancel = window.Actions.Tabs.SelectMany(tab => tab.Groups).SelectMany(group => group.Items).Single(item => item.CommandId == "search.cancel");
        await WaitAsync(() => window.Count.Text == "1 – 80 / 170" && window.Next.IsEnabled);
        Click(window.Next);
        cancel.Command.Execute(null);
        await WaitAsync(() => window.Next.IsEnabled);
        Check(window.Count.Text == "1 – 80 / 170", "Cancelling a page change keeps the displayed page.");
        Click(window.Next);
        await WaitAsync(() => window.Count.Text != "1 – 80 / 170");
        Check(window.Count.Text == "81 – 160 / 170", "The page after a cancelled change is not skipped.");
        Click(window.Back);
        await WaitAsync(() => window.Count.Text == "1 – 80 / 170");
    }

    /// <summary>Exercises the real dispatcher, multiple catalogs, recycled rows and shared write notifications.</summary>
    private static async Task CheckSearchAsync(bool background)
    {
        var temp = Directory.CreateTempSubdirectory("imagecatalog-search-");
        try
        {
            string root = temp.FullName;
            var first = CatalogStore.Create(Path.Combine(root,"first.imc"));
            var second = CatalogStore.Create(Path.Combine(root,"second.imc"));
            using var directory = new DirectorySession(new DirectoryBrowser());
            var errors = new PeopleErrorPresenter();
            var settings = new SettingsViewModel(new PreferencesStore(Path.Combine(root, "prefs.json")), new PeopleSettingsDialog(), errors);
            using var catalog = new CatalogWorkspaceViewModel(new PeopleCatalogLocation(first.Path), directory, settings, errors);
            await catalog.Connection.InitializeAsync();
            var store = catalog.Connection.FaceCatalog!.Store;
            string path = Path.Combine(root,"validation.png");
            using (var picture = new ImageMagick.MagickImage(ImageMagick.MagickColors.Coral, 100, 80)) picture.Write(path);
            int folders = 0, people = 0;
            string? edit = null;
            var window = new SearchWindow(catalog, new ThumbnailLoader(), root, new(() => { people++; }),
                _ => folders++, file => edit = file, _ => { }, _ => throw new Exception("Unexpected inference"))
                { ShowActivated = !background };
            try
            {
                window.Show();
                await WaitAsync(() => window.Count.Text == "0 résultat");
                var id = await new CatalogIndexer(store,store.GetOrAddRoot(root)).SynchronizeAsync(path,default);
                await WaitAsync(() => window.Count.Text.EndsWith("/ 1",StringComparison.Ordinal));
                Check(window.DataContext == catalog && window.Caption.Text == "validation.png", "Shared index publication is visible");
                catalog.IsPhotoEditing = true;
                catalog.Refresh();
                Check(!catalog.CanRunRecognition && !catalog.Open.CanExecute(null) && store.FindPhotos(new()).Total == 1,
                    "Preparing the editor blocks mutations but preserves catalog reads");
                catalog.IsPhotoEditing = false;
                catalog.Refresh();
                Check(catalog.CanRunRecognition, "Editor release restores the shared commands");
                window.SelectPageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(window.SelectedCount.Text.StartsWith("1 "), "Page selection uses persistent identities");
                window.Words.Text = "absent";
                window.Words.Text = "validation";
                await Task.Delay(500);
                Check(window.Gallery.Items.Count == 1, "Late searches cannot clear newer results");
                window.EditButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var actions = window.Actions.VisibleTabs.Single().Groups.SelectMany(group => group.Items).ToDictionary(item => item.CommandId);
                actions["folder.open"].Command.Execute(null);
                actions["people.open"].Command.Execute(null);
                Check(edit == path && folders == 1 && people == 1, "Correct routes to R7 and both secondary workspaces");
                var draft = await store.OpenEditorAsync(path);
                draft.Title = EditorialText.Template([new("Vue du lac")]);
                await draft.SaveAsync();
                await WaitAsync(() => window.Caption.Text == "Vue du lac");
                var person = store.CreatePersonWithFaces("Anne",[]);
                await store.ConfirmWholePhotographAsync(id, person, default);
                await WaitAsync(() => window.Related.Children.Count == 1);
                store.AddPersonName(person, "Anna", primary:true);
                await WaitAsync(() => ((Button)window.Related.Children[0]).Content as string == "Anna");
                store.SetAvailability(id,PhotographAvailability.Unavailable);
                await WaitAsync(() => !window.FileActions.IsEnabled && window.Caption.Text == "Vue du lac");
                window.Apply(new(From:new(2020,1,1), City:"Annecy", Iso:new(100,400), Latitude:new(45,46)));
                Check(window.Capture() is { City:"Annecy", Iso.Min:100, Latitude.Max:46 }, "Album controls round-trip");
                await catalog.Connection.SelectAsync(second.Path,false);
                await WaitAsync(() => window.Count.Text == "0 résultat" && window.Capture().City == "");
                Check(window.SelectedCount.Text.StartsWith("0 "), "Catalog switch clears selected identities");
                await catalog.Connection.SelectAsync(first.Path,false);
                await WaitAsync(() => window.Caption.Text == "Vue du lac");
                Check(errors.Last == null, "Catalog switch remains usable");
            }
            finally { window.Close(); }
        }
        finally { temp.Delete(true); }
    }
}
