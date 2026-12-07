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
        DataContextChanged += (_, change) => Configure(change.NewValue as ToolbarViewModel);
    }

    private void Configure(ToolbarViewModel? model)
    {
        Actions.Tabs.Clear();
        if (model is null) return;
        var browse = new RibbonGroup("Dossier", [new("Ouvrir", "\uE8B7", model.Browse), new("Actualiser", "\uE72C", model.Reload)]);
        var settings = new RibbonGroup("Application", [new("Paramètres", "\uE713", model.Settings)]);
        Actions.Tabs.Add(new("Accueil", model.People is { } people
            ? [browse, new("Catalogue", [new("Personnes", "\uE77B", people)]), settings]
            : [browse, settings]));
        Actions.Tabs.Add(new("Analyse", [new("Traitement", [
            new("Analyser / reprendre", "\uE768", model.Analyze), new("Forcer la réanalyse", "\uE777", model.Reanalyze),
            new("Détecter les visages", "\uE77B", model.DetectFaces), new("Annuler", "\uE71A", model.Cancel)
        ])]));
        Actions.Tabs.Add(new("Affichage", [new("Régions", [new("Afficher / masquer les visages", "\uE7B3", model.ToggleFaceRegions)])]));
    }
}
