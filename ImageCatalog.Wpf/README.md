# ImageCatalog.Wpf

Application Windows d’ImageCatalog. Elle utilise les mêmes moteurs que la CLI, dans le même processus.

## Organisation

| Emplacement | Contenu |
| --- | --- |
| `App.xaml.cs` | Construit et relie les modules, sans conteneur d’injection |
| `Shell/` | Fenêtre Répertoires |
| `Features/` | Un dossier par fonction |
| `Infrastructure/` | Commandes, notifications, cache borné et historique des erreurs |

| Fonction | Rôle |
| --- | --- |
| `Search` | Fenêtre principale, filtres, sélection par UUID et confirmation des opérations |
| `Analysis` | Lancement, suivi et annulation d’une analyse |
| `DirectoryNavigation` | Arborescence, champ de chemin, complétion et réseau |
| `ImageGallery` | Galerie, vue détaillée et miniatures |
| `ImageMetadata` | Consultation des EXIF et XMP |
| `FaceRegions` | Cadres des visages sur les miniatures |
| `PhotoCatalog` | Connexion au catalogue, indexation et reconnaissance |
| `People` | Espace Personnes |
| `PhotoEditor` | Édition manuelle d’une photo |
| `PromptEditor` | Consigne propre au dossier |
| `Settings` | Préférences |
| `StatusBar` | État, erreurs et suivi des échanges avec l’IA |
| `Ribbon`, `Toolbar` | Commandes |

## Conventions

- **Présentation séparée.** Les modèles de vue et les services évitent les types WPF quand c’est possible. `ImageCatalog.Wpf.Tests` compile directement ces fichiers.
- **Erreurs.** Lancer les opérations de l’interface par `UiTasks` ou `Command`. Une exception inattendue est alors enregistrée dans `FailureHistory` et présentée.
- **Demandes figées.** `AnalysisRequest` et `PeopleEdit` capturent la sélection au lancement. Une modification ultérieure de l’écran n’affecte pas le travail en cours.
- **Résultats périmés.** `DirectorySession` et `PeopleReadCoordinator` écartent les lectures remplacées par une demande plus récente.

## Parcours principaux

- **Analyse** : `AnalysisViewModel` → `AnalysisRunner` → `ReferenceRunner`. `AnalysisSession` porte les ressources de l’exécution. `FaceDetectionRun` et `OfflineMetadataRun` couvrent les modes sans analyse sémantique.
- **Reconnaissance** : `CatalogWorkspaceViewModel` → `CatalogRecognitionWorkflow` → `RecognitionCampaign`, qui enchaîne indexation, représentations et regroupement.
- **Personnes** : `PeopleWindow` est répartie en fichiers partiels (`Page`, `Edits`, `Ribbon`, `Context`, `Identities`, `Proposals`). `PeopleWorkspace` adapte le catalogue à la fenêtre.
- **Miniatures** : `ProgressiveThumbnailService` distingue les aperçus existants du décodage des originaux.

## Données locales

| Emplacement | Contenu |
| --- | --- |
| `%LOCALAPPDATA%\ImageCatalog\preferences.json` | Préférences |
| `%LOCALAPPDATA%\ImageCatalog\gallery-view.txt` | Mode d’affichage |
| `%LOCALAPPDATA%\ImageCatalog\search-layout.json` | Disposition de la fenêtre de recherche |
| `HKCU\Software\ImageCatalog`, valeur `CatalogPath` | Catalogue sélectionné |

Voir [la recherche photographique](../docs/recherche-photographique.md), [la reconnaissance sous Windows](../docs/reconnaissance-wpf.md) et [la validation des identités](../docs/validation-identites.md).

## Campagnes de recherche

SearchCampaign constitue les groupes. AnalysisViewModel conserve la garde et l’annulation entre les groupes. SearchMaintenance réutilise le contrôle XMP ou l’indexation sous la garde du catalogue. Voir la [recette multi-fenêtres](../docs/recherche-photographique.md#validation-windows).
