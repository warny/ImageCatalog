using System.IO;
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
    /// <summary>Checks the actual WPF workspace, asynchronous catalog load and virtualized selection controls.</summary>
    private static async Task CheckPeopleWorkspaceAsync(bool background)
    {
        var folder = Directory.CreateTempSubdirectory("imagecatalog-people-window-");
        try
        {
            var store = CatalogStore.Create(Path.Combine(folder.FullName, "people.imc"));
            store.CreatePersonWithFaces("Jeanne", []);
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
                var pendingRibbon = (RibbonView)window.FindName("Actions");
                var pendingEdit = pendingRibbon.VisibleTabs[1].Groups.SelectMany(group => group.Items)
                    .Single(item => item.CommandId == "people.identity");
                people.SelectedIndex = 0;
                Check(!pendingEdit.Command.CanExecute(null), "Editing remains unavailable before the new person's page publishes.");
                await WaitAsync(() => ((RibbonView)window.FindName("Actions")).VisibleTabs.Count > 5);
                Check(VirtualizingPanel.GetIsVirtualizing(rows) &&
                    VirtualizingPanel.GetVirtualizationMode(rows) == VirtualizationMode.Recycling,
                    "People workspace uses native multi-selection and virtualized recycling.");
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
                var treatments = commands.Where(item => item.CommandId is "catalog.index-people" or "people.embeddings"
                    or "people.group" or "people.recognize").ToArray();
                var scope = (ComboBox)window.FindName("ScopePicker");
                Check(treatments.Length == 4 && scope.Items.Count == 3 && scope.SelectedIndex == 0 &&
                    commands.Any(item => item.CommandId == "people.recognition-settings"),
                    "The native workspace exposes all treatments, scopes and recognition settings.");
                var settingsWindow = new SettingsWindow(new SettingsEditor(settings.Current,
                    new PreferencesStore(Path.Combine(folder.FullName, "recognition-settings.json"))));
                Check(settingsWindow.FindName("SFaceModelBox") is TextBox && settingsWindow.FindName("AdmissionBox") is TextBox &&
                    settingsWindow.FindName("ReliableBox") is TextBox && settingsWindow.FindName("MarginBox") is TextBox,
                    "The native settings expose the model path and all numeric thresholds.");
                settingsWindow.Close();
                scope.SelectedIndex = 2;
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var operation = catalog.RunCatalogOperationAsync(catalog.Connection.FaceCatalog!.Store, async (token, progress) =>
                {
                    progress.Report(new("Test de la progression", 2, 4));
                    entered.SetResult();
                    await Task.Delay(Timeout.Infinite, token);
                    return "Terminé";
                });
                await entered.Task;
                await WaitAsync(() => catalog.Progress is { Done: 2, Total: 4 });
                Check(treatments.All(item => !item.Command.CanExecute(null)) && !scope.IsEnabled &&
                    !catalog.Open.CanExecute(null) && catalog.Cancel.CanExecute(null), "A campaign disables competing commands and leaves Stop enabled.");
                window.Close();
                Check(catalog.IsIndexing, "Closing People leaves the campaign owned by the shared workspace.");
                await catalog.Cancel.ExecuteAsync();
                await operation;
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
                ((TextBox)window.FindName("PersonSearch")).Text = "introuvable";
                Check(people.SelectedItem is null && ribbon.VisibleTabs.Count == 5, "A new search clears the editable directory selection immediately.");
                people.SelectedIndex = -1;
                Check(!edit.Command.CanExecute(null), "An identity edit is disabled after clearing selection.");
                Check(errors.Last is null, "The people window loads a catalog without binding or operation errors.");
            }
            finally { window.Close(); }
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
