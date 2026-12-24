using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Features.Ribbon;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

public partial class PeopleWindow
{
    private readonly List<Command> editCommands = [];
    private readonly List<Command> campaignCommands = [];
    private Dictionary<string, RibbonItem> commands = [];
    private RibbonTab? personTools, faceTools, photoTools;
    private bool directoryContext;

    /// <summary>Groups the existing presentation commands without placing database logic in the ribbon.</summary>
    private void ConfigureRibbon()
    {
        RibbonTab[] tabs = [CreateHomeTab(), CreatePeopleTab(), CreateAssociationsTab(), CreateTreatmentsTab(), CreateViewTab()];
        foreach (var tab in tabs) Actions.Tabs.Add(tab);
        commands = tabs.SelectMany(tab => tab.Groups).SelectMany(group => group.Items).ToDictionary(item => item.CommandId);
        personTools = CreateTools("Outils de personne", "Identité sélectionnée", "people.identity", "people.candidates", "people.merge",
            "people.unknown", "people.visible", "people.merge-history", "people.delete");
        faceTools = CreateTools("Outils de visage", "Régions sélectionnées", "people.attach", "people.review", "people.dissociate", "people.ignore", "people.restore");
        photoTools = CreateTools("Outils de photographie", "Photographie sélectionnée", "photo.viewer", "people.whole", "people.photo-dissociate");
    }

    /// <summary>Offers the directory commands and the face queues.</summary>
    private RibbonTab CreateHomeTab() => new("Accueil", [new("Répertoire", [
        new("people.refresh", "Actualiser les personnes", "Relit la page et les compteurs du catalogue connecté.", RibbonIcon.Refresh, new Command(() => Refresh(this, new RoutedEventArgs()))),
        new("people.search", "Rechercher une personne", "Place le curseur dans la recherche par nom ou alias.", RibbonIcon.Search, new Command(() => PersonSearch.Focus())),
        EditItem("create", "Créer une personne", RibbonIcon.AddPerson, "Ajoute une identité distincte au catalogue. Le nom est facultatif."),
        new("people.anonymous", "Visages à identifier", "Affiche les visages courants, vérifiés et sans association.", RibbonIcon.Detect,
            new Command(() => NavigateAsync(WorkspaceTab.Faces, FaceCategory.Anonymous), errors: errors)),
        new("people.ambiguous", "Visages ambigus", "Affiche les ambiguïtés actuelles et les examens manuels à poursuivre.", RibbonIcon.Search,
            new Command(() => NavigateAsync(WorkspaceTab.Faces, FaceCategory.Ambiguous), errors: errors)),
        new("people.ignored", "Visages ignorés", "Affiche les visages exclus de la file d’identification.", RibbonIcon.Ignore,
            new Command(() => NavigateAsync(WorkspaceTab.Faces, FaceCategory.Ignored), errors: errors))
    ])]);

    /// <summary>Offers the edits of the selected person.</summary>
    private RibbonTab CreatePeopleTab() => new("Personnes", [new("Identité", [
        EditItem("rename", "Renommer la personne", RibbonIcon.Pencil, "Remplace le nom principal de la personne sélectionnée et conserve le nom précédent."),
        EditItem("identity", "Fiche d’identité", RibbonIcon.Identity, "Modifie les nom, prénom, date de naissance et notes de la personne sélectionnée."),
        new("people.names", "Noms et alias", "Affiche les variantes de nom de la personne sélectionnée.", RibbonIcon.List,
            new Command(() => NavigateAsync(WorkspaceTab.Names), errors: errors))
    ]), new("Alias", [
        EditItem("alias", "Ajouter un alias", RibbonIcon.AddAlias, "Ajoute un nom secondaire et ses éventuelles dates de validité."),
        EditItem("edit-alias", "Modifier le nom secondaire", RibbonIcon.Pencil, "Modifie la variante sélectionnée en conservant son identifiant."),
        EditItem("promote", "Définir comme nom principal", RibbonIcon.Check, "Favorise la variante sélectionnée et conserve l’ancien nom."),
        EditItem("remove-name", "Supprimer le nom secondaire", RibbonIcon.Trash, "Supprime la variante sélectionnée après confirmation.")
    ]), new("Classement", [
        EditItem("unknown", "Déclarer comme inconnue", RibbonIcon.Ignore, "Masque la personne sans modifier ses associations."),
        EditItem("visible", "Remettre à identifier", RibbonIcon.Restore, "Réintègre la personne au répertoire courant."),
        EditItem("delete", "Supprimer la personne", RibbonIcon.Trash, "Supprime définitivement cette identité et les personnes absorbées.")
    ]), new("Organisation", [
        EditItem("merge", "Fusionner les personnes", RibbonIcon.Merge, "Choisit une seconde personne et présente les effets avant validation."),
        EditItem("split", "Scinder la personne", RibbonIcon.Split, "Transfère les visages sélectionnés de la personne vers une nouvelle identité."),
        EditItem("merge-history", "Historique des fusions", RibbonIcon.History, "Consulte le journal de la personne sélectionnée et propose l’annulation quand elle est possible."),
        EditItem("representative", "Choisir le portrait", RibbonIcon.Portrait, "Utilise le visage sélectionné comme portrait de la personne associée."),
        EditItem("clear-portrait", "Retirer le portrait", RibbonIcon.RemovePortrait, "Efface le choix du portrait de la personne sélectionnée et conserve ses associations.")
    ])]);

    /// <summary>Offers the edits of the selected faces and photograph links.</summary>
    private RibbonTab CreateAssociationsTab() => new("Associations", [new("Visages", [
        EditItem("attach", "Associer à une personne", RibbonIcon.Link, "Associe la sélection à une personne, en transférant les liens existants."),
        EditItem("create-attach", "Créer et associer", RibbonIcon.CreateAndAssociate, "Crée une identité et lui associe les visages sélectionnés dans la même transaction."),
        EditItem("confirm-auto", "Confirmer l’association automatique", RibbonIcon.Check, "Valide manuellement les liens automatiques sélectionnés."),
        EditItem("dissociate", "Dissocier les visages", RibbonIcon.Unlink, "Retire les associations confirmées des visages sélectionnés en préservant les occurrences."),
        EditItem("ignore", "Ignorer les visages", RibbonIcon.Ignore, "Écarte les visages sélectionnés de la file de revue."),
        EditItem("restore", "Rétablir les visages", RibbonIcon.Restore, "Retire le statut ignoré des visages sélectionnés.")
    ]), new("Validation", [
        EditItem("candidates", "Visages candidats", RibbonIcon.Search, "Liste les visages ambigus pour cette personne."),
        EditItem("review", "Examiner les candidatures", RibbonIcon.List, "Compare le visage aux références exactes et accepte ou rejette une candidature."),
        EditItem("veto", "Corriger un rejet", RibbonIcon.Restore, "Retire un rejet explicite sans attribuer le visage.")
    ]), new("Photographie", [
        new("photo.viewer", "Ouvrir la fiche photo", "Affiche le visualiseur et les associations de la photographie sélectionnée.", RibbonIcon.Photo,
            new Command(() => SwitchScope(new Button { Tag = VisibleTab == WorkspaceTab.Photos ? "selected-photo" : "photo" }, new RoutedEventArgs()))),
        EditItem("whole", "Confirmer la présence sur la photo", RibbonIcon.Check, "Confirme la présence de la personne sur l’ensemble de la photographie."),
        EditItem("photo-dissociate", "Retirer la présence", RibbonIcon.RemovePresence, "Retire les liens sélectionnés dans la fiche de la photographie après confirmation."),
        EditItem("photo-reassign", "Réaffecter les liens photo", RibbonIcon.Reassign, "Transfère les liens sélectionnés dans la fiche photo à une autre personne.")
    ])]);

    /// <summary>Offers the shared catalog treatments.</summary>
    private RibbonTab CreateTreatmentsTab() => new("Traitements", [new("Catalogue", [
        Treatment("catalog.index-people", "Détecter et indexer les visages", "Actualise les détections et les portraits du périmètre.", RibbonIcon.Index, CatalogTreatment.Detect),
        Treatment("people.sync-xmp", "Synchroniser les personnes dans les XMP", "Applique les options XMP du périmètre sélectionné.", RibbonIcon.Refresh, CatalogTreatment.SyncPeople),
        Treatment("people.embeddings", "Calculer les embeddings", "Calcule les représentations manquantes ou obsolètes avec SFace.", RibbonIcon.Portrait, CatalogTreatment.Represent),
        Treatment("people.group", "Regrouper les personnes", "Utilise les représentations enregistrées et la politique des paramètres.", RibbonIcon.Merge, CatalogTreatment.Group),
        Treatment("people.review-links", "Réexaminer les liens", "Réévalue les liens automatiques sans transfert.", RibbonIcon.Check, CatalogTreatment.Review),
        Treatment("people.consolidate", "Rechercher les rapprochements", "Compare les ancrages sans fusion automatique.", RibbonIcon.Merge, CatalogTreatment.Consolidate),
        Treatment("people.recognize", "Reconnaissance complète", "Enchaîne la détection, les embeddings et le regroupement.", RibbonIcon.Check, CatalogTreatment.Complete),
        new("people.recognition-settings", "Paramètres de reconnaissance", "Configure le modèle SFace et les seuils.", RibbonIcon.Settings,
            catalog.Connection.Settings.Edit),
        EditItem("repair-portrait", "Régénérer le portrait", RibbonIcon.Refresh, "Recrée le portrait du visage sélectionné depuis un original vérifié."),
        new("catalog.index-stop", "Arrêter", "Demande l’arrêt du traitement du catalogue.", RibbonIcon.Stop, workspace.CancelIndex)
    ])]);

    /// <summary>Offers the views of the selected person.</summary>
    private RibbonTab CreateViewTab() => new("Affichage", [new("Vues", [
        new("people.faces", "Visages de la personne", "Affiche les occurrences reliées à la personne sélectionnée.", RibbonIcon.Portrait,
            new Command(() => NavigateAsync(WorkspaceTab.Faces, FaceCategory.Person), errors: errors)),
        new("people.photos", "Photographies associées", "Affiche les photographies de la personne sélectionnée, toutes racines confondues.", RibbonIcon.Photo,
            new Command(() => NavigateAsync(WorkspaceTab.Photos), errors: errors))
    ])]);

    /// <summary>Builds a contextual tab from commands already registered.</summary>
    private RibbonTab CreateTools(string title, string group, params string[] ids) =>
        new(title, [new(group, ids.Select(id => commands[id]).ToArray())]);

    /// <summary>Registers an edit whose availability follows the selection.</summary>
    private RibbonItem EditItem(string id, string label, RibbonIcon icon, string description)
    {
        var command = new Command(() => ExecuteEditAsync(id), () => !editing && CanEdit(id), errors);
        editCommands.Add(command);
        return new("people." + id, label, description, icon, command);
    }

    /// <summary>Registers a treatment whose availability follows the shared catalog operation.</summary>
    private RibbonItem Treatment(string id, string name, string help, RibbonIcon icon, CatalogTreatment treatment)
    {
        var command = new Command(() => RunTreatmentAsync(treatment), () => catalog.CanRunRecognition, errors);
        campaignCommands.Add(command);
        return new(id, name, help, icon, command);
    }

    /// <summary>Updates action availability and shows tools only for the visible selection.</summary>
    private void RefreshEdits()
    {
        RefreshMenu();
        if (publishing) return;
        foreach (var command in editCommands) command.Refresh();
        if (!reads.SelectionIsCurrent) { Actions.SetContext(null); return; }
        var context = directoryContext && People.SelectedItem is PersonRow ? personTools :
            VisibleTab == WorkspaceTab.Photos && selectedPhoto is not null ||
            VisibleTab == WorkspaceTab.Viewer && photo.HasValue ? photoTools :
            VisibleTab == WorkspaceTab.Faces && Faces.SelectedFace is not null ? faceTools :
            People.SelectedItem is PersonRow ? personTools : null;
        Actions.SetContext(context);
    }
}
