# ImageCatalog.Index

Catalogue SQLite des photos, des visages et des personnes. Dépend de `Core`, `Formats`, `FaceRecognition` et Microsoft.Data.Sqlite.

## Entrées principales

| Classe | Rôle |
| --- | --- |
| `CatalogStore` | Opérations sur la base |
| `CatalogIndexer` | Indexe les photos, les compagnons et les détections |
| `SemanticProjectionGuard` | Vérifie que les identités d’un compagnon sont encore autorisées |
| `PersonGroupingPolicy` | Seuils du regroupement |
| `PhotoEditSession` | Brouillon en mémoire de l’éditeur de photo |
| `CatalogIdGenerator` | Identifiants UUIDv7 marqués par le préfixe du catalogue |

`CatalogStore` est une classe partielle, répartie par sujet :

- **photos** : `PhotographStore`, `CatalogRoots`, `CatalogSearch` ;
- **recherche structurée** : `PhotoSearch`, `SearchAlbums`, avec les champs projetés par `SearchFacts` ;
- **visages** : `CatalogFaces`, `CatalogDetectionObservation`, `CatalogFaceSnapshot` ;
- **reconnaissance** : `CatalogRecognition`, `CatalogRecognitionPhoto`, `CatalogRecognitionScope`, `CatalogSimilarity` ;
- **regroupement** : `CatalogGrouping`, `CatalogGroupingCampaign`, `CatalogReevaluation`, `CatalogReviewCampaign`, `CatalogConsolidation`, `CatalogAmbiguities` ;
- **personnes** : `CatalogPersons`, `CatalogPersonIdentity`, `CatalogPeopleEditing`, `CatalogPeopleChanges`, `CatalogPersonMerge`, `CatalogPersonDeletion`, `CatalogPersonJournal`, `CatalogLifecycle` ;
- **consultation et édition** : `CatalogConsultation`, `CatalogPeopleProjection`, `CatalogManualEditing` ;
- **XMP** : `CatalogXmpPeople`, `PeopleSynchronization` ;
- **base** : `CatalogStore`, `CatalogSchema`, `CatalogUuidMigration`, `CatalogMaintenance`.

## Base de données

Un catalogue est un fichier `.imc` au schéma version 12, en journal WAL.

| Tables | Contenu |
| --- | --- |
| `CatalogInfo`, `StorageRoot` | Identité du catalogue et dossiers racines |
| `Photograph`, `Keyword`, `PhotographKeyword`, `PhotographSearch` | Photos, mots-clés et recherche plein texte FTS5 |
| `PhotographFacts`, `SearchAlbum` | Champs EXIF et XMP recherchables, albums dynamiques |
| `Detection`, `ReplacedDetection`, `FaceOccurrence`, `FacePortrait` | Détections, visages et portraits |
| `RecognitionProvider`, `RecognitionProcessing` | Modèles enregistrés et représentations |
| `Person`, `PersonName`, `PersonAssociation`, `PersonLifecycle` | Personnes, noms, liens et état |
| `PersonMerge`, `PersonOperation` | Fusions et journal |
| `GroupingEpoch`, `AutomaticAssociationDecision`, `GroupingRejection`, `GroupingAmbiguity` | Décisions du regroupement |

FindPhotos lit une page. SearchIds ne collecte que les UUID. SearchScope fige les chemins des UUID retenus dans une transaction de lecture. RecordInspection refuse une révision concurrente. Voir le [contrat v12](../docs/catalogue-sqlite.md#migration-012).

Règles d’accès :

- Les connexions sont courtes et sans pool, avec les clés étrangères actives. Leur délai d’attente est de 3 secondes.
- Chaque connexion vérifie que le fichier est toujours le même catalogue.
- L’indexation ne garde pas de transaction ouverte pendant la lecture d’un fichier ou le traitement d’une image.
- Une écriture préparée à l’avance contrôle de nouveau l’état observé avant de s’appliquer.

## Faire évoluer le schéma

1. Ajouter un script numéroté dans `Migrations/`. Ne pas modifier un script publié : la structure réelle est comparée au SQL livré.
2. Augmenter `CatalogStore.SchemaVersion`.
3. Appliquer le script dans `Create`, dans `Upgrade` et dans `ReadReferenceSchema`.
4. Tester la création, la migration depuis les versions antérieures et le refus d’un schéma altéré.

Une migration est précédée d’une sauvegarde `<catalogue>.avant-v<version>-<id>.sqlite` et s’effectue dans une seule transaction. Une simulation refuse de migrer.

## Regroupement des personnes

`CatalogStore.GroupPeople` compare les représentations avec celles des personnes existantes. Seuils par défaut : admission 0,35, référence fiable 0,40, écart minimal entre candidats 0,02. Un cas trop proche entre deux personnes est enregistré comme ambigu, sans choix automatique.

Voir [le catalogue SQLite](../docs/catalogue-sqlite.md), [la recherche photographique](../docs/recherche-photographique.md) et [le regroupement multi-ancrages](../docs/multi-ancrages.md).
