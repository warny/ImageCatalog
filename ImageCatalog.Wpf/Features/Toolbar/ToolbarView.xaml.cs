using System.Windows.Controls;
using ImageCatalog.Wpf.Features.Ribbon;

namespace ImageCatalog.Wpf.Features.Toolbar;

/// <summary>Exposes the main window commands through the shared application ribbon.</summary>
public partial class ToolbarView : UserControl
{
    /// <summary>Initializes the controls and observes changes in the owning window's command set.</summary>
    public ToolbarView()
    {
        InitializeComponent();
        Actions.RestoreCollapseState("MainRibbonCollapsed");
        DataContextChanged += (_, change) => Configure(change.NewValue as ToolbarViewModel);
    }

    private void Configure(ToolbarViewModel? model)
    {
        Actions.Tabs.Clear();
        if (model is null) return;
        var browse = new RibbonGroup("Dossier", [
            new("folder.open", "Ouvrir un dossier", "Choisit le dossier de photographies à afficher.", RibbonIcon.Folder, model.Browse),
            new("folder.refresh", "Actualiser le dossier", "Relit les fichiers et métadonnées du dossier courant.", RibbonIcon.Refresh, model.Reload)]);
        var settings = new RibbonGroup("Application", [
            new("app.settings", "Paramètres", "Ouvre les préférences de l’application.", RibbonIcon.Settings, model.Settings)]);
        Actions.Tabs.Add(new("Accueil", model.People is { } people
            ? [browse, new("Catalogue", [new("people.open", "Gérer les personnes", "Ouvre le répertoire et les visages du catalogue connecté.", RibbonIcon.People, people)]), settings]
            : [browse, settings]));
        var treatment = new RibbonGroup("Traitement", [
            new("analysis.start", "Analyser ou reprendre", "Lance l’analyse sémantique du dossier courant ou reprend son état enregistré.", RibbonIcon.Play, model.Analyze),
            new("analysis.restart", "Forcer la réanalyse", "Relance l’analyse sémantique depuis le début et écarte les états de reprise compatibles.", RibbonIcon.Restart, model.Reanalyze),
            new("faces.detect", "Détecter les visages", "Détecte les régions faciales des images sélectionnées dans le dossier courant.", RibbonIcon.Detect, model.DetectFaces),
            new("analysis.stop", "Arrêter l’analyse", "Demande l’arrêt du traitement en cours et conserve l’état déjà validé.", RibbonIcon.Stop, model.Cancel)
        ]);
        Actions.Tabs.Add(new("Analyse", model.References is { } analyze && model.Resolve is { } resolve && model.ForceReferences is { } force && model.InspectReferences is { } inspect
            ? [treatment, new("Identités XMP", [
                new("references.analyze", "Analyser avec références", "Analyse ou reprend la série avec les références XMP. Les noms IPTC restent locaux.", RibbonIcon.People, analyze),
                new("references.force", "Forcer avec références", "Relance les inférences et la révision de la série selon les politiques éditoriales configurées.", RibbonIcon.Restart, force),
                new("references.inspect", "État des analyses", "Filtrer les analyses et les mises à jour en attente sans Ollama.", RibbonIcon.Regions, inspect),
                new("references.resolve", "Actualiser les noms", "Résout les références enregistrées sans appeler Ollama.", RibbonIcon.Refresh, resolve)])]
            : [treatment]));
        if (model.RestoreXmp is { } restore)
            Actions.Tabs.Add(new("Métadonnées", [new("Compagnons", [
                new("metadata.restore", "Reconstituer les métadonnées XMP", "Compléter ou réparer les compagnons sans Ollama.",
                    RibbonIcon.Refresh, restore)])]));
        Actions.Tabs.Add(new("Affichage", [new("Régions", [
            new("faces.overlay", "Afficher ou masquer les régions", "Bascule l’affichage des cadres de détection dans la galerie.", RibbonIcon.Regions, model.ToggleFaceRegions)
        ])]));
    }
}
