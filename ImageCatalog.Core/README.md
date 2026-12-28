# ImageCatalog.Core

Contrats communs, pipeline d’analyse et état de reprise. Ce projet ne connaît ni les formats d’image, ni SQLite, ni le fournisseur d’IA.

## Pipeline

`CatalogPipeline.RunAsync` enchaîne les classes du dossier `Pipeline/` :

1. `FaceDetectionStage` détecte et publie les visages de toute la série (facultatif).
2. `PhotoAnalysisStage` lit les photos et les analyse une par une. Une file bornée limite les aperçus en mémoire.
3. `SeriesContextStage` et `SeriesSummarizer` résument la série par lots bornés.
4. `RevisionStage` révise chaque photo avec le contexte commun, ou garde l’observation initiale si la consolidation est désactivée.
5. `PublicationStage` vérifie toute la série, puis écrit les compagnons un par un.

La synthèse ne commence que lorsque toutes les photos sont analysées. `PipelineDependencies` regroupe les services partagés, `PipelineCheckpoint` sérialise les changements d’état et `PipelineProgress` garantit un pourcentage qui ne recule pas.

Réglages par défaut (`AnalysisDefaults`) : 2 lecteurs, 1 appel IA à la fois, 4 aperçus en attente.

## Interfaces principales

| Interface | Implémentation |
| --- | --- |
| `IImageFile`, `IImageFileFactory` | `ImageCatalog.Formats` |
| `IReferenceStore` : lit et publie un compagnon | `XmpFaceCache` (`Formats`) |
| `IReferencedIntelligence`, `IReferenceModel` : analyse, synthèse, révision | `ChatReferenceModel` (`Ollama`) |
| `IFaceDetector`, `IFacePreviewExtractor` | `ImageCatalog.Faces` |
| `IPhotographCatalog`, `ICatalogPeopleReader`, `ICatalogPeopleEditor` | `CatalogStore` (`Index`) |

## Reprise

`StateSession` choisit l’état compatible, prend un verrou exclusif et le garde jusqu’à la fin. `StateStore` lit et écrit le JSON, avec remplacement atomique. `StateConfigurationMismatchException` signale un état produit avec d’autres réglages. Après un succès réel, l’état est supprimé.

## Références aux personnes

`PersonReferences` associe à chaque photo des alias locaux (`IC_P…` pour une personne, `IC_F…` pour un visage). Le modèle cite ces alias ; ils sont validés, puis conservés sous forme de références. `ReferenceSummary` refuse toute référence absente du lot résumé.

`ICheckpointFixture` et le contexte confirmé de `CatalogPipeline` ne servent qu’aux tests.

## Recherche photographique

PhotoSearch sépare présence, disponibilité, état XMP, contrôle local, configuration, projection humaine et série. Any désactive une restriction. Unknown recherche une preuve manquante. Les nouveaux paramètres sont facultatifs pour les albums v1. Le contrat ne déclenche aucun contrôle de fichier.
