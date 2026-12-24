# ImageCatalog.Cli

Ligne de commande d’ImageCatalog. `Program.cs` choisit la commande d’après les options, puis délègue à une classe de `Commands/`.

| Classe | Rôle |
| --- | --- |
| `ReferenceCommand` | `--analyze-references`, `--restore-xmp`, `--resolve-people-references`, `--check-analysis-freshness` |
| `PeopleSyncCommand` | `--sync-people-xmp` |
| `AnalysisCommand` | Toutes les autres options : essaie d’abord `CatalogCommand`, puis indexe ou analyse un dossier |
| `CatalogCommand` | Opérations qui n’utilisent que le catalogue, comme le regroupement, la similarité ou la reconnaissance |
| `FacesOnlyCommand` | `--faces-only` |

`CommandScope` transforme Ctrl+C en annulation coopérative.

## Grammaires strictes

`Options` décrit les options générales. Les commandes exclusives ont leur propre grammaire (`GroupingOptions`, `SimilarityOptions`, `RecognitionOptions`, `PeopleSyncOptions`, `ReferenceOptions`), afin de refuser une option étrangère à la commande plutôt que de l’ignorer.

Pour ajouter une option : la déclarer dans la bonne grammaire, contrôler les combinaisons interdites dans la commande, puis compléter le tableau des options de [FONCTIONNEMENT.md](../FONCTIONNEMENT.md).

## Codes de sortie

| Code | Signification |
| --- | --- |
| 0 | Succès, aide ou version |
| 1 | Erreur, ou traitement terminé avec des erreurs |
| 2 | Arguments refusés par les commandes de référence, ou visage introuvable pour la similarité |
| 130 | Interruption par l’utilisateur |

Les erreurs vont sur la sortie d’erreur. Certaines commandes produisent un rapport JSON sur la sortie standard.

L’utilisation est décrite dans le [README principal](../README.md).
