using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.Settings;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Shows a single offline snapshot and filters it in memory without touching the NAS again.</summary>
public partial class ReferenceStatusWindow : Window
{
    /// <summary>Contains display labels only.</summary>
    private sealed record Row(string File, string Local, string Series, string Revision, string Catalog, string Documentary, bool NeedsInference);
    private Row[] rows = [];

    /// <summary>Loads the captured directory off the dispatcher and cancels pending reads when closed.</summary>
    public ReferenceStatusWindow(DirectorySelection selection, CatalogPreferences preferences)
    {
        InitializeComponent();
        Count.Text = "Lecture des compagnons…";
        var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
        Loaded += async (_, _) => await LoadAsync(false);
        FullCheck.Click += async (_, _) => await LoadAsync(true);

        /// <summary>Runs optional original header verification off the UI thread.</summary>
        async Task LoadAsync(bool full)
        {
            FullCheck.IsEnabled = false;
            try
            {
                var result = await Task.Run(() => CaptureAsync(selection, preferences, token, full), token);
                if (token.IsCancellationRequested) return;
                rows = result;
                Filter.ItemsSource = new[] { "Toutes", "Série obsolète", "Révision à refaire", "Catalogue en attente", "Nouvelle sélection", "Incomplète", "Indéterminée", "Contexte modifié", "Non vérifiée", "À publier", "Inférence" }
                    .Concat(rows.Select(r => r.Local).Distinct().Order()).ToArray();
                Filter.SelectedIndex = 0;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Count.Text = ex.Message; }
            finally { FullCheck.IsEnabled = true; }
        }
        Owner = Application.Current.MainWindow;
    }

    /// <summary>Combines independent XMP and optional catalog observations.</summary>
    private static async Task<Row[]> CaptureAsync(DirectorySelection selection, CatalogPreferences preferences, CancellationToken token, bool full)
    {
        bool append = preferences.Naming == "append";
        var snapshot = await new XmpFaceCache(append).InspectSeriesAsync(selection.Files, token, full, preferences.Enrichment);
        CatalogIndexer? index = null;
        try
        {
            if (preferences.ActiveCatalog is { } catalog &&
                catalog.ResolveRoot(selection.Path, false, preferences.ActiveStorageRoot) is { } root)
                index = new(catalog, root, append);
        }
        catch (Exception ex) when (PhotoCatalog.CatalogConnectionViewModel.IsConnectionError(ex)) { }
        return snapshot.Select(item =>
        {
            token.ThrowIfCancellationRequested();
            string status = preferences.ActiveCatalogPath == null ? "—" : "En attente";
            if (index != null && item.CompanionHash is { } hash)
            {
                try { status = index.RequiresSynchronization(item.Path, hash) ? "En attente" : "À jour"; }
                catch (Exception ex) when (PhotoCatalog.CatalogConnectionViewModel.IsConnectionError(ex)) { status = "En attente"; }
            }
            string local = item.Status switch
            {
                ReferenceStatus.Missing => "Non analysée",
                ReferenceStatus.ClassicOrExternal => "Classique ou externe",
                ReferenceStatus.Current => "Référencée à jour",
                ReferenceStatus.Rename => "Noms à actualiser",
                ReferenceStatus.Stale => "Analyse obsolète",
                ReferenceStatus.InvalidProjection => "Projection invalide",
                ReferenceStatus.Conflict => "Conflit éditorial",
                _ => "Erreur de lecture"
            };
            return new Row(Path.GetFileName(item.Path), local, item.SelectionChanged ? "Nouvelle sélection" :
                item.History switch { "Incomplete" => "Incomplète", "Stale" => "Obsolète", "Current" => "À jour", _ => "Indéterminée" },
                item.RevisionStale ? "À refaire" : item.History == "Current" ? "À jour" : "À vérifier", status,
                item.Documentary switch { "Current" => "À jour", "Stale" => "Contexte modifié", "Unknown" => "Indéterminée",
                    "Publish" => "À publier", "Unchecked" => "Non vérifiée", "Conflict" => "Conflit", _ => "Erreur" }, item.NeedsInference);
        }).ToArray();
    }

    /// <summary>Applies the selected dimension without recomputing freshness.</summary>
    private void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        var visible = rows.Where(row => Filter.SelectedIndex switch
        {
            0 => true, 1 => row.Series == "Obsolète", 2 => row.Revision == "À refaire", 3 => row.Catalog == "En attente",
            4 or 5 or 6 => row.Series == Filter.SelectedItem as string,
            7 or 8 or 9 => row.Documentary == Filter.SelectedItem as string,
            10 => row.NeedsInference,
            _ => row.Local == Filter.SelectedItem as string
        }).ToArray();
        Rows.ItemsSource = visible;
        Count.Text = $"{visible.Length} / {rows.Length} photos";
    }
}
