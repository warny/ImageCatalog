# Documentation technique

Ce dossier s’adresse aux personnes qui modifient ImageCatalog. Le [README principal](../README.md) explique l’utilisation. [FONCTIONNEMENT.md](../FONCTIONNEMENT.md) décrit les comportements en détail ; il faut le lire avant toute modification.

## Vue d’ensemble

ImageCatalog produit des titres, descriptions et mots-clés pour des séries de photos, puis les écrit dans des fichiers XMP placés à côté des originaux. Les originaux ne sont jamais modifiés. Un catalogue SQLite facultatif indexe les photos, les visages et les personnes.

Deux applications partagent les mêmes moteurs : une ligne de commande (CLI) et une application Windows (WPF).

```mermaid
graph TD
    Apps[ImageCatalog.Cli et ImageCatalog.Wpf] --> RecognitionPipeline
    Apps --> SFace[FaceRecognition.SFace]
    Apps --> Ollama
    RecognitionPipeline --> Index
    RecognitionPipeline --> Faces
    Index --> Formats
    Index --> FaceRecognition
    SFace --> FaceRecognition
    Formats --> Core
    Ollama --> Core
    Faces --> Core
```

Les applications référencent aussi directement `Index`, `Faces` et `Formats`. `Core` et `FaceRecognition` ne dépendent d’aucun autre projet ni d’aucun paquet NuGet.

| Projet | Rôle |
| --- | --- |
| [ImageCatalog.Core](../ImageCatalog.Core/README.md) | Contrats, pipeline d’analyse et état de reprise |
| [ImageCatalog.Formats](../ImageCatalog.Formats/README.md) | Images, EXIF et fichiers XMP |
| [ImageCatalog.Ollama](../ImageCatalog.Ollama/README.md) | Appels à l’IA par `IChatClient` |
| [ImageCatalog.Faces](../ImageCatalog.Faces/README.md) | Détection locale des visages (YuNet) |
| [ImageCatalog.FaceRecognition](../ImageCatalog.FaceRecognition/README.md) | Contrats des modèles de reconnaissance et similarité |
| [ImageCatalog.FaceRecognition.SFace](../ImageCatalog.FaceRecognition.SFace/README.md) | Modèle de reconnaissance SFace |
| [ImageCatalog.Index](../ImageCatalog.Index/README.md) | Catalogue SQLite, personnes et regroupement |
| [ImageCatalog.RecognitionPipeline](../ImageCatalog.RecognitionPipeline/README.md) | Calcul des représentations de visages |
| [ImageCatalog.Cli](../ImageCatalog.Cli/README.md) | Ligne de commande |
| [ImageCatalog.Wpf](../ImageCatalog.Wpf/README.md) | Application Windows |
| [ImageCatalog.Tests](../ImageCatalog.Tests/README.md) | Tests des moteurs |
| [ImageCatalog.Wpf.Tests](../ImageCatalog.Wpf.Tests/README.md) | Tests de l’interface sans WPF |
| [ImageCatalog.Wpf.WindowsTests](../ImageCatalog.Wpf.WindowsTests/README.md) | Tests des fenêtres réelles |

## Parcours d’une analyse

```mermaid
sequenceDiagram
    participant App as CLI ou WPF
    participant Runner as ReferenceRunner
    participant Pipeline as CatalogPipeline
    participant IA as IReferenceModel
    participant XMP as XmpFaceCache
    App->>Runner: photos, modèle, réglages
    Runner->>Runner: identifie la campagne et verrouille l’état
    Runner->>Pipeline: RunAsync
    Pipeline->>Pipeline: détecte les visages (facultatif)
    Pipeline->>XMP: lit les compagnons
    Pipeline->>IA: analyse chaque photo
    Note over Pipeline: Toutes les photos sont analysées avant la suite
    Pipeline->>IA: résume la série, puis révise chaque photo
    Pipeline->>XMP: vérifie, puis publie les compagnons un par un
    Runner->>Runner: finalise et supprime l’état de reprise
```

La synthèse et la révision sont facultatives. La reconnaissance des personnes est un traitement séparé : indexation, calcul des représentations, puis regroupement.

## Règles à préserver

- **Originaux en lecture seule.** Si une photo change pendant l’analyse, la publication est refusée.
- **Écriture atomique des XMP.** Le document est écrit dans un fichier temporaire, relu, puis mis en place. La version remplacée est conservée en `.bak`.
- **Empreintes persistées.** `CampaignIdentity` décide si une analyse est réutilisable. Renommer une propriété sérialisée dans ces calculs invalide les analyses existantes.
- **Noms privés.** Le modèle reçoit des alias locaux. Les noms ne lui sont transmis que si la [politique de divulgation](confidentialite-ollama.md) le permet.
- **Décisions humaines prioritaires.** Le regroupement automatique ne remplace pas une association confirmée.
- **Schéma SQLite vérifié.** À l’ouverture, le catalogue est comparé aux scripts de migration. Un script publié ne se modifie pas : on en ajoute un.

## Compiler et tester

Le SDK .NET 10 est requis. L’application WPF et ses tests natifs exigent Windows. Les projets de test sont des exécutables : utiliser `dotnet run`, pas `dotnet test`.

```powershell
dotnet build ImageCatalog.sln -c Release
dotnet run --project ImageCatalog.Tests -c Release
dotnet run --project ImageCatalog.Wpf.Tests -c Release
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release -- --background
```

Les avertissements sont traités comme des erreurs. Les conventions de code et de test figurent dans [AGENTS.md](../AGENTS.md). GitHub Actions compile la solution et exécute les deux premières suites à chaque pull request ([tests.yml](../.github/workflows/tests.yml)). Les tests natifs se lancent à la main.

## Où intervenir

| Besoin | Point de départ |
| --- | --- |
| Ajouter une option de ligne de commande | `Options.cs`, puis la classe concernée de `Commands/` |
| Utiliser un autre fournisseur d’IA | [ImageCatalog.Ollama](../ImageCatalog.Ollama/README.md#changer-de-fournisseur) |
| Modifier une étape de l’analyse | `ImageCatalog.Core/Pipeline/` |
| Prendre en charge un format d’image | `ImageFiles.cs`, `ImageFileFactory.cs` et `ImageSelection.cs`, puis `FaceImages.cs` pour les visages |
| Écrire une nouvelle propriété XMP | `XmpMerge` et les fichiers partiels de `XmpFaceCache` |
| Faire évoluer la base | [Procédure de migration](../ImageCatalog.Index/README.md#faire-évoluer-le-schéma) |
| Ajouter un écran | `ImageCatalog.Wpf/Features/`, puis la composition dans `App.xaml.cs` |

## Documents détaillés

| Sujet | Document |
| --- | --- |
| Analyse avec références aux personnes | [analyse-semantique-referencee.md](analyse-semantique-referencee.md) |
| Confidentialité des noms | [confidentialite-ollama.md](confidentialite-ollama.md) |
| Fusion des métadonnées XMP | [fusion-metadonnees-xmp.md](fusion-metadonnees-xmp.md) |
| Écriture des identités dans les XMP | [synchronisation-identites-xmp.md](synchronisation-identites-xmp.md) |
| Recherche photographique et albums | [recherche-photographique.md](recherche-photographique.md) |
| Édition manuelle | [edition-manuelle-metadonnees.md](edition-manuelle-metadonnees.md) |
| Catalogue SQLite | [catalogue-sqlite.md](catalogue-sqlite.md) |
| Reconnaissance dans l’application Windows | [reconnaissance-wpf.md](reconnaissance-wpf.md) |
| Validation des identités | [validation-identites.md](validation-identites.md) |
| Regroupement multi-ancrages | [multi-ancrages.md](multi-ancrages.md) |
| Consolidation R6b | [consolidation-r6b.md](consolidation-r6b.md) |
| Protocoles de vérification | [VERIFICATION.md](../VERIFICATION.md) |

Le dossier `tools/` contient des scripts Python de vérification et de mesure :

- `verify-reference-recovery.py` exerce la CLI compilée face à un faux serveur Ollama ;
- `verify-gps-recovery.py` contrôle la récupération des métadonnées avec ImageMagick et ExifTool ;
- `verify-sface-opencv.py` compare les résultats de SFace avec OpenCV ;
- `verify-person-grouping.py` et `compare-grouping.py` évaluent le regroupement ;
- `benchmark-catalog-layout.py` compare des organisations de la base.

## Finalisation de la recherche

Le [guide de recherche](recherche-photographique.md) explique les états, la sélection et les campagnes. Le [rapport de validation](r8-validation.md) distingue les contrôles exécutés et les vérifications Windows restantes.
