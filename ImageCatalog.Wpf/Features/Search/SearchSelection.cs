using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ImageCatalog.Wpf.Features.Search;

public partial class SearchWindow
{
    private readonly HashSet<Guid> marked = [];
    private Guid? anchor;
    private PhotoSearch? displayed;
    private CancellationTokenSource? collecting;

    /// <summary>Discards selection and in-flight membership reads when switching catalogs or filters.</summary>
    private void ClearScope()
    {
        collecting?.Cancel();
        displayed = null;
        SharedSeries.IsChecked = false;
        CommonPrompt.Clear();
        anchor = null;
        marked.Clear();
    }

    /// <summary>Preserves UUIDs across sorting, pagination and refresh of the same filters.</summary>
    private void AcceptScope(PhotoSearch query)
    {
        if (displayed != null && JsonSerializer.Serialize(displayed with { Order = query.Order, Descending = query.Descending })
            != JsonSerializer.Serialize(query)) ClearScope();
        displayed = query;
    }

    /// <summary>Applies standard mouse gestures within the realized page.</summary>
    private void Choose(Tile tile)
    {
        collecting?.Cancel();
        var modifiers = Keyboard.Modifiers;
        int start = Array.FindIndex(tiles, t => t.Photo.Id == anchor);
        int end = Array.IndexOf(tiles, tile);
        if (end < 0) return;
        if (!modifiers.HasFlag(ModifierKeys.Control)) marked.Clear();
        if (modifiers.HasFlag(ModifierKeys.Shift) && start >= 0)
        {
            for (int i = int.Min(start, end); i <= int.Max(start, end); i++) marked.Add(tiles[i].Photo.Id);
        }
        else
        {
            anchor = tile.Photo.Id;
            if (!marked.Add(tile.Photo.Id)) marked.Remove(tile.Photo.Id);
        }
        Select(tile);
    }

    /// <summary>Reflects explicit membership independently of the preview cursor.</summary>
    private void Highlight()
    {
        foreach (var tile in tiles) tile.Select(marked.Contains(tile.Photo.Id));
        SelectedCount.Text = $"{marked.Count:N0} sélectionnée(s)";
        AiActions.IsEnabled = marked.Count > 0 && collecting == null;
    }

    /// <summary>Adds just the visible page without resetting previous pages.</summary>
    private void MarkPage(object sender, RoutedEventArgs args)
    {
        collecting?.Cancel();
        marked.UnionWith(tiles.Select(t => t.Photo.Id));
        Highlight();
    }

    /// <summary>Clears explicit membership, leaving the preview available.</summary>
    private void Unmark(object sender, RoutedEventArgs args)
    {
        collecting?.Cancel();
        marked.Clear();
        anchor = null;
        Highlight();
    }

    /// <summary>Resolves all matching identities without realizing any additional tile.</summary>
    private async void MarkAll(object sender, RoutedEventArgs args) => await CollectAsync(null);

    /// <summary>Requests a new snapshot immediately before confirmation.</summary>
    private async void ProcessSelection(object sender, RoutedEventArgs args) =>
        await CollectAsync((SearchOperation)Operation.SelectedIndex);

    /// <summary>Rejects late membership responses and freezes only still-matching UUIDs.</summary>
    private async Task CollectAsync(SearchOperation? operation)
    {
        if (Store is not { } store || displayed is not { } query || active != null || collecting != null) return;
        using var source = new CancellationTokenSource();
        collecting = source;
        Highlight();
        try
        {
            if (operation == null)
            {
                var ids = await Task.Run(() => store.SearchIds(query, source.Token), source.Token);
                if (source.IsCancellationRequested || Store != store || closed || active != null) return;
                marked.Clear();
                marked.UnionWith(ids);
                return;
            }
            var frozen = marked.ToHashSet();
            var matches = await Task.Run(() => store.SearchScope(query, source.Token, frozen), source.Token);
            if (source.IsCancellationRequested || Store != store || closed || active != null) return;
            var targets = matches.Where(t => t.Availability == PhotographAvailability.Available).ToArray();
            if (targets.Length == 0) { Message.Text = "Aucune photo accessible dans la sélection actuelle."; return; }
            var settings = catalog.Connection.CapturePreferences();
            bool semantic = operation is SearchOperation.Analyze or SearchOperation.Force or SearchOperation.Consolidate;
            var common = semantic && SharedSeries.IsChecked == true ? CommonPrompt.Text.Trim() : null;
            if (common is "" || ((semantic || operation == SearchOperation.Resolve) && settings.ActiveCatalog != store))
                throw new InvalidOperationException("Vérifiez la consigne commune et l’utilisation du catalogue dans l’analyse.");
            var campaign = new SearchCampaign(targets, operation.Value, settings, common);
            if (!Confirm(campaign, frozen.Count - matches.Count, matches.Count - targets.Length)) return;
            if (source.IsCancellationRequested || Store != store || settings != catalog.Connection.CapturePreferences() ||
                !catalog.CanRunRecognition) throw new InvalidOperationException("Contexte modifié ou traitement en cours.");
            collecting = null;
            SharedSeries.IsChecked = false;
            CommonPrompt.Clear();
            if (operation is SearchOperation.Sync or SearchOperation.Detect or SearchOperation.Recognize)
            {
                var treatment = operation == SearchOperation.Sync ? CatalogTreatment.SyncPeople :
                    operation == SearchOperation.Detect ? CatalogTreatment.Detect : CatalogTreatment.Complete;
                await catalog.RunRecognitionAsync(store, treatment, RecognitionScope.Catalog, _ => null,
                    simulate: settings.DryRun, selected: targets.Select(t => t.Id).ToHashSet(), publicIds: true);
            }
            else if (operation is SearchOperation.Inspect or SearchOperation.Index)
                await catalog.RunCatalogOperationAsync(store, (token, progress) =>
                    Task.Run(() => SearchMaintenance.ExecuteAsync(store, campaign, progress, token), token));
            else await run(campaign);
            InvalidateResults();
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex) { Fail(ex); }
        finally
        {
            if (collecting == source) collecting = null;
            Highlight();
        }
    }

    /// <summary>Shows the exact frozen paths and explicit publication policy before any expensive work.</summary>
    private bool Confirm(SearchCampaign campaign, int removed, int offline)
    {
        var settings = campaign.Settings;
        bool semantic = campaign.Operation is SearchOperation.Analyze or SearchOperation.Force or SearchOperation.Consolidate;
        var policy = campaign.Operation switch
        {
            SearchOperation.Inspect or SearchOperation.Index => "Écriture du catalogue uniquement",
            SearchOperation.Detect or SearchOperation.Recognize => "Écriture du catalogue · YuNet" +
                (campaign.Operation == SearchOperation.Recognize ? " et SFace" : ""),
            _ => settings.DryRun ? "Simulation" : "Publication XMP"
        };
        var summary = $"{Operation.Text} · {campaign.Targets.Length} photo(s) · {policy}\n" +
            $"Exclusions · {offline} indisponibles ou disparues, {removed} hors résultats\n" +
            (semantic ? $"Modèle {settings.Model} · consolidation {(settings.AutoConsolidate || campaign.Operation == SearchOperation.Consolidate ? "activée" : "désactivée")} {settings.ConsolidationModel}\n" : "") +
            (campaign.CommonPrompt == null ? "Par dossier" : "Série unique avec consigne commune\n" + campaign.CommonPrompt);
        var panel = new DockPanel { Margin = new Thickness(12) };
        var dialog = new Window { Owner = this, Title = "Confirmer le périmètre", Width = 680, Height = 490,
            Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var buttons = new WrapPanel();
        var accept = new Button { Content = campaign.CommonPrompt == null ? "Lancer" : "Confirmer la série unique" };
        accept.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(new Button { Content = "Annuler", IsCancel = true });
        buttons.Children.Add(accept);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        panel.Children.Add(new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = summary + "\n\n" + string.Join("\n", campaign.Targets.Select(t => t.Path).Order()) });
        return dialog.ShowDialog() == true;
    }
}
