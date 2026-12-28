# ImageCatalog — fonctionnement général

> Référence fonctionnelle et technique. État du code examiné le 3 décembre 2026. **Lire ce document avant de modifier le projet et le mettre à jour après chaque modification** (voir [AGENTS.md](AGENTS.md)).

## Espace principal de recherche (R8)

Au démarrage, SearchWindow présente le catalogue connecté et le ruban partagé. Répertoires réactive la fenêtre historique MainWindow, désormais secondaire. Personnes ouvre son espace non modal sur la même génération de CatalogConnectionViewModel. La validation, les options, l’éditeur R7, la sauvegarde de la consigne et les gardes de traitement sont communs. La consultation n’initialise aucun moteur d’inférence. Les commandes de traitement de la sélection sont explicites et confirment leur périmètre.

Core définit PhotoSearch, PhotoPage et AlbumDefinition. Index traduit les critères en SQL paramétré sur PhotographSearch et ApplicablePersonAssociation. Le décompte et la page partagent une transaction de lecture courte. Les réponses annulées ou d’une connexion précédente ne sont plus publiées. Les changements de personnes, d’indexation et de traitements sont regroupés puis la sélection est recherchée par UUID. Les 80 fiches de la page servent à former des rangées virtualisées. La galerie utilise les fournisseurs interrépertoires et la fiche affiche les données indexées même hors ligne.

La migration 012 ajoute SearchAlbum et PhotographFacts. Les anciens enregistrements sans projection restent non vérifiés jusqu’à leur indexation. La présence d’une analyse ne garantit pas sa fraîcheur. Lire le [contrat, l’audit et les limites](docs/recherche-photographique.md) et les [règles de migration](docs/catalogue-sqlite.md#migration-012). Les tests SearchTests et ManualEditorTests couvrent le moteur, les albums, la migration et les zones R7. ProgressiveThumbnailTests vérifie le cache hors ligne. SearchControls est destiné au test WPF natif.

La page affichée reste la référence de la pagination tant que la suivante n’est pas publiée : annuler un changement de page ne saute aucun résultat. La disposition de la fenêtre est relevée à la demande de fermeture, puis enregistrée dans search-layout.json. Un compagnon illisible laisse les indicateurs non vérifiés, mais les champs EXIF de l’original restent recherchables.

## Édition manuelle d’une photo indexée (R7)

Depuis la galerie, la vue détaillée ou les photographies associées d’une personne, **Modifier les métadonnées…** ouvre une session WPF sur une photo du catalogue. Ctrl+M sur la vignette donne le même accès. PhotoEditSession porte les modifications jusqu’à la validation explicite. Le titre et la description x-default emploient des segments de texte et des pointeurs TEI atomiques. La recherche @ utilise les associations admissibles et le brouillon. @@ interroge le catalogue et prépare si nécessaire un lien confirmé sans occurrence. Les mots-clés saisis forment la liste finale.

Les zones libres de la photo orientée restent indépendantes du cache YuNet et de SFace. Le XMP conserve leurs rectangles MWG et une extension de provenance. SQLite v11 réutilise les liens personne/photo. Les corrections éditoriales protégées survivent aux recalculs ordinaires. L’option de remplacement explicite s’applique champ par champ. La synchronisation IPTC et la résolution hors ligne actualisent les noms.

Le rédacteur contrôle le compagnon et l’original, publie le XMP pendant la transaction d’identités puis réindexe la seule photo. Une reprise après échec d’indexation vérifie le condensat publié. Une interruption entre remplacement et validation SQL exige une vérification des deux ressources. Annuler une frappe (Ctrl+Z) restaure les pointeurs d’identité avec le texte. Le [guide R7](docs/edition-manuelle-metadonnees.md) précise les limites, la récupération et la recette Windows. Exécuter `dotnet run --project ImageCatalog.Tests -- --r7` pour les contrôles ciblés et ImageCatalog.Wpf.WindowsTests sous Windows pour le document WPF.

En l’absence de compagnon, le brouillon simule la fusion Complete de R6b en mémoire. La création reprend cette fusion avant les corrections, même pour un titre seul. Une désignation IPTC sans identifiant reste documentaire. Les références aux occurrences copiées sont vérifiées par URI et par association. Une modification de projection conserve l’empreinte initiale de l’analyse et ses pointeurs. Une observation obsolète reste recalculable. Les corrections utilisateur seules passent dans Edits. Les mots-clés encore gérés conservent leurs références à travers une fusion ultérieure et suivent les renommages.

## Consolidation facultative

La consolidation regroupe la synthèse collective facultative et la révision des observations. AutoConsolidate est activé par défaut. ConsolidationModel et ConsolidationThink héritent indépendamment des choix visuels si laissés vides. Les deux clients Ollama partagent le serveur, la politique nominative, les consignes, le journal et les plafonds. Le modèle de texte reçoit les observations filtrées et les alias. Son identité et son niveau participent aux clés de synthèse et de révision. La clé des observations initiales reste indépendante.

La résolution hors ligne d’un compagnon mixte évalue chaque champ selon son propriétaire. Les corrections ont priorité, les textes générés encore gérés conservent leur élision et seuls les termes référencés gérés sont actualisés. Les deux registres de publication sont recalculés dans la même écriture.

Les empreintes ObservationPromptKey, SummaryPromptKey et RevisionPromptKey distinguent les trois consignes. En mode automatique, une modification de la révision réutilise la synthèse. Une modification de la synthèse conserve les observations et les révisions dont le contexte local reste identique. Les campagnes antérieures avec une empreinte globale personnalisée peuvent nécessiter une nouvelle analyse. Les paramètres WPF avertissent si le niveau hérité est incompatible ou inconnu. La CLI avertit en cas de changement de modèle avec un niveau hérité non vérifié. La valeur demandée est transmise sans substitution.

EditorialReviewTests couvre la résolution mixte sans synchronisation catalogue, la reprise après interruption sur deux photos, la révision sans synthèse, les trois changements de prompt et les avertissements de réflexion.

Une analyse sans consolidation conserve dans le compagnon une observation InitialOnly, sans synthèse ni clé de révision fictive. Une révision compatible déjà publiée est conservée lors d’une reprise. **Consolider uniquement** impose des observations compatibles sur toute la sélection, ignore la détection et bloque avant le premier appel IA si une observation manque. La publication utilise les mêmes règles éditoriales et la même réconciliation. Les modes de campagne ont des clés de reprise distinctes. Les tests EditorialReviewTests et WPF portables contrôlent les paramètres HTTP, la présence d’images, les reprises et les refus. Voir [les modes CLI et la validation Windows](docs/analyse-semantique-referencee.md#consolidation-facultative).

## 1. Finalité

ImageCatalog est une application C# disponible en ligne de commande et via une interface Windows, qui analyse des **séries de photographies avec un modèle de vision utilisé via Ollama**. Elle extrait les métadonnées EXIF accessibles, produit un titre, une description et des mots-clés pour chaque image, synthétise un contexte commun à la série, puis révise les descriptions individuelles en tenant compte de ce contexte. Les métadonnées finales sont enregistrées dans des **fichiers XMP compagnons** (« sidecars »).

Les images originales sont **ouvertes en lecture uniquement** : pas de modification des EXIF intégrés ni de réencodage de l'original. Les résultats textuels de l'IA sont demandés en français. Ce programme ne constitue pas encore une base de recherche ou un index vectoriel : il enrichit les images pour leur exploitation dans un catalogueur externe.

**Formats admis :** JPEG (.jpg/.jpeg), PNG, GIF et BMP. Pour un GIF animé, seule la première trame est analysée.

**Plateforme :** bibliothèques et CLI ciblant `net10.0` via `Directory.Build.props`, interface WPF ciblant `net10.0-windows`, SDK 10.0.100 avec `rollForward: latestFeature` défini dans `global.json`. Dépendances principales : CommandLineParser 2.9.1 et Magick.NET-Q8-AnyCPU 15.1.0 ; Ollama accessible en HTTP(S).

## 2. Architecture et responsabilités

La [documentation technique](docs/README.md) présente les dépendances, le parcours d’une analyse et un README par projet.

| Projet | Responsabilités principales |
| --- | --- |
| `ImageCatalog.Cli` | Analyse des options, sélection des images, verrou du fichier d'état, configuration HTTP, Ctrl+C et codes de sortie |
| `ImageCatalog.Core` | Contrats `IImageFile`, `IImageFileFactory`, `IReferenceStore`, `IReferenceModel` ; orchestration `CatalogPipeline`, validation `PhotoText`, état `RunState` / `StateStore` |
| `ImageCatalog.Formats` | Adaptateurs de formats, lecture EXIF JPEG native, extraction EXIF PNG, génération d'aperçus avec Magick.NET et écriture XMP |
| `ImageCatalog.Ollama` | Analyse, synthèse et révision par l’interface standard `IChatClient`, et implémentation de cette interface pour `/api/chat` d’Ollama |
| `ImageCatalog.Faces` | Détection locale YuNet et extraction de portraits |
| `ImageCatalog.FaceRecognition` | Contrats des modèles de reconnaissance et similarité |
| `ImageCatalog.FaceRecognition.SFace` | Fournisseur SFace, avec un modèle fourni par l’utilisateur |
| `ImageCatalog.Index` | Catalogue SQLite, indexation, personnes et regroupement |
| `ImageCatalog.RecognitionPipeline` | Calcul incrémental des représentations de visages |
| `ImageCatalog.Tests` | Exécutable de tests sur les formats, les XMP, la reprise, le pipeline et les échanges HTTP simulés |
| `ImageCatalog.Wpf` | Interface Windows, navigation, galerie, préférences et orchestration d’une analyse dans le processus |
| `ImageCatalog.Wpf.Tests` | Exécutable de tests des composants portables de l’interface |
| `ImageCatalog.Wpf.WindowsTests` | Exécutable de tests des fenêtres réelles, sous Windows |

Le pipeline dépend d'**interfaces** plutôt que des implémentations de formats et de l'IA ; le CLI et l’application Windows assemblent les implémentations concrètes.

### Répartition du code

Les classes d’orchestration enchaînent des étapes et délèguent chaque traitement à une classe dédiée.

| Point d’entrée | Composants |
| --- | --- |
| `Program.cs` de la CLI | `Commands/` contient une classe par commande : analyse, visages seuls, catalogue, références et synchronisation des personnes. `CommandScope` porte les ressources communes. |
| `CatalogPipeline` | `Core/Pipeline/` contient une classe par étape (détection, analyse, contexte, révision, publication), ainsi que `PipelineChecks`, `PipelineCheckpoint`, `PipelineProgress` et `ConfirmedContexts`. |
| `ReferenceRunner` | `CampaignIdentity` calcule les empreintes persistées. Les noms des propriétés sérialisées font partie de ces empreintes. |
| `ChatReferenceModel` | Prompts, reprises et validation. Ne dépend que de `IChatClient`. `ChatAnswer` réunit les fragments reçus. |
| `OllamaChatClient` | Implémentation de `IChatClient` pour Ollama. `OllamaResponseReader` décode le flux borné de réponses. |
| `OllamaClient` | Assemble les deux classes précédentes pour la CLI et l’application Windows. |
| `IModelCatalog` | Liste des modèles et niveaux de réflexion, avec l’implémentation `OllamaModelCatalog`. |
| Écriture XMP | `XmpObservation`, `XmpAnalysisPublication`, `XmpEditorialRefresh`, `XmpNamePublication` et `OriginalMetadataReading` séparent lecture, décision et publication. |
| `CatalogStore` | `CatalogGroupingCampaign`, `CatalogReviewCampaign` et `PeopleSynchronization` portent les campagnes longues. |
| `CatalogIndexer` | `SemanticProjectionGuard` vérifie que les identités d’un compagnon sont encore autorisées par le catalogue. |
| `AnalysisRunner` (WPF) | `AnalysisSession`, `FaceDetectionRun`, `CatalogReconciler` et `OfflineMetadataRun`. |
| `CatalogRecognitionWorkflow` (WPF) | `RecognitionCampaign` enchaîne les étapes, `GroupingPresentation` formate le bilan. |
| `PeopleWindow` (WPF) | Fichiers partiels `Page`, `Edits`, `Ribbon`, `Context`, `Identities` et `Proposals`. `PeopleEdit` fige la sélection d’une édition. `ProposalDialog`, `AmbiguityDialog`, `AmbiguityPresentation` et `PersonFaceBrowser` présentent les comparaisons. |

## 3. Traitement complet

```text
Dossier -> filtrage et tri -> état JSON / verrou
                               |
              Cache valide ? --+-- oui : réemploi de l'analyse
                               |
                              non
                               v
                  Lecture EXIF + aperçu PNG 512x512
                               |
                   Canal borné de prévisualisations
                               |
                     Analyse IA individuelle
                               |
                  Validation + sauvegarde dans l'état
                               |
               [barrière : toutes les images analysées]
                               |
                  Synthèse du contexte de la série
                               |
                    Révision IA de chaque fiche
                               |
                  Validation + sauvegarde dans l'état
                               |
                 Vérification des empreintes sources
                               |
                 dry-run ? -- oui -> fin sans XMP
                               |
                              non
                               v
                    Écriture séquentielle des XMP
                               |
                    Vérification finale des sources
                               |
                    Finalisation sous verrou
```

### 3.1 Sélection des fichiers

L'application examine le dossier demandé par `--directory`. La recherche est **non récursive** par défaut ; `--recursive` inclut les sous-dossiers, qui sont alors considérés comme appartenant à **une seule série**. Les extensions acceptées sont configurables dans la liste des formats gérés. Les motifs d'inclusion sont des *globs* portant sur le nom du fichier et séparés par des points-virgules ; l'exclusion de noms est une **expression régulière**. Les fichiers retenus sont triés par chemin.

Le service partagé par le CLI et WPF vérifie que le chemin de l’état et celui de son verrou ne désignent ni une image ni un XMP. Il refuse les liens comme fichiers d’état ou de verrou. Un verrou exclusif sur `<state>.lock` interdit deux exécutions concurrentes utilisant le même état.

### 3.2 EXIF et préparation de l'image

Pour chaque fichier qui n'a pas d'analyse initiale réutilisable :

1. Lire une empreinte `SourceStamp` formée de la **taille** et de la **date de dernière modification UTC**.
2. Capturer les indices documentaires autorisés et les identités persistantes de la photo. Vérifier la concordance avec les annotations confirmées du catalogue actif.
3. Décoder et orienter la première trame, vérifier ses dimensions et ajuster son champ entier dans 512 × 512 pixels sans recadrage.
4. Transmettre le PNG et ses dimensions à la file bornée. Vérifier les dépendances avant publication.

Les originaux peuvent être volumineux, notamment sur NAS ; le parallélisme des lecteurs augmente l'utilisation mémoire.

### 3.3 Analyse IA

L’accès au modèle passe par `IChatClient`, l’interface standard de Microsoft (paquet `Microsoft.Extensions.AI.Abstractions`). `ChatReferenceModel` transmet le modèle, la température, le format JSON, la limite de réponse et la réflexion par `ChatOptions`, et l’aperçu par `DataContent`. Une limite de -1 devient l’absence de `MaxOutputTokens`. Les niveaux `false`, `low`, `medium` et `high` utilisent `ReasoningOptions.Effort` ; `default` ne transmet rien ; `true` et les niveaux propres à un modèle passent par la propriété additionnelle `think`.

Ollama est le seul fournisseur livré. Pour en utiliser un autre, fournir son `IChatClient` à `ChatReferenceModel` aux deux points d’assemblage : `Options.CreateClient` pour la CLI et `AnalysisRunner.AnalyzeAsync` pour Windows. Les reprises réseau s’appliquent aux `HttpRequestException`. Le délai par tentative relève de l’implémentation. `num_ctx` est un réglage de `OllamaChatClient`. La découverte des modèles, absente de l’interface standard, passe par `IModelCatalog`. Certains messages d’erreur et libellés nomment encore Ollama.

`OllamaChatClient` appelle `POST /api/chat` d'Ollama avec `stream=true`, `format=json`, `think=false` par défaut, `temperature=0`, une fenêtre `num_ctx` et une limite de réponse `num_predict` paramétrables (2 048 tokens de sortie par défaut). L'aperçu est envoyé sous forme Base64, avec la projection locale et le contexte documentaire. Les fragments sont réunis avant validation.

Les réponses sont structurées en `PhotoText` :
- **Title** : obligatoire et non blanc. Le prompt demande un titre factuel et concis sans fixer de longueur. La longueur seule ne déclenche aucun réessai. Le titre complet est conservé dans les checkpoints JSON et le XMP, et la fiche WPF l’affiche avec retour à la ligne. Les checkpoints déjà compatibles restent réutilisables ;
- **Description** : non vide, destinée notamment à la recherche et à l'identification du type d'image ;
- **Keywords** : au moins une chaîne non vide après normalisation, sans plafond de nombre ;
- Les références entre crochets deviennent des pointeurs TEI après validation.

Une réponse qui ne respecte pas les contraintes métier est redemandée jusqu'à **3 essais sémantiques**. Le client HTTP retente au maximum deux fois supplémentaires les erreurs réseau admissibles et les réponses HTTP 429/5xx. Une réponse Ollama JSON invalide, vide ou explicitement tronquée fait échouer le traitement. Les prompts interdisent d'inventer une localisation, une date ou une identité.

Chaque analyse validée produit immédiatement un **checkpoint JSON**.

### 3.4 Contexte global puis révision

Une fois **toutes les analyses initiales terminées**, leurs descriptions sérialisées constituent les observations de la série. Le modèle établit un contexte commun en distinguant éléments récurrents, hypothèses et différences. Lorsque le volume dépasse `--context-batch-chars`, une synthèse **hiérarchique** regroupe les observations en lots, puis les résumés, jusqu'à une synthèse unique. Les bornes sont en **caractères, pas en tokens** ; profondeur limitée à 16. Une observation unitaire trop grande ou une absence de réduction suffisante entraîne une erreur.

Chaque `PhotoText` initial est ensuite **révisé séparément** avec le contexte partagé ; les informations propres à l'image doivent rester propres à cette image. Les résultats sont validés et enregistrés. Le contexte et les révisions disposent de clés de cache dépendant des observations et de la synthèse réelle.

**Attention :** la synthèse de série reste une inférence. Elle ne prouve pas qu'un lieu, un événement ou une personne soit présent dans chaque photographie.

### 3.5 Écriture des sidecars XMP

L’application écrit les métadonnées sémantiques dans les XMP une fois les phases d’analyse et de révision validées. La sauvegarde optionnelle des régions de visage intervient plus tôt. Elle vérifie encore les empreintes des fichiers sources avant les écritures. Avec `--dry-run`, les analyses et l'état JSON sont conservés sans écrire de sidecars.

| Mode | Fichier original | Sidecar |
| --- | --- | --- |
| `stem` (par défaut) | `photo.jpg` | `photo.xmp` |
| `append` | `photo.jpg` | `photo.jpg.xmp` |

Une collision entre sidecars de plusieurs images (ex. `photo.jpg` et `photo.png` en mode `stem`) entraîne un refus avant le traitement.

**Nouveau XMP :** création d'un document RDF/XMP avec `dc:title` et `dc:description` en `rdf:Alt / x-default`, les mots-clés en `dc:subject / rdf:Bag` (sans doublons insensibles à la casse), et les informations EXIF disponibles dans les espaces de noms EXIF/TIFF/CIPA.

**XMP existant :** modification de `dc:title` et `dc:description` pour `x-default`, et fusion des mots-clés IA révisés dans `dc:subject/rdf:Bag`. Les mots-clés antérieurs (manuels ou générés) sont conservés, avec déduplication insensible à la casse ; la première graphie et l'ordre des entrées conservées sont préservés. Un sujet absent ou vide est créé ou complété. Les structures de sujet ambiguës ou non prises en charge sont rejetées avant écriture. Les autres langues et propriétés sont préservées et les EXIF ne sont pas actualisés : `AddInitialMetadata` n'est invoqué que pour la création d'un sidecar. Le moteur fournit des mots-clés validés sans plafond de nombre ; un appel direct au writer avec une liste vide sur un XMP existant conserve ses mots-clés sans modification.

Le writer prépare un fichier temporaire dans le même répertoire. Pour un sidecar existant, il vérifie qu'il n'a pas été modifié pendant la préparation, puis utilise `File.Replace` avec sauvegarde `*.bak` horodatée. Les remplacements s'effectuent **séquentiellement**, mais **sans transaction globale** : si une écriture échoue en fin de lot, des XMP précédents peuvent déjà avoir été remplacés. Aucune exclusion mutuelle n'est assurée avec un logiciel de catalogage externe.

## 4. Cache, reprise et concurrence

### Sélection et cycle de vie

Le CLI et WPF utilisent `StateSession` pour ouvrir, reprendre et finaliser un traitement. Le chemin relatif de l’état est résolu dans le dossier d’images. La clé SHA-256 version 1 conserve les mêmes champs et la même sérialisation que les versions précédentes. Elle couvre le dossier source, le modèle, l’URL, les consignes, le contexte, la sélection et la convention XMP. Les réglages de concurrence, le délai HTTP et la simulation sont indépendants de cette clé.

**Analyser** et le lancement CLI ordinaire cherchent la génération compatible et reprenable la plus récente, puis essaient le chemin configuré. Le JSON est relu sous verrou pour vérifier sa clé. Les anciens noms de réanalyse reconnus par WPF restent pris en charge. Un état incompatible est conservé. Un JSON illisible est signalé avec son chemin et laissé sur disque.

**Forcer une réanalyse** et l’option CLI `--force` réservent une nouvelle génération vierge sous le verrou de sélection. Le JSON de la nouvelle génération porte d’abord `SupersessionPending`. Tous les états compatibles de la même famille, y compris au chemin configuré et sous l’ancienne convention de nommage, sont ensuite marqués comme remplacés sous leurs verrous respectifs. Leurs données restent sur disque. Le marqueur de la nouvelle génération est effacé avant le premier travail. Une reprise ordinaire termine la transition si elle a été interrompue après la réservation. Après la suppression du JSON d’une génération forcée terminée, les générations qu’elle a remplacées restent exclues de la sélection.

Les valeurs numériques JSON de `Lifecycle` sont stables :

- `0` (`Incomplete`) désigne un traitement incomplet ou dont de nouveaux travaux sont en cours.
- `1` (`Interrupted`) indique une interruption enregistrée. Un arrêt brutal peut laisser le statut précédent et la reprise reste possible.
- `2` (`Finalized`) indique que les écritures ont abouti et que le nettoyage reste à faire. La reprise revalide les dépendances. Avant tout nouveau travail, l’état revient à `Incomplete`. Une simulation qui réutilise tous les résultats conserve le statut terminal et le JSON.
- `3` (`Superseded`) exclut le JSON de la sélection. Les résultats restent sur disque.

Les nouveaux champs sont additifs. L’absence de `Lifecycle` vaut état incomplet. L’absence de checkpoint XMP déclenche la vérification de conformité par le writer.

### Points de reprise

- L’analyse initiale et chaque révision sont enregistrées individuellement après validation. Leur réutilisation exige une clé compatible et des données valides. Une photo est identifiée par son chemin, sa taille et sa date UTC. Une modification qui conserve taille et date peut échapper à la détection.
- La synthèse globale conserve sa clé d’observations. Les réponses intermédiaires sont indexées par SHA-256 des entrées ordonnées, sous la clé d’observations courante. L’état en conserve au plus 1 024, chacune bornée à la taille de lot configurée. Une synthèse terminée libère ces résultats intermédiaires. Le contexte et sa réponse déterminent la réutilisation des révisions.
- Le moteur vérifie toutes les sources avant la phase XMP. Il vérifie à nouveau chaque source autour de l’opération individuelle, puis la série complète avant toute finalisation réelle. Cette dernière passe lit les tailles et dates UTC. Une modification détectée conserve l’état et les XMP déjà publiés. Une modification ultérieure ou qui préserve les deux attributs peut échapper aux vérifications.
- Chaque checkpoint XMP associe l’empreinte et le contexte du résultat mis en cache au chemin du compagnon, au SHA-256 de la révision et au SHA-256 des octets publiés ou vérifiés. Un compagnon modifié ou manquant repasse par les règles de fusion du writer. Un compagnon déjà conforme conserve ses octets, même si le processus s’est arrêté avant le checkpoint. Les propriétés tierces et les variantes linguistiques restent présentes.
- Les XMP vérifiés comptent dans la progression. Seule une création ou modification effective déclenche la notification utilisée par la galerie.

### Finalisation, concurrence et durabilité

Après le succès de toutes les étapes réelles, la session enregistre l’état terminal et supprime le JSON sous son verrou. Une annulation observée avant la finalisation conserve le dernier checkpoint validé. La finalisation engagée va jusqu’au résultat de nettoyage. Le marquage d’une interruption relit le dernier JSON durable. Une erreur pendant ce marquage est journalisée et laisse remonter l’erreur ou l’annulation du traitement. En cas d’échec de nettoyage, les écritures restent réussies et l’interface affiche un avertissement distinct. La reprise revalide les dépendances et permet de retenter le nettoyage. Une simulation conserve toujours ses résultats IA et son JSON, et peut être suivie d’une exécution réelle avec la même clé.

Les verrous exclusifs `<état>.lock` et `<état configuré>.selection.lock` protègent respectivement le checkpoint et la sélection de générations utilisant le même chemin configuré. Les fichiers de verrou restent sur disque pour éviter une course sur leur recréation. Des chemins configurés différents, des alias de répertoires ou des logiciels tiers peuvent toujours viser les mêmes XMP. Les protections contre les collisions nominales et les liens sur les fichiers d’état et de verrou sont conservées. Les anciennes générations, les temporaires orphelins et les sauvegardes XMP restent en place.

Le JSON complet est sérialisé vers un temporaire unique dans le même dossier. Le flux est fermé avant la première tentative de remplacement atomique du JSON principal. En cas d’erreur d’E/S ou d’accès refusé, le remplacement est réessayé jusqu’à trois fois, avec 100 ms d’attente annulable entre les tentatives. Le même temporaire est réutilisé sous le même sémaphore. En cas d’échec définitif, la dernière exception remonte et le JSON précédent est conservé. Le vidage des buffers système jusqu’au support physique et la synchronisation du répertoire dépendent du système de fichiers et du NAS. Une coupure électrique peut donc remettre en cause le dernier checkpoint. Les écritures XMP et JSON constituent deux opérations distinctes.

### Mesure sur 500 photographies

La commande `dotnet run --project ImageCatalog.Tests -c Release -- --checkpoint-benchmark` prépare des séries de 50, 200 et 500 JPEG dérivés d’une image de test avec EXIF, avec des réponses IA simulées. Elle utilise le writer réel et mesure séparément chaque sérialisation complète avec remplacement atomique du JSON. Le temps des sauvegardes exclut les écritures XMP, l’inférence, la lecture des photos et le checkpoint de finalisation. Le temps de reprise inclut le chargement du JSON, la vérification des XMP et la vérification finale des sources.

| Photos | État avant XMP | État avec XMP | Checkpoints XMP | Volume JSON cumulé | Temps checkpoints | Reprise | Appels IA et modifications XMP évités |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 50 | 87 234 o | 101 884 o | 50 | 4 735 275 o | 65 ms | 5,4 ms | 104 / 50 |
| 200 | 347 684 o | 406 484 o | 200 | 75 446 200 o | 230 ms | 15,6 ms | 411 / 200 |
| 500 | 868 484 o | 1 015 484 o | 500 | 471 065 500 o | 1 188 ms | 18,0 ms | 1 026 / 500 |

Sur 500 photos, le checkpoint médian prend 1,96 ms et le 95e centile 3,07 ms. Le volume cumulé représente les octets JSON sérialisés au fil des remplacements. Chaque version remplace la précédente. Le résultat sur stockage local Linux justifie de conserver la sérialisation complète. Le coût sur SMB reste à mesurer.


## 5. Exécution et options

Préparer un serveur Ollama et un **modèle réellement compatible vision** ; ne pas supposer qu'un modèle l'est uniquement parce qu'il est configuré par défaut.

```powershell
dotnet build ImageCatalog.sln -c Release
dotnet run --project ImageCatalog.Tests -c Release

# Première passe sans XMP : conserve l'état des analyses.
dotnet run --project ImageCatalog.Cli -c Release -- --directory 'D:\Photos\Serie' --state 'C:\Temp\serie.json' --dry-run

# Seconde passe : réutilise l'état et écrit les XMP.
dotnet run --project ImageCatalog.Cli -c Release -- --directory 'D:\Photos\Serie' --state 'C:\Temp\serie.json'
```

| Option | Défaut | Usage |
| --- | --- | --- |
| `--directory` | obligatoire | Dossier d'origine |
| `--recursive` | non | Inclure les sous-dossiers |
| `--model` | `qwen3.5:4b` | Modèle Ollama |
| `--ollama-url` | `http://localhost:11434/` | URL du serveur Ollama |
| `--instruction` | vide | Consigne utilisateur |
| `--readers` / `--ai-workers` | 2 / 1 | Niveaux de parallélisme |
| `--queue-capacity` | 4 | Taille de la file bornée |
| `--context-batch-chars` | 12000 | Taille d'un lot (caractères) |
| `--context-window` | 16384 | Fenêtre du modèle (tokens) |
| `--timeout-seconds` | 300 | Timeout HTTP en secondes |
| `--state` | `imagecatalog-state.json` | Chemin de l'état |
| `--include-extensions` | `jpg;jpeg;png;gif;bmp` | Extensions retenues |
| `--exclude-extensions` | vide | Extensions ignorées |
| `--include-pattern` | `*` | Globs d'inclusion, séparateur `;` |
| `--exclude-pattern` | vide | Regex d'exclusion |
| `--sidecar-naming` | `stem` | `stem` ou `append` |
| `--dry-run` | non | Analyse sans écriture XMP |
| `--force` | non | Démarre une nouvelle génération d’analyse |

Afficher les arguments exacts : `dotnet run --project ImageCatalog.Cli -- --help`.

**Codes de sortie constatés dans `Program.cs` :** `0` pour le succès/l'aide, `130` pour Ctrl+C et `1` pour les erreurs, y compris les arguments rejetés par CommandLineParser. La mention du code `2` dans le README d'origine était incorrecte.

## 6. Tests et restrictions

`ImageCatalog.Tests` est un **exécutable de vérification** à lancer avec `dotnet run`, pas une suite standard `dotnet test`. Il contrôle les formats pris en charge, les aperçus, l'immutabilité des images, les manipulations XMP, les barrières de phase, la reprise et le protocole HTTP avec un client simulé. `VERIFICATION.md` rapporte **24 vérifications réussies sur la version précédemment livrée** ; cela **ne vaut pas validation de la migration .NET 10**.

`ChatClientTests` exécute l’analyse avec un `IChatClient` factice, puis fige le JSON envoyé à Ollama, les options de réflexion, la reprise d’un serveur occupé et la découverte des modèles.

Le workflow GitHub Actions `.github/workflows/tests.yml` compile la solution sous Windows, puis exécute `ImageCatalog.Tests` et `ImageCatalog.Wpf.Tests` à chaque pull request et à chaque mise à jour de `main`. L’IA y est simulée. `ImageCatalog.Wpf.WindowsTests` exige un bureau interactif et reste à lancer à la main.

`PipelineComponentTests` contrôle la progression et les contextes confirmés sans fichier ni inférence. Dans `ImageCatalog.Wpf.Tests`, `PresentationTests` contrôle les règles d’édition des personnes et les textes de comparaison sans WPF.

Les éléments suivants nécessitent une validation en environnement réel : exactitude des descriptions générées, modèle vision disponible, performance sur NAS/SMB, fiabilité des remplacements de fichiers sur le système de fichiers cible, et import des XMP par la version de **Lightcraft** utilisée. Ne pas faire fonctionner un catalogueur externe en écriture simultanée sur les sidecars.

## 7. Points d'attention et évolutions envisageables

1. **Mots-clés d'un XMP existant :** la fusion non destructive conserve aussi les anciens mots-clés IA, car le format actuel ne distingue pas leur provenance des mots-clés manuels. Les réanalyses peuvent donc enrichir progressivement la liste, sans retirer les mots-clés devenus obsolètes. Pour forcer une réanalyse plutôt que réutiliser les résultats du cache, choisir un nouveau fichier d'état.
2. **EXIF dans les XMP :** ajout uniquement lors de la création du sidecar et uniquement pour certains champs ; les valeurs sont des chaînes sérialisées et ne sont pas garanties conformes à tous les consommateurs XMP.
3. **Sécurité et robustesse :** aucune transaction multi-fichiers ; verrou exclusif uniquement sur l'état, pas sur les sidecars. Garder les sauvegardes XMP.
4. **Ressources :** les gros décodages Magick.NET et les aperçus en mémoire peuvent augmenter l'usage RAM. La synthèse hiérarchique réduit les prompts mais ne garantit ni précision ni absence d'hallucinations.
5. **Maintenance documentaire :** toute modification fonctionnelle, de contrat, de paramètres, de comportement XMP, de format, de flux IA, de tests ou de version .NET doit être reflétée **dans ce document au sein de la même modification**. Si un comportement décrit change, modifier aussi le README et les tests associés.

Les tests XMP lisent les fichiers avant les comparaisons binaires afin de compiler avec le SDK .NET 10, avec les mêmes assertions.

## Interface Windows

Le projet `ImageCatalog.Wpf` cible `net10.0-windows` et assemble ses modules MVVM dans une fenêtre à panneaux redimensionnables. La navigation charge seulement les racines au démarrage et les enfants directs lors du développement d’un nœud. Un chemin UNC validé ajoute son serveur et son partage au groupe Réseau. Un échec conserve la dernière sélection valide. Les scans travaillent hors du thread d’interface et seule la dernière demande en cours peut publier son résultat.

La sélection non récursive des images de la galerie passe par `ImageSelection` dans Formats. Le CLI utilise le même service avec ses filtres et son option de récursion.

La galerie regroupe les miniatures en rangées selon la largeur et le zoom. Un `VirtualizingStackPanel` recycle les rangées avec un défilement en pixels. La vue détaillée et la galerie partagent les mêmes modèles de photos et le même service de miniatures. Le zoom de 50 à 200 % agit uniquement sur les tuiles.

### Miniatures progressives

Une tuile réalisée demande une miniature. Le service vérifie l’empreinte de l’original, puis consulte le cache mémoire, les sous-répertoires configurés dans leur ordre, le cache natif Windows et l’original. Seule la version WIC issue de l’original et vérifiée contre son empreinte est définitive. Une miniature externe s’affiche immédiatement lorsqu’elle est disponible et reste en place si l’amélioration échoue pour une raison transitoire. Une modification confirmée de l’original invalide les pixels précédents et déclenche au plus une nouvelle tentative. Une miniature Windows provisoire mémorisée est publiée immédiatement après validation de son empreinte. Les sous-répertoires sont ensuite réexaminés avant le décodage définitif. Un résultat définitif valide est réutilisé directement. Les vérifications se font hors Dispatcher, avant de publier une nouvelle miniature externe et après le décodage de l’original. Les empreintes combinent taille et date UTC et peuvent manquer une modification conservant les deux attributs. La version définitive conserve les proportions, l’orientation EXIF 1 à 8 et un côté long de 384 pixels au plus. Les miniatures externes utilisent leur propre orientation.

Le CLI et WPF chargent une configuration immuable `thumbnail-providers.json` à côté de l’application, quel que soit le répertoire de travail. Le fichier est inclus dans la compilation et les publications. S’il est absent, la règle intégrée est `.thumb/{FileName}.jpg`. Un fichier présent mais invalide produit un diagnostic avec son chemin. Chaque définition de `SubDirectories` contient un `Name` composé d’un seul segment et un `FileNamePattern` qui produit un nom de fichier. Les substitutions disponibles sont `{FileName}`, `{FileNameWithoutExtension}` et `{Extension}` (point compris). La configuration livrée ne déclare qu’une règle. Dans l’environnement du propriétaire, Lightcraft produit `.thumb/DSC08344.JPG.jpg` pour `DSC08344.JPG`. La génération de variantes pour les autres extensions ou versions de Lightcraft reste à vérifier.

Le nom effectivement calculé pour chaque original est validé comme segment de fichier avant la recherche. Chaque fournisseur utilise la sélection déjà connue pour exclure les associations ambiguës entre originaux, notamment quand ils diffèrent uniquement par la casse ou quand un motif supprime leur extension. Une correspondance exacte est prioritaire lorsque son original est unique. Le repli insensible à la casse exige un original et un fichier miniature uniques. Les sous-répertoires sont indexés sans récursion à la première demande visible. Les notifications regroupées invalident à la fois l’index et la révision des pixels mémorisés, même si les attributs du fichier restent identiques. Une tuile provisoire qui reste visible après l’échec du décodage conserve ses pixels jusqu’à sa prochaine demande ou à une actualisation explicite. Le watcher invalide l’index du dossier. Déclencher des rechargements ciblés exigerait un suivi par fichier des tuiles provisoires réalisées pour éviter des relances répétées en cas d’original inaccessible. Une absence ou une indisponibilité temporaire peut être réévaluée. L’identité de la vignette inclut son chemin exact, son empreinte et la révision de l’index. Une vignette inutilisable laisse la place à la définition suivante. Les lectures externes sont bornées à 2 Mio et 4 millions de pixels déclarés, avec un maximum de 4 096 pixels par côté.

Sous Windows, le fournisseur appelle `SHCreateItemFromParsingName` et `IThumbnailCache.GetThumbnail` avec `WTS_INCACHEONLY` sur des workers MTA. Il conserve les dimensions renvoyées et le drapeau `WTS_LOWQUALITY`. Il copie les pixels et gèle la bitmap avant de libérer les objets COM. Le HBITMAP reste la propriété de `ISharedBitmap`. Le test natif sépare une consultation négative d’une série de 32 consultations positives. Pour exécuter la série positive et mesurer ses handles GDI, fournir un fichier déjà mis en cache à l’aide de `IMAGECATALOG_TEST_THUMBNAIL`. Celui-ci peut être local, sur un lecteur monté ou accessible en UNC. La disponibilité du cache Windows sur SMB dépend du système.

Le cache LRU commun de 64 Mio conserve une version par chemin. Les rasters visibles et les buffers de décodage s’ajoutent à ce budget. Les demandes d’une même photo partagent les opérations. Le recyclage ou le changement de dossier annule les abonnements devenus obsolètes et bloque leurs publications. **Actualiser** invalide toutes les miniatures du dossier affiché, y compris les définitives à empreinte identique. Un retour dans un dossier ou un changement de mode peut conserver les miniatures définitives. Les observateurs de fichiers sont libérés hors Dispatcher.

Deux créneaux sont partagés par tous les fournisseurs de sous-répertoires et restent communs lors des invalidations successives de leurs index. Windows dispose de deux créneaux indépendants. Les décodages originaux utilisent deux créneaux locaux réservés et deux créneaux réseau, soit quatre au maximum si les deux types d’accès se chevauchent. Les empreintes utilisent également deux créneaux locaux et deux créneaux réseau. La classification des chemins, dont les lecteurs réseau montés, dispose de deux créneaux partagés et s’exécute hors Dispatcher. Le délai de consultation est de 150 ms par fournisseur rapide, attente de créneau comprise. Le fournisseur suivant est consulté quand le précédent a échoué ou dépassé le délai. Un appel synchrone bloqué occupe son créneau jusqu’à son retour, et son résultat tardif est écarté. L’actualisation manuelle reste disponible si les notifications SMB ne sont pas fiables.

Les répertoires configurés sont réservés en lecture seule. La sélection exclut leurs segments avant de descendre, y compris en récursion ou en ciblant directement un descendant. Les répertoires dont le nom contient seulement une partie d’un segment réservé restent éligibles. Les chemins des XMP, des états et des verrous sont protégés par la même liste. Les aperçus IA restent issus des originaux. Une modification du motif seul laisse la clé de reprise inchangée. Si les exclusions changent le lot, les traitements utilisent la nouvelle sélection et les mécanismes de reprise vérifient les résultats existants et la synthèse.

**Mesure I12.** `dotnet run --project ImageCatalog.Wpf.Tests -c Release -- --thumbnail-benchmark` simule le premier écran de 24 tuiles dans une série de 500 chemins, avec 3 ms par lecture de cache et 35 ms par décodage simulé. Le scénario de blocage mesure également les opérations réellement actives après changement de dossier. Sur le stockage local avec latences simulées, la première vignette est passée de 38,8 à 4,4 ms et les 24 premières de 429,7 à 42,9 ms. Le premier écran définitif est resté autour de 431 ms. Avec un délai de test de 100 ms, le repli a pris environ 101 ms pour un fournisseur bloqué et 200 ms pour deux. Une ou deux opérations bloquées restaient actives après changement de dossier, et un dossier local a pu afficher une miniature malgré deux lectures d’empreinte réseau bloquées. Dans le test K1, un résultat original local simulé est revenu en 0,7 ms alors que deux décodages réseau étaient toujours actifs. Ce chiffre mesure le passage de la demande dans les créneaux, avec un fournisseur local simulé sans coût de décodage. Ces chiffres ne mesurent ni les octets réellement lus par WIC ni le taux de succès du cache Windows ou le débit de SMB. Sur cinq photos recensées dans l’environnement du propriétaire, les tailles moyennes étaient d’environ 12,6 Mio et 15,8 Kio, soit un rapport d’environ 817.

La consigne multiligne est conservée pendant la navigation. Les réglages de l’analyse sont édités dans une boîte de dialogue et enregistrés dans `%LocalAppData%\ImageCatalog\preferences.json` par remplacement d’un fichier temporaire. Le CLI et l’interface partagent les valeurs par défaut et la validation de l’URL, du nommage, des délais et des capacités via `AnalysisDefaults`.

Au lancement, le module Analysis capture le dossier, la liste des fichiers, la consigne et les préférences. Il invoque le même gestionnaire de session que le CLI. La barre de statut indique la reprise et le nombre d’écritures déjà vérifiées, la conservation de l’état après interruption, sa suppression après réussite ou un avertissement lorsque le nettoyage reste incomplet.

La progression structurée attribue une part égale aux étapes analyse (lecture et aperçu compris), synthèse, révision, vérification des empreintes, écriture et vérification finale. La simulation omet l’écriture et la vérification finale. Les phases par image comptent les résultats réutilisés dès validation et les nouveaux résultats après traitement. La synthèse non réutilisée est indéterminée. La valeur globale reste monotone, plafonne à 99 % durant le traitement et passe à 100 % lorsque la dernière étape réussit.

La barre d’outils expose les commandes des modules sans exécuter elle-même d’analyse. La barre de statut distingue le nombre d’images du dossier affiché de la progression du lot capturé au lancement. Le chemin de l’état d’analyse y est sélectionnable. La fermeture attend l’annulation coopérative avant de quitter. Une très petite largeur disponible borne la taille effective d’une tuile pour conserver sa visibilité.

Les notifications visuelles de progression sont limitées à dix rafraîchissements par seconde au sein d’une même phase. Les changements de phase sont transmis immédiatement. La fermeture annule également les demandes d’énumération de l’arborescence. Un appel de système de fichiers déjà bloqué peut rester en cours jusqu’au retour du système.

`ImageCatalog.Wpf.Tests` exécute des vérifications sur les composants portables de l’interface, sans WPF ni Ollama. Les scénarios contrôlent la navigation et ses erreurs, la sélection obsolète, l’arborescence paresseuse, les filtres partagés, l’annulation des demandes de miniatures recyclées, les images corrompues, le cache et le zoom, les préférences, la capture des paramètres, les commandes, l’annulation, la simulation, la reprise, la réanalyse et la progression. Le démarrage de l’interface, le comportement visuel de la virtualisation WPF, le décodage WIC et l’accès à un NAS restent à valider sous Windows.

Les commandes exposent une tâche observable et désactivent la réentrée pendant une exécution, sauf pour la saisie de chemin qui permet de remplacer une navigation en cours. Les erreurs imprévues des opérations d’interface sont tracées et transmises à un service de présentation. Le modèle des paramètres passe par un contrat de dialogue et applique uniquement une copie effectivement enregistrée.

Chaque navigation incrémente une génération avant le scan. L’arborescence la vérifie après ses attentes et avant de sélectionner un nœud. L’actualisation réénumère les enfants directs du dossier sélectionné et de son parent, sans parcourir le reste de l’arborescence. Les nœuds encore présents gardent leur instance et leur état d’expansion.

Les miniatures JPEG et PNG utilisent l’orientation EXIF du premier répertoire TIFF. Les rotations et les miroirs sont appliqués sur la miniature déjà réduite, sans recadrage. Lors d’un changement de largeur ou de zoom, la galerie tente de restaurer la rangée de la première image visible et sa position relative. Un changement de dossier remet le défilement en haut. Une tuile libère ses pixels lorsque son dernier conteneur disparaît et une ancienne sélection ne peut plus redémarrer un décodage. Les 64 Mio bornent les pixels comptabilisés dans le cache LRU. Les miniatures visibles, les buffers de décodage, les ressources natives WPF et les modèles des fichiers s’ajoutent à ce budget.

Lorsque le champ du chemin a le focus, son gestionnaire WPF consomme Entrée avant de demander la validation. Le champ n’appelle que les commandes de navigation. Seules les commandes explicites d’analyse et de réanalyse demandent l’exécution du moteur.

L’autocomplétion sépare le texte saisi, la liste des suggestions, la suggestion sélectionnée et le dossier validé. Elle attend 300 ms, ouvre au plus deux recherches simultanées et affiche au plus 30 résultats. Les recherches périmées sont annulées et leur réponse est ignorée. Les flèches sélectionnent, Tab et le clic complètent, Entrée valide et Échap ou la perte de focus ferme la liste.

L’arborescence organise les lecteurs sous **Ce PC** et les chemins UNC sous **Réseau → serveur → partage → dossier**. Les lecteurs montés restent sous **Ce PC**. Les serveurs connus et les partages visités restent en mémoire pendant la session. Le parseur UNC est indépendant du système hôte. L’arborescence et l’autocomplétion partagent les résultats de `NetShareEnum` (niveau 1, partages disque SMB), sans parcourir le contenu des partages lors de leur découverte. Les appels s’exécutent hors Dispatcher, avec deux appels simultanés au plus et libération de chaque page par `NetApiBufferFree`. Si l’énumération échoue, un chemin UNC autorisé reste utilisable et les partages déjà connus restent proposés.

**Réseau** déclenche une découverte facultative à l’ouverture. Le bouton d’actualisation relance la découverte et conserve les nœuds déjà connus. Le repli du groupe et le bouton **Annuler** invalident immédiatement les résultats en attente. Les fournisseurs publient progressivement et un échec partiel ne bloque pas l’autre fournisseur. Les sources sont conservées et les noms sont dédupliqués sans tenir compte de la casse ni rapprocher des noms différents via DNS.

Le premier fournisseur interroge le dossier virtuel Réseau via `Shell.Application.NameSpace` dans un thread STA dédié et ne conserve que les chemins de type ordinateur. Il délègue à Windows la collecte des résultats affichés par le Shell. Function Discovery a été étudié. L’intégration passe par le Shell pour reprendre les résultats de ses fournisseurs réseau et limiter la durée de vie des objets COM à chaque actualisation, sans abonnement direct permanent à Function Discovery. Le second fournisseur combine les connexions Windows et les conteneurs des fournisseurs WNet avec `WNetOpenEnumW`, `WNetEnumResourceW` et `WNetCloseEnum`. Il ne descend pas dans les ordinateurs. `NetServerEnum` dépend du service historique Computer Browser et n’est pas utilisé. Les partages sont demandés séparément lors de l’ouverture d’un ordinateur.

Un fournisseur exécute au plus une découverte native à la fois, avec une file de 32 éléments. Un appel Windows synchrone déjà engagé peut retarder le redémarrage de ce fournisseur, même après annulation. Aucun balayage d’adresses ou de ports n’est effectué. Les résultats varient selon les services et protocoles disponibles sur Windows, les fournisseurs, les VLAN, les VPN, le pare-feu et les autorisations. L’absence de résultat ne prouve pas qu’un ordinateur est inaccessible. La saisie directe d’un chemin UNC reste disponible.

La navigation, l’autocomplétion, les listes de partages par serveur et la découverte réseau ont des générations distinctes. Une liste de partages retournée tardivement ne remplace pas celle d’une actualisation plus récente. Chaque catégorie d’accès dispose de deux créneaux de scan et de quatre créneaux pour lister les sous-dossiers. L’autocomplétion utilise au plus deux créneaux. Continuer à taper pendant une navigation conserve le texte saisi même si cette navigation publie son dossier.

`ImageCatalog.Wpf.WindowsTests` utilise des fenêtres WPF et un Dispatcher STA. Il vérifie le binding du champ, le focus, le Popup, les touches routées, la sélection dans le vrai `TreeView` et la libération du worker. L’option `--background` affiche les fenêtres sans les activer et exerce les événements routés, la fermeture sur perte de focus simulée et l’ouverture programmée de l’infobulle. Le mode par défaut couvre également le focus réel et les entrées clavier et souris natives au premier plan. L’option `--network` teste les fournisseurs natifs de la machine. Avec `IMAGECATALOG_TEST_UNC_SERVER`, le test interroge aussi les partages du serveur désigné. Les tests de données simulées se lancent séparément avec `ImageCatalog.Wpf.Tests`.

Références Microsoft pour la [découverte Function Discovery](https://learn.microsoft.com/windows/win32/api/functiondiscoveryapi/nn-functiondiscoveryapi-ifunctiondiscovery), [Shell.NameSpace](https://learn.microsoft.com/windows/win32/shell/shell-namespace), [WNetOpenEnum](https://learn.microsoft.com/windows/win32/api/winnetwk/nf-winnetwk-wnetopenenumw), [WNetEnumResource](https://learn.microsoft.com/windows/win32/api/winnetwk/nf-winnetwk-wnetenumresourcew), [WNetCloseEnum](https://learn.microsoft.com/windows/win32/api/winnetwk/nf-winnetwk-wnetcloseenum), [NetShareEnum](https://learn.microsoft.com/windows/win32/api/lmshare/nf-lmshare-netshareenum), [NetApiBufferFree](https://learn.microsoft.com/windows/win32/api/lmapibuf/nf-lmapibuf-netapibufferfree) et [NetServerEnum](https://learn.microsoft.com/windows/win32/api/lmserver/nf-lmserver-netserverenum).

Les sélections physiques et virtuelles passent par la même génération de navigation. Valider un nom de serveur seul développe Réseau, sélectionne l’ordinateur et charge ses partages tout en conservant la dernière galerie valide. Une expansion seule ne change pas cette génération. Tab et le clic relancent l’autocomplétion au niveau suivant. Entrée valide directement. Pendant la saisie d’un nom d’ordinateur, les résultats issus du catalogue en mémoire se mettent à jour sans lancer de recherche réseau supplémentaire. Une liste fermée par Échap ou perte de focus reste fermée.

Les infobulles distinguent l’origine, la présence lors du dernier résultat réussi et l’échec du dernier accès observé. Les ressources déjà connues ou saisies restent utilisables. Une énumération échouée conserve la dernière preuve de présence et une omission ne constitue pas un échec d’accès. Une actualisation invalide la lecture du nœud concerné avant d’en relancer une. Détacher une branche invalide ses descendants. Les appels non interruptibles conservent leurs créneaux jusqu’à leur retour.

Les créneaux locaux et réseau sont séparés pour les scans et les listes de sous-dossiers. Chaque fournisseur de découverte reste limité à un worker, y compris après annulation. L’interface indique l’annulation, l’attente d’un ancien appel, l’indisponibilité ou la découverte partielle. Les autres fournisseurs peuvent publier pendant cette attente.

La virtualisation et le recyclage du TreeView avaient été retirés dans `03bece5` lors de l’ajout de `BringIntoView`, qui ne pouvait agir que sur un conteneur déjà réalisé. La sélection matérialise désormais les ancêtres et le nœud cible par index, avant de le faire défiler, sans déplacer le focus clavier. Le test Windows couvre un dossier situé hors du champ visible.

Les sondes Windows facultatives distinguent une fenêtre d’observation de 15 secondes par API du retour effectif de l’appel. Un processus de test séparé applique une limite externe de 45 secondes et signale un échec si un appel ne retourne pas. La fermeture forcée du processus de test ne confirme pas une libération coopérative. `--network --shell-diagnostics` affiche le type, le nom, le chemin renvoyé par le Shell et l’acceptation ou le rejet de chaque entrée. Le Shell peut exposer des objets qui ne représentent pas un ordinateur UNC et que l’Explorateur affiche néanmoins. Les tests de contrôle Windows incluent des pressions et relâchements complets via `SendInput` dans une fenêtre de test au premier plan.

`--metadata-only` cible le scénario de métadonnées et `--metadata-diagnostics`
affiche les états du popup, du chargement et des liaisons dans les deux modes.
`--metadata-default-popup` requiert le survol natif et son association avec
`--background` est rejetée. Les deux modes vérifient la publication et les
notifications du modèle, l’identité du DataContext et le titre visible lu par
`TextRange`. Le clic natif attend la réalisation, la mesure, l’arrangement,
le HWND et le focus, puis s’exécute dans le même tour du Dispatcher.
Le test de navigation prépare les sous-dossiers avant le chargement de
l’arborescence et contrôle qu’un nœud hors écran est réalisé à sa sélection.
L’arborescence défile par ligne : les estimations en pixels de WPF perdaient la
sélection dans les dossiers très peuplés. La descente vers un nœud reprend à la
racine si la mise en page recycle un parent.
Le test de la vue détaillée attend la réalisation et les métadonnées de la
première ligne avant de vérifier son recyclage après défilement.
Le [protocole de répétition et le décompte portable](VERIFICATION.md#campagne-de-stabilité-des-popups-natifs)
précisent la couverture de chaque mode.

## Consultation des métadonnées

Le lecteur XMP de consultation ouvre les compagnons en lecture seule et limite le XML à 512 K caractères, sans DTD ni résolution externe. Il lit les attributs et éléments RDF, y compris Alt, Bag et Seq, pour une seule ressource. La sélection privilégie une description sans identifiant, puis celle dont l’identifiant correspond au nom de l’image, puis une ressource unique. Pour un texte multilingue, l’ordre est fr-FR, autres variantes françaises, x-default, puis la première valeur disponible dans le document. L’index du dossier résout les conventions stem et append et signale les autres compagnons et les collisions sans fusion des documents.

Les valeurs techniques EXIF sont prioritaires et les XMP complètent les champs absents. Les titres, descriptions et mots-clés privilégient le XMP. Les conflits techniques indiquent la valeur XMP et sa provenance. Les rationnels et les unités usuelles sont comparés numériquement. Les dimensions mesurées à partir des en-têtes et la taille réelle restent distinctes des dimensions déclarées. Les libellés, dates et unités sont formatés en fr-FR. Les textes éditoriaux restent dans leur langue d’origine.

La présence des compagnons est calculée par une énumération asynchrone du dossier, sans lecture des XML. Les contrôles visibles demandent les fiches à un cache indépendant de 4 Mio estimés, indexé par chemin et par empreintes de l’image et du XMP. Deux lectures peuvent être actives simultanément. Les lecteurs d’une même image partagent le résultat mis en cache et les erreurs transitoires ne sont pas mémorisées. L’actualisation, la préférence de nommage et les notifications de fichiers déclenchent un nouvel index. Les réponses annulées ou attribuées à des contrôles recyclés sont écartées.

L’étoile dorée indique la présence d’un compagnon, même ambigu ou illisible. Elle est distincte de la note XMP et ne dépend pas du résultat de l’analyse. L’infobulle présente immédiatement l’identité du fichier et charge ensuite les groupes de métadonnées. Une notification structurée de la phase d’écriture actualise l’index après une écriture réussie, indépendamment de la limitation du taux de progression. Après une analyse réelle réussie, si le dossier traité est toujours affiché et qu’aucune navigation n’est en cours, une actualisation finale relit sa liste de photos et renouvelle l’index XMP et les métadonnées. Une navigation ultérieure garde la priorité. La simulation ne produit aucune notification d’écriture.

Les modes Galerie et Vue détaillée utilisent les mêmes photographies, miniatures et fiches. Le second présente une ligne par photo et une colonne de métadonnées homogène. Les deux modes recyclent leurs conteneurs et un seul est réalisé à la fois. Le changement de mode tente de conserver la première photo visible, sans réénumérer le dossier. Le mode est restauré depuis `gallery-view.txt` dans les préférences locales.

Les erreurs attendues de navigation remontent dans un canal distinct des erreurs d’analyse, avec le chemin et l’opération concernée. L’arborescence colore le nœud directement concerné et expose un libellé accessible et une infobulle. Une erreur de sélection n’efface pas le dossier valide ni sa galerie. L’accès réussi rétablit l’état de sélection et une énumération réussie efface l’erreur d’expansion correspondante. Une annulation ou une réponse périmée ne devient pas un échec d’accès.

Les notifications de fichier sont regroupées et les fiches touchées sont relues à la demande. Sur un volume sans surveillance disponible, **Actualiser** force une nouvelle lecture et les écritures réussies d’ImageCatalog déclenchent directement la mise à jour. La barre de statut conserve séparément la dernière erreur de sélection et la dernière erreur d’énumération, en plus de la zone d’erreur d’analyse. Une énumération réussie efface l’erreur correspondante sans effacer une erreur d’une autre branche.

La vérification portable crée 5 000 JPEG de 32 × 24 pixels et 1 250 compagnons. Elle mesure l’index sans décodage, puis simule un écran de 24 lignes et un deuxième passage sur les mêmes lignes. Le nombre de lectures de fichiers, la concurrence et les allocations managées sont rapportés par `ImageCatalog.Wpf.Tests`. Ce test utilise de vrais fichiers locaux et une visibilité simulée. La réalisation et le recyclage WPF sont couverts séparément par le test Windows de 3 000 éléments.

Les notifications explicites évincent aussi une fiche dont la taille et la date n’ont pas changé. L’éviction et la publication sont synchronisées, de sorte qu’une lecture invalidée ne peut pas repeupler le cache avec son ancien résultat. Une lecture qui observe une modification retente une fois. Si les fichiers continuent de changer, la fiche signale l’instabilité et conserve uniquement les champs dont la source a pu être vérifiée. Le contrôle par taille et date reste une approximation et ne constitue pas une transaction entre la photo et son compagnon.

Les notifications en attente sont isolées par ouverture de dossier et bornées à 1 024 chemins. Au-delà, le prochain passage invalide la sélection entière. Les fiches du lot sont évincées dès le début du passage. Seul un index appliqué acquitte les notifications qu’il a observées. Les changements survenus pendant l’indexation restent en attente. En cas d’échec, une nouvelle notification ou une actualisation explicite peut les traiter, sans réessai continu. Les invalidations pendantes évincent aussi les fiches de l’ancien dossier à son départ. Les callbacks du surveillant retiré sont ignorés.

Un échec de navigation marque le nœud demandé seulement si la génération et le chemin normalisé correspondent à l’intention qui a lancé l’accès. Sinon, le chemin de l’erreur identifie le nœud à afficher.

Les coordonnées et l’altitude GPS sont normalisées avec leurs références dans la source qui les déclare. Une latitude ou longitude EXIF partielle reste partielle. L’interface ne la complète pas avec l’autre axe du XMP. Les valeurs d’un même axe et les altitudes peuvent signaler une divergence entre sources. Les bornes géographiques, les références incohérentes et les rationnels invalides sont vérifiés avant le formatage.

Les titres et descriptions XMP indiquent la langue de la valeur affichée. La valeur `x-default` apparaît sur une ligne séparée lorsqu’elle diffère. L’ordre de lecture reste fr-FR, autres variantes françaises, x-default, puis première valeur disponible. Le writer continue à actualiser x-default sans supprimer les variantes existantes. Afficher x-default en priorité changerait le choix des textes localisés venant d’autres logiciels, même hors réanalyse.

Les avertissements structurels XMP et les XML durablement invalides peuvent utiliser le cache si les deux empreintes restent vérifiables et stables. Les erreurs d’accès transitoires et les lectures instables restent hors cache. Une invalidation explicite rend les fichiers réparés relisibles même sans changement d’empreinte. Le budget de 4 Mio estime les données retenues dans le cache. Il ne couvre pas la mémoire globale du module, les fiches visibles ou les buffers de lecture.

### Diagnostic natif de l’infobulle de métadonnées

Le scénario Windows déclenche l’ouverture par un mouvement de souris
natif et attend le rendu du titre dans le popup visible. Son placement de
test évite le recouvrement du pointeur et sa durée est fixée sur le contrôle
du scénario. Le délai des assertions reste de cinq secondes. Le test
consulte les inlines rendus, les liaisons et le modèle chargé pour distinguer
une fermeture, une annulation de lecture et un défaut de propagation.
Le clic natif sur l’autocomplétion attend la réalisation et la disposition de
la ligne dans une source de présentation native, ainsi que le focus du champ.
Le harnais distingue la génération du conteneur de son aptitude au clic.
Les commandes de reproduction figurent dans [VERIFICATION.md](VERIFICATION.md).

## Détection locale des visages

`ImageCatalog.Faces` assemble Magick.NET et ONNX Runtime 1.23.2 (CPU).
Le projet Core définit `IFaceDetector`, `IFacePreviewExtractor`, les résultats légers et
`FaceDetectionService`, sans dépendance d’inférence. Le CLI et WPF composent les
implémentations. Une session YuNet est réutilisée par traitement. Le service traite au
plus deux photographies à la fois et le runtime utilise un thread par opération.
Un appel natif engagé conserve son créneau jusqu’à son retour, y compris si une
annulation est demandée.

Le modèle YuNet 2023mar est distribué sous licence MIT avec ses poids de 232 589 octets
dans `Models/face_detection_yunet_2023mar.onnx`, à côté des exécutables.
SHA-256 `8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4`.
Le chargement est explicite et vérifie l’empreinte avant d’ouvrir la session.
Le modèle manquant, l’empreinte incorrecte, le modèle incompatible et le runtime natif
indisponible produisent des diagnostics distincts. Les références à l’objet Git LFS
officiel, à la licence et au post-traitement OpenCV figurent dans `Models/SOURCES.md`.

Le décodeur ouvre l’original en lecture seule et force le codec correspondant à son
extension JPEG, PNG, GIF ou BMP. Il contrôle l’en-tête avant le décodage et borne
l’entrée à 96 Mio, 16 000 pixels par côté et 64 millions de pixels. Il contrôle de nouveau le format et les dimensions après lecture.
Pour les JPEG de plus de 1 280 pixels de côté, la détection et le diagnostic
utilisent `jpeg:size` avec des dimensions proportionnelles. Le codec choisit
son facteur de réduction et peut produire un raster plus grand que la cible
indicative. L’empreinte et les dimensions de référence restent celles de
l’original orienté. Aucun réglage global de Magick.NET n’est modifié.
Le moteur lit la première trame et applique une fois l’orientation EXIF. L’image complète est redimensionnée
proportionnellement et placée en haut à gauche d’un tenseur BGR brut NCHW
`1 × 3 × 640 × 640` complété par des zéros. YuNet produit des cartes aux pas
8, 16 et 32. Les têtes sont validées, le seuil de confiance est 0,75 et le filtrage
des chevauchements utilise une IoU de 0,30 dans un ordre stable. Les boîtes sont
tronquées aux bords utiles et normalisées sur l’image complète orientée. L’origine
est en haut à gauche. Les coordonnées sont comprises entre 0 et 1.
Les points facultatifs suivent l’ordre YuNet et le côté anatomique du sujet.
Œil droit, œil gauche, nez, coin droit et coin gauche de la bouche. Une valeur
non finie ou hors image omet le jeu de points de la détection. Le rectangle et
le score sont conservés. L’identité de configuration inclut les poids, les
versions du prétraitement et du post-traitement, les dimensions du tenseur,
la résolution utile, les deux seuils et la limite de candidats. Le score exprime
la confiance dans la détection. Le portrait PNG est extrait à la
demande sans marge ajoutée, en préservant ses proportions, jusqu’à 256 pixels sur
le côté long. L’extracteur vérifie les dimensions de référence et conserve au moins un pixel par côté. Le service vérifie la taille et la date UTC avant et après le travail.
Une modification qui préserve les deux attributs peut échapper à la vérification.

`--faces-only` utilise les filtres et la récursion habituels, y compris l’exclusion
des caches de miniatures. Il retourne un bilan et les résultats par photo en JSON
sur stdout. Une photo en échec est distincte d’une photo sans visage et les autres
photos restent traitées. Le code de sortie est 1 si une photo échoue et 130 après
Ctrl+C. `--detect-faces`, `--dry-run` et `--force` sont incompatibles avec
`--faces-only`. Le mode autonome fonctionne sans Ollama et sans ouverture de
session sémantique. Dans WPF, **Détecter les visages** utilise la sélection capturée,
affiche un bilan et réutilise la commande d’annulation.

L’option CLI `--detect-faces` et le réglage WPF **Détecter les visages avant
l’analyse** ajoutent une barrière avant la phase sémantique, y compris en simulation.
Un échec de détection arrête le pipeline avant Ollama et avant les XMP. Après
la détection, les empreintes des originaux sont vérifiées globalement, puis lors
de leur prise en charge par le pipeline. Les résultats sont publiés après la vérification globale et un contrôle d’annulation. Une analyse désactivée conserve le chemin
historique de traitement. La clé de configuration sémantique est inchangée.

### Persistance des régions anonymes dans les XMP

Le lecteur vérifie l’empreinte taille/date UTC et l’identité complète du détecteur
avant de réutiliser un succès, y compris si aucun visage n’a été trouvé. Le modèle
ONNX reste paresseux. Un cache absent ou périmé déclenche une inférence. Un cache
illisible est diagnostiqué, et un document illisible ou un schéma privé inconnu est
préservé lors d’une tentative d’écriture.

La propriété RDF `Detection` dans
`https://warny.github.io/ImageCatalog/ns/faces/1.0/` contient un littéral XML
versionné. Elle conserve dimensions et orientation, empreinte, identifiants,
rectangles, scores et points éventuels, sans chemin absolu ni raster. Une
occurrence reçoit un identifiant opaque à chaque nouvelle inférence, même
lorsque sa géométrie coïncide avec une ancienne détection. La lecture restaure
les identifiants existants, y compris ceux produits par les premières versions
du cache. Les occurrences constituent la collection de référence du contrat.
`Faces` est une projection en lecture seule. La reconstruction ou le
réordonnancement conserve les identifiants portés par les occurrences. Le
contrat rejette les identifiants invalides ou dupliqués avant la sauvegarde.
Déplacer l’original avec son XMP conserve ces identifiants si la taille et la
date UTC de l’original sont préservées.

La sauvegarde d’un résultat restauré ne fait aucune opération de persistance,
même avec l’option d’écriture active. Une région déplacée ou supprimée, un
compagnon effacé, un cache remplacé ou un candidat concurrent ne sont donc pas
réécrits à partir d’un ancien résultat. Pour renouveler les détections, lancer
une nouvelle inférence. Les contrôles de publication du writer s’appliquent
aux résultats de cette nouvelle inférence.

Les contrats Core séparent le résultat de détection, l’occurrence, la photographie,
la personne et l’association confirmée manuellement. Deux personnes peuvent avoir
le même nom. Une association peut viser une photographie entière ou une occurrence.
Le transfert explicite d’une liste d’associations entre identifiants de personnes
permet la fusion, la scission et leur inversion. Aucune correspondance nominative
n’est déduite d’un rectangle ni transférée à une nouvelle occurrence.

Les régions MWG Face utilisent un centre normalisé dans l’image stockée avant
orientation EXIF. Le lecteur vérifie la cohérence de cette projection avec les
occurrences privées. Le writer produit des structures `rdf:parseType="Resource"`
et une `rdf:Bag` de régions. La lecture accepte les scalaires en attribut ou
élément et la structure développée avec une seule `rdf:Description`. Les
préfixes XML et l’ordre des champs d’une zone sont libres. Les structures
mixtes ambiguës, les listes concurrentes et les dimensions incompatibles sont
refusées. Seuls les éléments anonymes générés par ImageCatalog qui portent
une ancienne identité et dont la géométrie n’a pas été modifiée sont
remplaçables. Un nom, une extension tierce ou une annotation ajoutée à la zone
protège la région. Les champs IPTC `ImageRegion` sont conservés sans import
dans les occurrences ImageCatalog. Le document est limité à 512 K caractères
et le cache à 512 occurrences.

L’interopérabilité MWG a été vérifiée contre la [structure publiée par
ExifTool](https://github.com/exiftool/exiftool/blob/master/lib/Image/ExifTool/MWG.pm)
et par un aller-retour avec ExifTool 13.65. Un XMP produit par ExifTool avec une
région nommée accepte une nouvelle région anonyme, puis ExifTool relit les deux.
Le test automatisé couvre aussi les attributs compacts, les régions de
types différents et la préservation des champs IPTC. Les URL de la
spécification MWG et de la spécification IPTC ont renvoyé HTTP 403 depuis
l’environnement de validation.

L’écriture est explicite avec `--save-face-cache` ou **Enregistrer les régions
de visage dans les XMP**. Le mode autonome reste en lecture seule par défaut.
`--force-face-detection` force l’inférence indépendamment de `--force`. Le CLI
refuse `--save-face-cache` avec `--dry-run` et WPF suspend la sauvegarde en
simulation. En analyse complète, les résultats validés sont publiés puis le cache
demandé est écrit avant Ollama. Un échec de sauvegarde arrête l’analyse avant
Ollama. Les XMP déjà publiés peuvent servir à la reprise. La barrière d’écriture
des propriétés sémantiques reste en vigueur. Aucune donnée faciale n’est ajoutée
au checkpoint JSON.

Le contexte de résolution vit pendant un traitement. Il indexe une fois par
dossier les compagnons et les revendications de nom, y compris celles des
originaux hors sélection. Un compagnon modifié par le traitement met à jour
son entrée de lecture. Avant une écriture et avant sa publication, le writer
réexamine le sous-ensemble des noms portant le même stem, le candidat append et
les originaux concurrents. Ce contrôle est particulièrement utile lorsqu’un XMP
ou un original apparaît après le premier index. Les caractères de recherche
littéraux `*` et `?` dans un nom peuvent entraîner un parcours de secours.
La résolution initiale n’émet qu’une énumération complète par dossier sans
indice global. Une recherche de noms ciblée reste une opération de répertoire.
Le système de fichiers peut lui-même parcourir une liste plus large pour
évaluer le filtre. Les contrôles de fraîcheur et de sécurité restent locaux
au chemin en cours.

Le lecteur accepte un compagnon unique selon la résolution stem/append. Pour
écrire, il faut que le compagnon éventuel corresponde au nom configuré. Le
writer refuse les collisions de noms avec les originaux du dossier, même exclus
de la sélection, les compagnons ambigus et les liens. Un nouveau XMP de régions
inclut les données EXIF disponibles. Les deux écritures partagent un verrou de
chemin en mémoire du processus, la comparaison des octets, le remplacement
atomique et la sauvegarde de la révision précédente. Entre processus ou machines,
la comparaison réduit le risque de concurrence sans garantir un verrou partagé.
Le checkpoint sémantique continue à contrôler le SHA-256 du compagnon.

Les tests vérifient les huit orientations, la cohérence des régions, les caches
vides et périmés, l’absence d’initialisation ONNX sur un résultat réutilisé,
les fichiers illisibles, les collisions et la fusion avec les métadonnées
sémantiques. Le test WPF portable couvre la restauration dans une nouvelle
session et l’actualisation après une modification du compagnon.

La provenance distingue les inférences locales des résultats relus dans
un XMP. Une modification ou suppression du compagnon invalide les résultats
issus du disque, même si sa taille et sa date n’ont pas changé lorsque le
watcher signale l’événement. Les inférences récentes restent affichables après
une modification sémantique ou un échec d’enregistrement. En mode autonome,
WPF compte séparément les échecs de détection et d’écriture. Chaque vraie
publication XMP prévient le module de métadonnées via `CompanionWritten`,
même si Ollama échoue ensuite. Les sauvegardes inchangées et la simulation
n’émettent aucune notification. Ce signal n’exige ni inférence ni redécodage.

Pour extraire plusieurs portraits d’une photo, l’extracteur groupé ouvre et
décode l’original une fois, dans son orientation visuelle. Il clone chaque
zone sans modifier le raster partagé, encode des PNG d’au plus 256 pixels sur
le côté long et associe chaque PNG à l’identifiant de son occurrence. Un appel
accepte au plus 64 portraits issus de la même version de détection. Les
doublons et les occurrences étrangères sont rejetés avant l’ouverture de
l’original. Il
contrôle les dimensions, l’empreinte et l’annulation, et libère l’original
avant de revenir à l’appelant. Le mode individuel reste disponible.

Le benchmark exécute une inférence réelle et rapporte les temps par étape, un pic
managé échantillonné et le pic du jeu de travail du processus. Exemple depuis le dépôt.

```powershell
dotnet run --project ImageCatalog.Tests -c Release -- --face-benchmark "D:\Photos" 640 2
```

Le test moteur utilise un portrait NASA du domaine public, une composition dérivée
et des images synthétiques pour la géométrie, les orientations et les cas d’erreur.
Les séries de débit locales de 100 et 500 fichiers répètent le même JPEG NASA de
320 × 320. Elles renseignent sur le débit CPU, sans mesurer la précision, ni le
coût sur de grands originaux ou sur SMB.

| JPEG répétés | Contenu utile | Travailleurs | Durée | Photos/s | Médiane/photo | P95/photo |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 100 | 320 px | 1 | 1,88 s | 53,2 | 15,7 ms | 27,0 ms |
| 100 | 640 px | 1 | 4,42 s | 22,6 | 34,9 ms | 83,0 ms |
| 100 | 640 px | 2 | 3,33 s | 30,0 | 63,8 ms | 116,6 ms |
| 500 | 640 px | 2 | 10,55 s | 47,4 | 34,7 ms | 76,1 ms |

Sur le lot de 500, l’ouverture du modèle a pris 48,5 ms et une extraction de
portrait 9,6 ms. Les temps cumulés des deux travailleurs sont de 47 ms pour
l’ouverture des fichiers, 2,45 s pour le décodage, 18 ms pour l’orientation,
11,70 s pour la préparation, 6,42 s pour l’inférence et 384 ms pour le
post-traitement. Le pic managé échantillonné était de 56,6 Mio et le pic du jeu
de travail de 199 Mio. Les 500 copies ont chacune produit une détection.


### Stabilisation sur les originaux haute résolution

`--faces-only --face-diagnostics <répertoire>` exporte un SVG par photo lue,
nommé selon sa position dans le lot. Il contient une copie orientée de 1 024 pixels
au plus sur son côté long et les rectangles détectés. Un fichier existant est
conservé et une collision arrête l’export. Les SVG sont hors des formats
catalogués, même si le répertoire est inclus dans une recherche récursive.

Le modèle 2023mar conserve son entrée fixe de 640 × 640. La commande suivante
construit une composition JPEG de 6 000 × 4 000 pixels contenant cinq tailles
et positions, puis compare le champ utile sous le même tenseur. Les nombres
de détections observés sont 0, 1, 1 et 2 pour 128, 320, 480 et 640 pixels utiles.

```powershell
dotnet run --project ImageCatalog.Tests -c Release -- --face-resolution-study "D:\Diagnostic"
```

La commande teste aussi une composition limitée aux trois plus petits visages.
Sur ce cas, le passage global à 640 pixels n’a retourné aucun visage en 106 ms.
Un prototype expérimental a alors traité six tuiles chevauchantes de 2 400 pixels
et retrouvé un visage, pour 1,46 s supplémentaires. Ce coût inclut le décodage
pleine résolution, les découpes et les JPEG temporaires du banc d’essai.
La politique évaluée arrête le traitement dès que le passage global détecte un
visage. Elle accepte de laisser de très petits visages non détectés dans ce cas.
Le moteur livré conserve le passage global. Un seuil de déclenchement et le coût
d’un accès régional doivent être établis sur une collection plus diverse avant
d’activer ce rattrapage. Un éventuel rattrapage peut s’arrêter faute d’indice faible
à examiner ou à l’épuisement d’un budget prédéfini. Une grande photo sans
indice détecté ne prouve pas l’absence de visage. Cette décision doit être
calibrée sur des photos annotées.

Mesures Linux locales sur deux copies d’un dégradé JPEG par taille, à 640 pixels
utiles. Chaque mesure utilise un processus neuf. Le pic managé est échantillonné
et le pic du jeu de travail inclut toutes les allocations du processus.

| Source | Raster décodé | Pic managé 1 / 2 travailleurs | Pic du processus 1 / 2 travailleurs |
| --- | --- | --- | --- |
| 12 Mpx | 1 500 × 1 125 | 0,7 / 12,4 Mio | 106,4 / 107,1 Mio |
| 24 Mpx | 1 500 × 1 000 | 0,8 / 12,2 Mio | 110,9 / 106,7 Mio |
| 48 Mpx | 1 000 × 750 | 0,8 / 12,4 Mio | 109,0 / 105,6 Mio |
| 64 Mpx | 1 000 × 1 000 | 0,8 / 13,0 Mio | 111,1 / 109,6 Mio |

À quatre octets par pixel, les rasters réduits ci-dessus représentent environ
2,9 à 6,4 Mio chacun. C’est une estimation du raster brut, distincte de la mémoire
native totale. Ces mesures n’établissent pas de plafond absolu et n’estiment
pas le coût du décodage plein format pour les autres codecs ou l’extraction.
Pour reproduire, générer deux dégradés JPEG par taille (4 000 × 3 000,
6 000 × 4 000, 8 000 × 6 000 et 8 000 × 8 000) et lancer
`--face-benchmark <dossier> 640 1` puis `--face-benchmark <dossier> 640 2` pour chaque taille.

Le benchmark de 500 répétitions du portrait NASA a été rejoué en 10,43 s,
soit 47,9 photos/s, avec deux travailleurs et 640 pixels utiles.

### Mesures locales du cache XMP et des portraits

Les mesures Linux utilisent des fichiers JPEG de 4 000 × 3 000 pixels contenant
deux occurrences, composés à partir du portrait NASA utilisé par les tests.
Chaque lot se trouve dans un dossier local et répète le même JPEG de 1 027 244
octets. Le traitement utilise deux travailleurs pour la détection. Le test
partiel retire un compagnon sur deux avant de recommencer. Les deux modes de
portrait traitent les mêmes occurrences séquentiellement photo par photo.
Les résultats ne mesurent ni SMB ni la précision sur une photothèque variée.

```powershell
dotnet run --project ImageCatalog.Tests -c Release -- --face-cache-benchmark 100
dotnet run --project ImageCatalog.Tests -c Release -- --face-cache-benchmark 500
```

| Lot | Opération | Temps (s) | Parcours complets + ciblés | XMP lus / écrits | Inférences / chargements ONNX | Ouvertures / décodages | Sortie (octets) | Mémoire résidente / pic (Mio) |
| ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 100 | Détection seule | 6,233 | 1 + 0 | 0 / 0 | 100 / 1 | 100 / 100 | 0 | 168 / 203 |
| 100 | Détection et XMP | 6,231 | 1 + 200 | 0 / 100 | 100 / 1 | 300 / 100 | 356 200 | 229 / 249 |
| 100 | Cache intégral | 0,027 | 1 + 0 | 100 / 0 | 0 / 0 | 0 / 0 | 0 | 214 / 249 |
| 100 | Cache à 50 % | 3,091 | 1 + 0 | 50 / 0 | 50 / 1 | 50 / 50 | 0 | 255 / 282 |
| 100 | Portraits individuels | 27,457 | 0 + 0 | 0 / 0 | 0 / 0 | 200 / 200 | 11 434 200 | 242 / 282 |
| 100 | Portraits groupés | 18,590 | 0 + 0 | 0 / 0 | 0 / 0 | 100 / 100 | 11 434 200 | 243 / 282 |
| 500 | Détection seule | 29,877 | 1 + 0 | 0 / 0 | 500 / 1 | 500 / 500 | 0 | 230 / 233 |
| 500 | Détection et XMP | 53,254 | 1 + 1000 | 0 / 500 | 500 / 1 | 1500 / 500 | 1 781 000 | 287 / 304 |
| 500 | Cache intégral | 0,082 | 1 + 0 | 500 / 0 | 0 / 0 | 0 / 0 | 0 | 272 / 304 |
| 500 | Cache à 50 % | 15,231 | 1 + 0 | 250 / 0 | 250 / 1 | 250 / 250 | 0 | 308 / 345 |
| 500 | Portraits individuels | 178,381 | 0 + 0 | 0 / 0 | 0 / 0 | 1000 / 1000 | 57 171 000 | 302 / 345 |
| 500 | Portraits groupés | 93,474 | 0 + 0 | 0 / 0 | 0 / 0 | 500 / 500 | 57 171 000 | 302 / 345 |

Les ouvertures comprennent celles des décodeurs et, lors de la création d’un
XMP, deux ouvertures de métadonnées par original pour l’orientation et les
EXIF. Les lectures XMP de la table comptent les compagnons consultés pour
réutiliser une détection. Les relectures des temporaires créés pour validation
et hachage ne figurent pas dans ce compteur. Les volumes de sortie sont les
octets XMP publiés ou PNG encodés. Les volumes d’entrée sont des tailles de
fichier, sans mesure des octets lus sur le support. Les pics mémoire sont
cumulés dans le processus du lot et incluent les étapes précédentes.

La seconde exécution avec sauvegarde activée a été mesurée séparément. Elle
correspond à un second `--faces-only --save-face-cache` sur des compagnons
complets. Le compteur de sauvegardes est vérifié après le chronométrage.

| Lot | Temps | Parcours complets / ciblés | Lectures XMP | Écritures / sauvegardes | Inférences / chargements ONNX | Ouvertures / décodages |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 100 | 26 ms | 1 / 0 | 100 | 0 / 0 | 0 / 0 | 0 / 0 |
| 500 | 63 ms | 1 / 0 | 500 | 0 / 0 | 0 / 0 | 0 / 0 |

Pour reproduire uniquement cette comparaison, ajouter
`--reuse-with-save-only` après la taille du lot. Ces mesures ont été réalisées
sur des fichiers locaux Linux.

### Régions de visage dans WPF

**Afficher les visages détectés** mémorise `ShowFaceRegions` dans les
préférences, avec la valeur vraie par défaut. La galerie et la vue détaillée
utilisent la même tuile. Elle dessine une bordure orange sur la miniature
finale de l’original, si l’empreinte et le rapport des dimensions orientées
concordent. Les aperçus externes ne portent aucune surcouche.

Une détection autonome WPF capture le catalogue sélectionné pour le traitement
et réutilise l’indexeur, qui sauvegarde les détections, leurs occurrences
et les portraits absents. Elle signale les erreurs par photographie et
n’ouvre ni session Ollama ni checkpoint sémantique. Les écritures XMP restent
conditionnées à `SaveFaceCache`. En simulation, les résultats compatibles sont
consultés et l’inférence indépendante reste disponible. SQLite et les XMP
restent en lecture seule pendant cette simulation.

Les tuiles réalisées consultent le cache mémoire, puis le catalogue connecté
et enfin le XMP compatible, y compris si aucun compagnon n’était annoncé
par la fiche de métadonnées. Une détection réussie sans visage est valide.
La consultation de la géométrie s’effectue hors Dispatcher
avec au plus deux lecteurs. Elle réutilise le catalogue validé, sans
`quick_check` par vignette, ni accès aux portraits, ni nouveau décodage,
ni chargement du modèle d’inférence. Une connexion tardive relance la
consultation des tuiles déjà réalisées.

Le cache LRU, estimé à 4 Mio, distingue l’inférence, la restauration SQLite
indépendante, la restauration SQLite liée à un XMP et la restauration XMP.
La connexion et sa génération accompagnent les résultats réconciliés.
Les publications et déplacements invalident les chemins concernés.
Une reconnexion, une actualisation manuelle ou un recyclage écarte les
réponses obsolètes. Les notifications XMP invalident les entrées dépendantes
et préservent les inférences et les géométries SQLite indépendantes.
La vérification taille/date de l’original peut manquer une modification
hors surveillance qui conserve ces deux attributs.

Le benchmark portable `dotnet run --project ImageCatalog.Wpf.Tests -c Release
-- --face-restore-benchmark` réalise 24 tuiles avec un chargeur de vignettes
simulé et des catalogues SQLite locaux réels. Sur des dossiers de 100 et
500 photos, les régions du premier écran ont été restituées en environ
46 et 31 ms, pour 24 connexions par écran. Le chemin mesuré représente
192 instructions SQL explicites, hors gestion des transactions. Le cache a retenu environ 15 Kio.
Les compteurs XMP, inférence et écriture étaient à zéro. Les miniatures
étaient publiées avant les régions. Ce test isole la consultation de
la géométrie, avec des miniatures simulées. Les mesures d’affichage WPF
et du stockage SMB réel restent à effectuer.

## Catalogue photographique SQLite

`ImageCatalog.Index` est portable et assemble SQL explicite, gestion du catalogue,
indexation XMP et recherche. Il utilise Microsoft.Data.Sqlite 10.0.15 avec la
bibliothèque SQLite native distribuée par NuGet. Core expose les contrats sans
référence SQLite ni Windows. Le [diagramme et les invariants](docs/catalogue-sqlite.md)
accompagnent le [script SQL versionné](ImageCatalog.Index/Migrations/001.sql).

### Cycle de vie et emplacement

La création explicite réserve un nouveau fichier et installe le schéma initial
dans une transaction. La base contient une seule ligne `CatalogInfo` avec
`CatalogId` permanent. `application_id` identifie ImageCatalog et `user_version` correspond à la
version enregistrée dans `CatalogInfo`. Le schéma courant est la version 12.
La [migration 002](ImageCatalog.Index/Migrations/002.sql) ajoute la révision
relationnelle, l’état technique et la dépendance au compagnon. La
[migration 003](ImageCatalog.Index/Migrations/003.sql) ajoute l’empreinte du
compagnon liée au résultat courant et les clés des détections remplacées.
La [migration 004](ImageCatalog.Index/Migrations/004.sql) rattache les
confirmations sans occurrence à une version de contenu et réactualise le champ
des personnes dans FTS5. La [migration 005](ImageCatalog.Index/Migrations/005.sql)
emploie `UUID_BLOB` pour les identifiants binaires. Elle conserve les UUID
historiques et convertit les anciennes clés entières de racine, détection et
mot-clé en UUIDv7 reproductibles à partir de l’identifiant du catalogue, de sa
date de création, de l’entité et de l’ancienne clé. Elle préserve le
`PhotographRowId` et le compteur AUTOINCREMENT, FTS5, les identifiants XMP et
les relations. Le contrôle `foreign_key_check` est exécuté avant et après
la reconstruction, avant validation de la transaction.
La migration 006 ajoute le préfixe permanent de 24 bits. Les nouveaux UUIDv7 du
catalogue portent ce préfixe aux bits 66 à 89. Il est aléatoire à la création.
Pour les catalogues historiques, il provient du SHA-256 du domaine ASCII
`ImageCatalog/catalog-prefix/v1` suivi d’un octet nul et de l’UUID du catalogue
en ordre réseau. Les anciens UUID, les versions d’inférence et les identifiants
XMP sont conservés. Une collision de préfixe est possible et ne prouve aucune
égalité entre catalogues. Avant de modifier le schéma, SQLite sauvegarde la
version historique (WAL compris). La transaction de migration détient déjà
le verrou d’écriture et la sauvegarde est validée sans migration.
La mise à niveau est transactionnelle et conserve les identifiants, les lignes
et les BLOB du brouillon v1. Une simulation
requiert une base déjà migrée. L’ouverture refuse un fichier absent, étranger,
corrompu ou d’une version inconnue. La validation contrôle les tables, les colonnes déclarées, FTS5 et la
concordance des versions avant toute migration, puis vérifie la structure cible
et l’intégrité dans la transaction avant de la valider. Les contrôles incluent
`quick_check` et les clés étrangères.

L’extension officielle est `.imc` et le contenu est SQLite v12. WPF
complète l’extension dans le dialogue de création. Le CLI la complète pour
une nouvelle destination de création, de sauvegarde ou de restauration.
L’ouverture accepte aussi `.sqlite`, `.sqlite3` et `.db`, sans tenir compte
de la casse ni renommer les fichiers. Le dialogue d’ouverture propose un
filtre dédié aux anciennes extensions. La validation du contenu reste
obligatoire et SQLite conserve ses conventions, dont `photos.imc-wal`
et `photos.imc-shm`.

WPF mémorise le catalogue validé dans `HKCU\Software\ImageCatalog`, valeur
`CatalogPath` de type `REG_SZ`. Le menu **Catalogue** distingue l’absence
de configuration, la validation en cours, la connexion et l’indisponibilité.
Le chemin du registre est vérifié hors du Dispatcher avant d’être utilisé.
Une validation réussie au démarrage ou après une sélection explicite active
l’utilisation du catalogue en analyse, la détection des visages en analyse
et leur indexation autonome. Ces trois choix restent modifiables. Chaque
traitement capture les options effectives au démarrage. Changer de dossier
ou lancer une analyse reprend les choix de la session.

Annuler ou refuser une nouvelle sélection conserve le catalogue actif et
ses options. Un catalogue indisponible est signalé et retiré des analyses
suivantes. La détection indépendante reste disponible. La connexion seule
ne lance aucun traitement et ne change ni la sauvegarde du cache de visages,
ni l’inférence forcée, ni le mode simulation.

Le CLI utilise uniquement le chemin explicite `--catalog`. Les analyses
historiques restent disponibles sans catalogue. La base active se place sur
disque local, avec WAL et `synchronous=FULL`. Les chemins UNC et lecteurs
mappés détectables sont refusés pour la base Windows. Les originaux peuvent
résider sur le NAS. Sous Linux, la détection d’un montage distant n’est pas
automatique. Chaque opération ouvre sa propre connexion sans pool, avec
clés étrangères et une attente SQLite de trois secondes par commande.
Les transactions couvrent l’écriture locale des relations et du texte dérivé.
Les lectures de fichiers, l’inférence, l’extraction et les appels Ollama
se terminent hors transaction.

`--backup-catalog` utilise l’API de sauvegarde en ligne. `--restore-catalog`
valide la source et crée une nouvelle destination, réactive WAL et conserve
`CatalogId`, portraits, associations et FTS. Les destinations existantes sont
refusées. La sauvegarde en ligne peut bloquer les écritures concurrentes pendant la copie.
Les connexions sont libérées en fin d’opération. Arrêter les traitements
avant de déplacer le fichier actif.

### Types et organisation des tables

`UUID_BLOB` désigne un type déclaré à affinité BLOB dans SQLite. Les UUID
occupent 16 octets en ordre réseau et transitent comme tableaux d’octets.
Les tables contenant ce type personnalisé quittent le mode STRICT. Des
`CHECK` vérifient le type effectivement stocké après conversion d’affinité,
ainsi que les longueurs et les contraintes métier. Les empreintes et les
portraits conservent le type BLOB. Les UUIDv7 favorisent la localité des
insertions. Les dates métier restent la source de l’ordre chronologique.

Les tables `Detection`, `Person`, `PhotographKeyword` et
`ReplacedDetection` utilisent `WITHOUT ROWID`. Les autres conservent une
organisation classique, y compris les portraits pour permettre l’accès
incrémental aux BLOB et les photographies pour FTS5 et la pagination.
Les [plans, index et mesures comparatives](docs/catalogue-sqlite.md#mesures-de-structure)
détaillent les compromis.

### Indexation, déplacements et disponibilité

L’indexeur groupe les noms et revendications de compagnons par dossier, y
compris les originaux hors sélection. Un original sans XMP reste indexable.
Le lecteur restitue la liste de mots-clés dans l’ordre RDF et conserve les
retours à la ligne internes. Chaque lien garde la graphie d’origine. La
déduplication des mots-clés utilise la casse invariante sans retirer accents ou
ponctuation. Les variantes françaises prioritaires et les valeurs `x-default`
restent distinctes. Les titres n’ont pas de plafond métier.

Le couple taille/date UTC permet d’éviter toute relecture XMP et écriture SQL
sur un dossier inchangé. Le SHA-256 du compagnon est calculé lors de sa lecture.
Une réindexation avec `--refresh-index` contrôle les modifications qui
conservent la taille et la date. Un XMP ambigu, illisible, inaccessible ou modifié
en cours de lecture conserve les dernières valeurs valides et produit un
diagnostic. Une absence établie sur un dossier énumérable retire les anciennes
métadonnées. Le retrait d’un original pendant un parcours ne supprime aucune
ligne. La sonde explicite distingue chemin absent et dossier indisponible.

La racine permanente est distincte du dossier indexé et de sa récursion.
L’indexeur réutilise le propriétaire existant du chemin complet. Pour un nouveau
fichier, la racine enregistrée la plus profonde qui contient le fichier par
composants l’emporte. Quand un enfant a été indexé avant son parent, les entrées
de l’enfant conservent leurs identifiants et leurs relations. La résolution
respecte la casse native et ne fusionne ni des alias UNC et lecteurs mappés ni
des racines d’équivalence physique inconnue. Les doublons préexistants éventuels
restent distincts et la racine la plus profonde est retenue à la consultation
du fichier. Le CLI accepte `--storage-root`. Le menu WPF permet un choix pour
les traitements de la session.

Un déplacement explicite préserve les identifiants et relations. Une copie
indexée séparément possède ses propres identifiants. SHA-256 des originaux est
disponible sur demande. La publication compare sous transaction la révision
relationnelle et le rattachement de la photo, y compris pour les observations
de disponibilité et de détection. Un résultat concurrent devenu ancien est
abandonné. Aucune transaction ne couvre une lecture NAS, une inférence ou
une extraction. Le dernier accès réussi est enregistré une fois par racine
après un traitement ayant traité des originaux accessibles. Il représente
l’instant d’enregistrement de cette observation. Une annulation ou un
parcours exclusivement en erreur peut laisser la dernière date enregistrée.

Pour JPEG, PNG, GIF et BMP, les dimensions de la première image sont obtenues
sans décodage complet. Le catalogue stocke les dimensions après orientation,
avec orientation et date EXIF facultatives et sans fuseau ajouté. Une nouvelle
lecture réussie remplace les anciennes valeurs absentes par NULL. Une lecture
technique échouée peut laisser les anciennes valeurs avec `TechnicalState=2`.
L’état 0 indique une lecture non encore publiée et l’état 1 une lecture réussie.
Les instantanés des compagnons sont renouvelés à chaque appel d’indexation.
Une publication XMP invalide aussi l’instantané du dossier concerné.

### Détections, portraits et personnes

L’indexeur lit au plus un instantané borné du compagnon par observation,
puis calcule son SHA-256 et interprète les métadonnées et les régions à partir
des mêmes octets. Lorsqu’un résultat courant a déjà été validé pour cette
empreinte, les attributs du compagnon, la version de l’original et l’identité
du détecteur suffisent pour le restituer sans rouvrir le XMP. La publication
revérifie les attributs et compare l’identité, le chemin, la révision et
l’empreinte indexée. `--refresh-index` contrôle également les modifications
externes qui préservent la taille et la date du XMP. Un logiciel externe peut
intervenir entre la dernière vérification des attributs et la transaction
locale. Un accès NAS ou SMB requiert une validation sur le stockage cible.

Un déplacement explicite conserve la détection indépendante et ses identifiants
lorsque le SHA-256 prouve la continuité de l’original. Si la destination est
indisponible, la continuité reste à vérifier lors de l’indexation dès son retour.
Le compagnon est résolu à nouveau à destination.

Seule l’inférence indépendante courante est réutilisable en l’absence de cache
XMP compatible. Une version remplacée ou invalidée reste historique, avec ses
associations. La disparition d’un résultat XMP qui avait remplacé une inférence
ne réactive pas cette inférence. Si l’inférence courante est ensuite copiée sans
changement dans son compagnon, sa provenance d’origine et son indépendance
restent intactes. L’import explicite d’un XMP valide peut republier sa version
précise, y compris si elle est connue. Les clés des versions remplacées
restent mémorisées après nettoyage et empêchent la réactivation automatique
d’un cache périmé. Un compagnon portant une version réellement nouvelle peut
être importé automatiquement. La version SQL comprend l’original,
le détecteur, les dimensions, l’identité d’inférence et les occurrences
triées. Les résultats vides sont des réussites. L’indexation autonome et les
objets restaurés ne déclenchent aucune écriture XMP.

`--estimate-detection-cleanup` et `--prune-detections` évaluent puis suppriment
explicitement l’historique sans associations, représentations ou annotation
d’ignorance. Les détections courantes et leurs résultats indépendants restent
éligibles et protégés. Le volume annoncé correspond aux octets PNG de sortie
technique. Les pages libérées restent réutilisables par SQLite et le nettoyage
ne lance pas de VACUUM.

Les contrats de consultation paginent les personnes, leurs noms, les
photographies distinctes et les occurrences courantes ou historiques,
avec filtres d’anonymat et d’ignorance. Ils exposent les racines, le chemin
absolu enregistré, les dimensions orientées, le rectangle normalisé, le score
et la disponibilité du portrait. Ils utilisent des GUID relationnels
distincts des identifiants XMP. Seule la consultation explicite du portrait lit
le BLOB.

Les portraits sont stockés en PNG, au plus 256 pixels par côté, dans une
table séparée. Seuls les portraits manquants ou d’une ancienne version
d’extracteur sont préparés, par lots de 64 occurrences d’une photographie.
Les occurrences sont validées avant extraction et restent disponibles si
celle-ci échoue. La consultation pagine les identifiants, puis charge
uniquement le PNG demandé. Les BLOB restent consultables hors connexion. Un portrait absent est distingué
d’une extraction qui attend un original indisponible.

Les personnes peuvent rester sans nom. Le remplacement du nom principal
conserve le précédent. Les noms sont normalisés en Unicode NFC, avec espaces
uniformisés et casse invariante. Les homonymes restent distincts. L’identifiant
explicite ou les noms actuels et anciens permettent de proposer des
correspondances sans les confirmer. Une association confirmée peut porter
sur toute la photographie ou sur l’une de ses occurrences. Une confirmation
portant sur la photo entière enregistre la version du contenu indexé. Cette
version évolue lors d’un remplacement observé de l’original ou d’un changement
d’emplacement sans preuve de continuité. Elle est indépendante de la révision
relationnelle, des détections et du XMP. Une nouvelle détection ou un changement
éditorial du compagnon préserve ces confirmations.

Un déplacement dont les octets sont confirmés conserve la version du contenu.
Si une empreinte de référence est disponible et que la destination doit encore
être vérifiée, la réindexation suspend puis rétablit l’applicabilité si le
SHA-256 correspond. Lors d’un changement de chemin de racine, la vérification
cible les photos dont une confirmation sans occurrence est liée au contenu.
L’indexation ordinaire utilise la longueur et la date de modification. Un
remplacement conservant les deux attributs peut donc rester indétecté.
Le hachage intégral intervient sur demande ou pour vérifier la continuité d’un
déplacement.

Toutes les associations restent consultables avec leur statut d’applicabilité.
Les confirmations sans occurrence héritées des schémas v1 à v3 sont conservées
sans version de référence. Une confirmation explicite avec le même identifiant
les rattache au contenu courant disponible et indexé. Cette opération s’applique
aussi aux associations suspendues après remplacement. La dissociation
ou la réaffectation explicite retire, si nécessaire, le choix du portrait
représentatif. L’import complet du vocabulaire des annotations nominatives
tierces et les retouches de ces annotations restent distincts de cette étape.

### Espace de travail Personnes

La commande **Accueil > Gérer les personnes** du ruban principal ouvre une fenêtre
indépendante liée à la connexion SQLite courante. Les deux fenêtres partagent
le composant de ruban, des icônes vectorielles et un identifiant stable par
commande. Les infobulles décrivent le périmètre et les effets, y compris
lorsque la commande n’est pas disponible. Le ruban Personnes organise les commandes en Accueil,
Personnes, Associations, Traitements et Affichage. Un onglet d’outils s’ajoute
pour la personne, le visage ou la photographie sélectionnée dans la vue active.
Le ruban principal et celui de l’espace Personnes mémorisent séparément leur
état replié dans les préférences Windows.
Un changement de catalogue ferme l’espace associé à l’ancienne connexion.
Le menu contextuel des miniatures ouvre directement la fiche d’une photo.
Le répertoire recherche les noms et alias normalisés, distingue les personnes
nommées et anonymes, et montre le nombre de photos distinctes associées.
L’écran des visages filtre les résultats par racine, chemin, historique et
statut ignoré. Une période de prise de vue peut filtrer les visages ou les
photographies associées. Les éléments sans date restent disponibles quand
aucune borne n’est renseignée. La galerie transversale affiche les photos associées depuis
toutes les racines, avec la distinction entre original disponible et indisponible.
Elle propose des rangées virtualisées et une vue détaillée. Le zoom redimensionne
les miniatures de la galerie. La sélection est commune aux deux modes.

Les listes paginent leurs requêtes et recyclent les conteneurs. La galerie
des visages virtualise des lignes de portraits carrés. Le zoom règle leur
taille de 64 à 256 unités WPF. Ctrl+A s’applique à la page affichée et les
sélections survivent au redimensionnement par identifiant d’occurrence.
Les lectures se font en arrière-plan. Une transition invalide immédiatement
la sélection éditable et annule la consultation précédente. Seule la génération
qui publie la nouvelle navigation réactive les commandes dépendantes de la
sélection. Une actualisation du même contexte conserve les identifiants
encore présents dans la page.

Le répertoire et la vue active partagent un instantané transactionnel SQLite.
La fiche photo récupère les libellés des associations par jointure. La
transaction prend fin avant la création des modèles de miniatures ou leur
publication. Les compteurs globaux se chargent séparément par catalogue.
Ils conservent leur dernière valeur pendant un recalcul, déclenché par une
actualisation explicite ou par un groupe de notifications pertinentes.
Les commandes de catégorie sélectionnent aussi leur onglet. Une nouvelle
recherche ou page du répertoire désactive les modifications de la personne
précédemment sélectionnée.
Les portraits sont lus à la réalisation, avec deux lecteurs et un cache LRU
de 32 Mio. Les lectures simultanées d’un même portrait partagent un décodage.
L’annulation d’un consommateur laisse la lecture partagée aux autres
consommateurs. Le dernier départ, l’invalidation ou la fermeture annule la
génération. Un décodage déjà engagé conserve son emplacement jusqu’à son
retour effectif, et une lecture invalidée ne peut réinsérer ses pixels.
La réparation explicite d’un portrait vérifie que l’empreinte de l’original concorde avec celle de la détection, y compris pour une
occurrence historique. La consultation passive utilise les PNG enregistrés.
Les changements en mémoire après commit rafraîchissent la page visible
avec temporisation. Une modification depuis un autre processus reste
détectable par actualisation explicite. Les photographies utilisent les
miniatures progressives et la restitution des régions du reste de l’application.
Les aperçus des sous-répertoires configurés sont recherchés par chemin de
l’original dans la galerie transversale. Chaque convention conserve au plus
douze index de dossiers, sans observateur par dossier. Les index accessibles
sont relus après quinze secondes lorsqu’ils sont sollicités de nouveau.
Un original indisponible conserve sa fiche et ses portraits déjà enregistrés.

Le visualiseur de la fiche photo réutilise le chargement progressif. Les cadres
interactifs exigent un aperçu final issu de l’original avec la même empreinte
que la détection et un rapport de dimensions compatible. Le défilement permet
d’examiner l’image zoomée. À partir du zoom 2×, le visualiseur demande une
image de l’original limitée à 1 920 pixels sur son grand côté. Cette lecture
vérifie l’empreinte avant et après le décodage. Une seule lecture agrandie est
active et revenir au zoom normal libère ses pixels. Les boutons de région et la liste sélectionnent le
même identifiant d’occurrence. Les liens historiques restent consultables
dans la liste des associations.

Les corrections d’associations vérifient en transaction le propriétaire,
l’occurrence, la détection et l’applicabilité de la sélection. Une observation
périmée est rejetée. Répéter une confirmation identique ne crée aucun doublon.
La file ordinaire des visages anonymes utilise le même critère de continuité
vérifiée que son compteur et la commande d’association. La file parcourt
les photographies dans l’ordre du catalogue et cherche leurs occurrences
courantes par identifiant de détection. Les visages en attente
restent consultables dans les autres vues. L’association, la création avec
visages et le changement de statut ignoré vérifient l’état des visages affichés
dans la transaction d’écriture. Le renommage, la promotion et la suppression
d’un nom, le choix du portrait et la confirmation de la photographie entière
vérifient également leurs observations respectives. L’en-tête rappelle la
personne sélectionnée, son portrait et ses compteurs. L’annulation d’une fusion publie ses identités,
ses redirections et les éléments concernés après validation de la transaction.
Les compteurs séparent les photos applicables de l’historique. Une photo hors
ligne peut conserver une confirmation applicable au contenu indexé.

Les commandes éditoriales modifient seulement SQLite. La création avec une
sélection, la fusion, la scission, la réaffectation, la dissociation et l’ignorance
sont transactionnelles. L’interface confirme les opérations de masse et
les suppressions. La fiche d’identité enregistre ensemble le prénom, le nom, le nom d’affichage,
la date de naissance et les notes après confirmation. La comparaison des
champs observés refuse un enregistrement obsolète. Le renommage conserve
l’ancien nom. Les variantes distinguent ancien nom, alias, surnom et variante
orthographique avec des dates de validité facultatives. Un nom secondaire
peut être promu. Retirer une association corrige une confirmation erronée.
La migration 007 ajoute les redirections permanentes et le journal des
fusions et scissions. La fusion conserve l’identité de destination, ses noms et
ses liens existants. L’ancienne identité reste résoluble depuis le journal.
La prévisualisation capture un instantané transactionnel. Après confirmation,
le thread WPF lit les choix de fusion et transmet les valeurs immuables au
traitement SQLite en arrière-plan. Le test natif couvre les fusions avec
et sans conflits, y compris en mode `--background`. L’annulation d’une
fusion compare son état résultant avant de restaurer les lignes d’origine.
Elle transfère les autres liens, supprime les doublons de présence sur photo
entière et privilégie la confirmation applicable à l’original courant.
La scission crée une nouvelle identité et transfère uniquement les associations
sélectionnées. Un portrait représentatif doit appartenir à la personne.
L’ignorance d’un visage le masque de la file de revue sans effacer sa géométrie.
Un visage associé doit être dissocié avant d’être ignoré et peut être rétabli.
La fiche photo distingue les liens courants ou historiques et permet de confirmer
ou de reconfirmer une présence sur la photo entière.

L’indexation autonome des personnes a sa propre progression et annulation.
Elle réutilise la détection et la persistance du catalogue. Une analyse complète
avec détection activée réutilise ce parcours avant la phase sémantique. Les
modifications des noms et des associations sont intégrées à FTS5 dans la
transaction éditoriale. Les écritures XMP nominatives et la reconnaissance
automatique des personnes relèvent des étapes suivantes.

### Recherche et reprise sémantique

FTS5 utilise `unicode61 remove_diacritics 2` pour la recherche de mots sans
distinction de casse ou d’accents. Les termes sont traités comme des littéraux.
Les filtres relationnels combinent mots-clés exacts, personnes confirmées,
dates, racine, détection et disponibilité. La pagination utilise un
`PhotographRowId` strictement croissant. Le titre et la description incluent
la valeur affichée et la valeur par défaut. Les noms et les alias de personnes
dont la confirmation s’applique au contenu indexé restent recherchables, y
compris si l’original est hors ligne à son emplacement habituel. Le champ des
personnes dans FTS5 et les filtres par personne utilisent la même règle que le
contexte Ollama. Les listes de consultation conservent les associations et les
occurrences historiques. `--rebuild-catalog-search` reconstruit FTS5 depuis les relations.

La requête historique ConfirmedContext reste disponible pour consulter les
dépendances des annotations. Le client Ollama ne reçoit plus ce bloc de noms.
Avec le catalogue, les confirmations applicables sont confrontées à la
projection persistante du compagnon. Le contrôle porte sur l’original, les
identifiants, les noms et, pour une occurrence, la version de détection et
la région. Une divergence demande une synchronisation explicite. Le mode
à alias reste applicable. Un changement de nom synchronisé peut être
résolu localement sans recalculer la légende.

Les contrôles avant et après publication ne rendent pas SQLite et les
compagnons transactionnels ensemble. Une modification concurrente peut
intervenir après une première écriture. Les checkpoints permettent alors
de reprendre le travail. Les anciens états de texte libre sont isolés par
la clé de génération et ne deviennent jamais implicitement des modèles TEI.

L’indexation après publication relit le compagnon réellement produit,
y compris les mots-clés conservés par la fusion XMP. Un échec SQLite
postérieur à l’écriture est signalé, sans annuler le fichier publié.
Une indexation ultérieure réconcilie les données.

### Mesures locales

Reproduction avec `dotnet run --project ImageCatalog.Tests -c Release -- --photo-catalog-benchmark`.
Des JPEG synthétiques locaux de 4 000 × 3 000 pixels étaient accompagnés
d’un XMP structuré. Les tableaux proviennent d’un passage Linux sur le schéma
v3. Un nouveau passage sur le schéma v4 a confirmé les mêmes compteurs sur
100 photos inchangées avec portraits, en 257 ms. Le schéma v5 a reproduit
ces compteurs sur le même scénario en 209 ms, avec une seule transaction
pour la racine. Un compagnon modifié a déclenché une seule lecture XMP.
La suite couvre aussi la réindexation d’une photo portant une confirmation
active. Les mesures concernent le stockage local Linux.

| Photos | Création | Première indexation | Transactions SQL cumulées | Réindexation | 20 recherches | Base indexée |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 100 | 51 ms | 475 ms | 178 ms | 49 ms | 20 ms | 294 912 octets |
| 500 | 7 ms | 1,72 s | 794 ms | 215 ms | 16 ms | 634 880 octets |
| 5 000 | 10 ms | 17,41 s | 7,84 s | 2,08 s | 40 ms | 4 145 152 octets |

Chaque passe de métadonnées seule a parcouru le dossier une fois. La première
a lu un compagnon et ouvert un en-tête par photo, avec une transaction par photo
et une par racine. La seconde a enregistré uniquement la disponibilité de la
racine. Elle n’a relu aucun XMP ni en-tête. Les deux passes n’ont déclenché ni
décodage complet ni inférence.

| Étape sur 100 JPEG | Temps | Lectures XMP | Ouvertures d’originaux | Inférences | Décodages | Transactions |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Import des caches de détection | 927 ms | 100 | 0 | 0 | 0 | 201 |
| Détections SQL, portraits à créer | 11,65 s | 0 | 100 | 0 | 100 | 101 |
| Toute la série inchangée, portraits présents | 154 ms | 0 | 0 | 0 | 0 | 1 |
| Dix portraits manquants | 1,27 s | 0 | 10 | 0 | 10 | 11 |
| Un compagnon modifié, même détection | 151 ms | 1 | 0 | 0 | 0 | 2 |

Les cent PNG synthétiques totalisent 57 800 octets. Les 50 000 entrées
synthétiques sans images occupent 16 424 960 octets. La reconstruction
FTS5 prend 190 ms et vingt recherches paginées prennent 59 ms.
Le pic résident cumulé est de 283 Mio. Le WAL mesuré après fermeture des
connexions n’occupe aucun octet.

Références : [FTS5](https://www.sqlite.org/fts5.html),
[clés étrangères](https://www.sqlite.org/foreignkeys.html),
[index partiels](https://www.sqlite.org/partialindex.html),
[WAL](https://www.sqlite.org/wal.html),
[API synchrones du fournisseur](https://learn.microsoft.com/dotnet/standard/data/sqlite/async)
et [sauvegarde](https://learn.microsoft.com/dotnet/standard/data/sqlite/backup).
Les tests SQLite rejouent les migrations depuis v1, v2 et v3 avec des données
et un portrait PNG. Un échec injecté tardivement vérifie le rollback et les
tests de reprise vérifient que le remplacement d’une photo suspend son nom
dans Ollama sans recalculer la photo voisine.

## Infrastructure locale de reconnaissance faciale R1

`ImageCatalog.FaceRecognition` expose le descripteur technique, les diagnostics,
la lecture locale vérifiée et le cycle de vie d’un fournisseur. La bibliothèque
ne référence que .NET 10. `ImageCatalog.FaceRecognition.SFace` dépend de cette
bibliothèque et de Microsoft.ML.OnnxRuntime 1.23.2, la version CPU déjà utilisée
par YuNet. La composition de cet adaptateur est réservée aux tests à ce stade.
Les applications continuent à publier leur moteur de détection habituel.

Le fournisseur facultatif reçoit un chemin absolu ou un chemin relatif à une
base absolue explicite. Les URL et chemins UNC explicites sont refusés. La
bibliothèque n’initie aucune communication HTTP ni aucun téléchargement.
Le système peut résoudre un montage, un lien symbolique ou un lecteur réseau
mappé vers un stockage distant. La vérification
ouvre le fichier en lecture seule, limite le contenu à 64 Mio, contrôle la taille
attendue, détecte les changements visibles dans la taille ou l’horodatage et
vérifie SHA-256. La session reçoit exactement les octets vérifiés. Les diagnostics
n’exposent ni le chemin ni le message natif.

L’initialisation est explicite et sérialisée. La session CPU est conservée après
succès et un diagnostic d’échec permet une nouvelle tentative. La fermeture
interdit toute nouvelle publication et attend une opération native engagée afin
de libérer la session, y compris si l’annulation intervient pendant son ouverture.
L’annulation peut interrompre l’attente et la lecture, puis elle est vérifiée
avant de publier la session. ONNX Runtime peut finir un appel natif déjà engagé.

L’état de cycle de vie est distinct du diagnostic du dernier chargement. Seule
la fermeture explicite est définitive. Les diagnostics inconnus, les états
réservés au gestionnaire et les combinaisons diagnostic/ressource incohérentes
sont rejetés. Toutes les fermetures partagent une tâche et la libération a
lieu hors du verrou d’état. Une exception de libération est partagée avec
les appelants de la fermeture concernée.

Le descripteur est immuable et valide ses paramètres à la construction.
Les identifiants utilisent des lettres et chiffres ASCII ainsi que les
caractères `.`, `_` et `-`, ce qui réserve les séparateurs à la structure de
l’identité technique. L’empreinte est ramenée à 64 chiffres hexadécimaux
minuscules. La version de contrat et la taille exacte sont positives.
La limite de chargement est décrite dans la section R2a. Les tests simulent un changement d’horodatage et une
troncature au point de lecture, sans course sur un fichier réel.

Aucune inférence de reconnaissance ni représentation biométrique n’est produite
par R1. À cette étape, le catalogue SQLite était en v7 et l’issue #13 reste indépendante.
Le modèle SFace n’est ni téléchargé ni livré. La source officielle, l’empreinte,
la licence déclarée, les réserves de provenance et la commande de vérification
hors ligne sont documentées dans
[Models/SOURCES.md](ImageCatalog.FaceRecognition.SFace/Models/SOURCES.md).

Dans l’API publique d’ONNX Runtime 1.23.2, le code d’erreur natif
d’`OnnxRuntimeException` est interne. R1 classe les erreurs par étape.
Un échec de création des options CPU indique un runtime indisponible.
Une exception ONNX à l’ouverture du graphe après création des options
est signalée comme incompatibilité du modèle. La cause native détaillée
n’est pas exposée.

Validation R1 sous Linux x64 avec .NET 10. Les builds Debug et Release,
les 632 vérifications moteur après stabilisation et les 378 vérifications WPF portables ont
réussi. Les tests WPF natifs compilent. Les publications CLI Windows x64,
CLI Linux x64 et WPF Windows x64 contiennent chacune un seul runtime ONNX
natif 1.23.2 et le modèle YuNet à l’empreinte officielle. Elles ne
contiennent ni l’adaptateur SFace ni ses poids. Le test ONNX synthétique
ouvre une session CPU sous Linux. L’ouverture du modèle officiel et
l’exécution WPF native restent à vérifier.

## Contrats de traitement R2a

`LocalFaceProvider.ExecuteAsync` exécute un callback protégé sur la ressource
déjà initialisée. Le sémaphore commun à l’initialisation, aux opérations et à
la fermeture admet une seule opération à la fois par fournisseur. La réservation
couvre le retour effectif du callback et l’éventuel nettoyage de son résultat.
Le callback ne doit ni conserver la ressource ni réentrer dans le fournisseur.
La fermeture interdit immédiatement de nouvelles admissions. Le travail de
libération est déporté hors du Dispatcher et hors du verrou d’état. Les
fermetures partagent une tâche et l’erreur éventuelle de libération.

Les opérations déjà admises peuvent se terminer pendant la fermeture.
L’annulation est vérifiée avant et pendant l’attente, puis avant le callback
et avant la publication. Le callback vérifie également le jeton avant un
appel natif. Aucun arrêt natif immédiat n’est supposé. Un résultat produit
après annulation est abandonné et libéré s’il implémente `IDisposable`.
`OperationResult<T>` porte un diagnostic technique ou une valeur détachée
appartenant à l’appelant. Une entrée invalide, un graphe incompatible ou une
erreur native attendue peuvent avoir leur diagnostic propre. L’annulation
lève une exception et les erreurs inattendues remontent avec leur pile.
Si le nettoyage d’un résultat abandonné échoue, l’exception agrégée conserve
l’erreur initiale avant l’erreur de libération. Une erreur de fermeture de la
session reste observable sur la tâche partagée, indépendamment de l’opération.
Si le résultat abandonné et la session échouent tous deux à la libération
durant la fermeture, la tâche partagée agrège les exceptions originales,
dans l’ordre résultat puis session. Une erreur unique est propagée telle
quelle. Un résultat nul viole le contrat et lève une
`InvalidOperationException`, même si l’annulation intervient simultanément.
La réservation est libérée et le fournisseur reste utilisable s’il n’est
pas fermé. Un test dédié soumet huit opérations valides concurrentes et
vérifie leur exécution séparée sur la même session, sans exigence d’ordre FIFO.

`ConfigureAwait(false)` ne déporte pas un callback synchrone. Une future
intégration WPF doit planifier les callbacks coûteux hors du Dispatcher.
La fermeture reste explicitement déportée.

Le descripteur conserve la taille exacte et l’empreinte officielle. La
politique de lecture limite séparément l’allocation avant l’ouverture du
fichier. La borne par défaut et la borne SFace restent à 64 Mio. Les tests
vérifient l’égalité avec la limite et le rejet d’un octet au-delà. Les URL
et chemins UNC explicites sont refusés. Un chemin de fichier peut être
résolu par le système vers un stockage réseau.

### Réutilisation des détections et des décodages

Les rectangles et points YuNet sont normalisés sur l’image complète orientée,
avec origine en haut à gauche. `PhotoFaceDetection` conserve largeur et
hauteur de référence, empreinte source, identité du détecteur et provenance
(inférence, XMP ou catalogue). Les cinq points sont facultatifs et ordonnés
selon la droite et la gauche anatomiques du sujet. L’identifiant opaque d’une
occurrence est réutilisable quand la même occurrence a été conservée, mais une
nouvelle inférence peut créer de nouveaux identifiants. Une réutilisation doit
vérifier la version source, les dimensions orientées et la provenance, ainsi
que la présence de points si une préparation les exige.

`FacePreviewExtractor` ouvre l’original en lecture seule et mutualise le
décodage borné d’une photographie pour plusieurs occurrences. Il vérifie
`SourceStamp` avant et après le traitement et compare les dimensions
orientées. Ses PNG recadrés et réduits à 256 pixels au plus servent à
l’affichage. Ils ne constituent pas une entrée validée pour SFace. Une étape
ultérieure devra définir sa propre préparation, mutualiser les ouvertures
NAS par photographie, conserver les limites et l’orientation, et exécuter
le travail natif hors transaction SQLite et hors parcours d’affichage.

### Vérification technique

Le diagnostic hors ligne `--verify-local-sface` ouvre le modèle officiel
uniquement si le fichier fourni est conforme. Il affiche la signature
technique des ports, dont les dimensions symboliques ou statiques, et ne
lance aucune inférence. Les tests ordinaires utilisent des graphes Identity
synthétiques et libèrent les valeurs ONNX avant de restituer un résultat
managé. Voir [SOURCES.md](ImageCatalog.FaceRecognition.SFace/Models/SOURCES.md)
pour les commandes et leurs codes de sortie. R2a utilisait SQLite v7, les
associations nominatives sont inchangées et l’issue #13 reste indépendante.

Après la stabilisation D1 à D4 sous Linux x64, les builds Debug et Release,
les 658 vérifications moteur et
378 vérifications WPF portables ont réussi. Les tests WPF natifs compilent.
Les trois publications x64 conservent une bibliothèque native ONNX Runtime
et le modèle YuNet à l’empreinte officielle. Elles ne contiennent ni
l’adaptateur SFace ni ses poids.

Sur le graphe Identity statique, une session CPU a été ouverte en 0,89 ms,
200 opérations ont pris 2,75 ms et la fermeture a pris 0,33 ms. La variation
de mémoire résidente du processus était de 94 208 octets. L’essai des 10 000
admissions factices a mesuré 4,53 ms avec réservation et 7,60 ms en appel
direct. Cet ordre inversé sur une mesure courte ne donne pas une estimation
fiable du surcoût. Ces résultats concernent les fixtures synthétiques. Le
diagnostic a été vérifié en l’absence du fichier (code 2). Les poids officiels
n’ont pas été fournis et leurs métadonnées n’ont pas été observées.

## Persistance des fournisseurs R2b

La migration additive 008 introduit `RecognitionProvider` et
`RecognitionProcessing`. L’ouverture normale sauvegarde d’abord le catalogue
historique avec l’API de sauvegarde SQLite, pages WAL validées incluses. Elle
vérifie la structure et l’intégrité de la sauvegarde, puis applique la migration
dans une transaction. Une création v8 installe le même schéma. Les scripts
historiques et les tables métier conservent leurs définitions.

Le registre conserve un `ProviderDescriptor` canonique, sans chemin de modèle,
et lui associe un UUIDv7 du catalogue. R2b réutilise le contrat générique de
`ImageCatalog.FaceRecognition` depuis `ImageCatalog.Index`. Le catalogue n’a
aucune dépendance SFace ou ONNX. Aucun fournisseur n’accède à SQLite.

Une occurrence courante peut recevoir un état technique par fournisseur.
L’absence de ligne indique « aucun traitement ». Les seules valeurs enregistrées
sont « terminé techniquement » et « échec réessayable », ce dernier avec un
diagnostic parmi trois valeurs bornées. L’obsolescence est calculée lors de la
lecture si la révision change ou si la détection n’est plus courante ou que
la continuité est à vérifier. Aucun de ces états ne constitue une confirmation
de personne. Le schéma ne stocke aucun résultat spécialisé.

La préparation se fait hors transaction. L’écriture vérifie l’identité du
catalogue, la photographie, sa révision, la détection courante et l’occurrence.
Un UUID de version permet de comparer l’état lu et évite qu’un jeton antérieur
à une suppression redevienne valide. Un jeton nul représente une ligne absente,
sans suivi des générations d’absence. Après la vérification de l’observation,
`Unchanged` indique que l’état demandé est déjà présent. Ce résultat ne valide
pas le jeton fourni et ne modifie ni le jeton actuel ni l’horodatage. Un
changement d’état exige le jeton attendu. Aucun identifiant de requête n’est
stocké. L’annulation est contrôlée
avant la validation par le chemin d’écriture habituel. La vérification est
relationnelle. Elle ne constate une modification externe que si le catalogue
l’a déjà enregistrée. Un appelant qui traite l’original doit vérifier son
empreinte source dans son propre parcours.

La recherche d’un descripteur retourne `null` pour une identité inconnue.
La lecture d’état, l’écriture et la purge lèvent `KeyNotFoundException` si
l’UUID du fournisseur est inconnu, après un contrôle dans leur transaction.
`Missing` désigne l’absence d’état pour un fournisseur enregistré et une
observation courante.

Le nettoyage explicite supprime au plus 1 000 lignes par appel, pour un
fournisseur. Une purge normale des détections peut retirer les états dépendant
d’une occurrence déjà éligible. Le chemin inverse n’existe pas et les règles
de protection des occurrences restent en place. Le nettoyage technique
n’ouvre ni les originaux ni les XMP et ne déclenche ni VACUUM ni notification
de galerie. L’issue #13 reste hors périmètre.

Le benchmark R2b utilise 100 à 50 000 photographies synthétiques et un
échantillon de 100 états par catalogue. Le schéma ajoute 16 Kio, la charge
échantillonnée ajoute 8 Kio après checkpoint, et aucun rejeu ne produit de
commit. Voir [le détail des mesures](docs/catalogue-sqlite.md#mesures-r2b-sous-linux-x64).

Validation sous Linux x64. Builds Debug et Release réussis, 702 vérifications après stabilisation F1 à F6
moteur et 378 vérifications WPF portables. Les tests WPF natifs compilent.
Les trois publications x64 conservent YuNet à l’empreinte officielle et
ONNX Runtime CPU 1.23.2. Elles n’incluent ni l’adaptateur SFace ni ses poids.
L’exécution native Windows reste à vérifier.

## Validation technique SFace R3a

Après vérification de la taille et du SHA-256, l’adaptateur ouvre une session
ONNX Runtime CPU 1.23.2. Avant de publier la session, il contrôle les ports
exécutables exposés par ONNX Runtime. Le contrat attendu comporte une seule
entrée tensorielle float32 `data` de forme statique `[1, 3, 112, 112]` et
une seule sortie tensorielle float32 `fc1` de forme statique `[1, 128]`.
Une dimension dynamique ou symbolique est refusée par ce contrat. Les
initialiseurs à surcharge éventuelle exposés séparément par ONNX Runtime ne
sont pas des entrées obligatoires. Un graphe illisible et une signature
incompatible sont distingués. Une session rejetée est libérée avant le retour.

Le diagnostic local crée un fournisseur à usage unique et restitue une copie
managée des métadonnées de la tentative. Une signature rejetée conserve ses
ports observés et les motifs du rejet après la fermeture native. Les
initialiseurs surchargeables sont comptés séparément des entrées obligatoires.
Les valeurs initialisées ne sont ni extraites ni modifiées. Les opérations du
fournisseur réutilisable continuent de passer par la réservation de
`LocalFaceProvider`.

La journalisation native de la session SFace utilise le seuil Error par
défaut. L’option `--warnings` remet le seuil Warning pour cette session.
Les erreurs de création de graphe, d’inspection et de fermeture sont
distinguées. Si l’inspection puis la fermeture échouent, les deux exceptions
sont conservées dans cet ordre. Le rapport ordinaire indique uniquement les
types d’exception et les phases. Les durées de vérification, configuration,
création, inspection, validation et fermeture sont distinctes. Les phases non
exécutées ont une valeur JSON `null`. Les deltas de mémoire sont des
observations globales du processus. Les tests ordinaires utilisent des graphes
synthétiques et couvrent le cycle de vie, les signatures et le diagnostic.
Voir les [commandes et le contrat du rapport](ImageCatalog.FaceRecognition.SFace/Models/SOURCES.md).

Les dimensions `PhotoFaceDetection.Width/Height` décrivent le repère complet
après orientation EXIF, en pixels. Les rectangles et points utilisent ce
repère ramené à `[0, 1]`, avec origine en haut à gauche. Les cinq points
facultatifs sont ordonnés selon le côté anatomique du sujet. L’origine
(Inference, Xmp, Catalog), le détecteur, la version d’inférence et la
dépendance XMP décrivent la provenance du résultat. Une géométrie restaurée
peut être dépourvue de points ou reposer sur un XMP dont la fraîcheur doit
être contrôlée. Les portraits PNG WPF sont des recadrages d’affichage bornés
à 256 pixels, sans l’alignement requis par le prétraitement d’OpenCV. Le
chemin peut changer. Le stamp rattache le résultat au fichier observé, et
SQLite suit la continuité avec la version de contenu et, lorsque requise, une
preuve vérifiée. L’identifiant d’occurrence est opaque et persistant pour
cette occurrence. Une nouvelle inférence génère de nouveaux identifiants.
Les identifiants du catalogue et d’occurrence servent à référencer les
résultats, associations et portraits.

L’audit [G1 à G3 pour R3b](docs/catalogue-sqlite.md#préparation-de-r3b)
précise l’invalidation, la purge concurrente et les accès SQLite groupés.

## Orchestration de la reconnaissance incrémentale R3b

La CLI lance une passe autonome sur les détections courantes du catalogue
avec `--catalog … --recognize-faces …`. Le moteur partagé travaille sur une
photographie et un raster orienté à la fois. Il prépare les visages à partir
des cinq points de la détection et publie les résultats d’une même photographie
dans une transaction. Une détection absente est signalée. La détection reste
utilisable séparément. WPF conserve ses points d’entrée existants.

Le schéma v9 sépare les dépendances techniques (fournisseur, version de
contenu, orientation, détection et occurrence) des préconditions de
publication (révision et jeton). La purge d’invalidation modifie aussi une
génération persistante par fournisseur. Après interruption, les vecteurs
encore applicables sont réutilisés sans lecture de l’original. Les erreurs
d’accès restent des diagnostics de passage. Un échec de préparation ou
d’inférence peut être enregistré et retenté au prochain passage. Voir les
[détails du schéma et de la reprise](docs/catalogue-sqlite.md#reconnaissance-incrémentale-r3b).

### Stabilisation des représentations R3b

La dimension d’une représentation est enregistrée avec le contrat du
fournisseur. SFace produit 128 float32 bruts. Le fournisseur, l’orchestrateur et
la publication rejettent les valeurs non finies et les vecteurs nuls. Les
résultats frais restent protégés même lorsqu’un appel historique signale un
échec. Un rejeu exact est distingué d’un résultat différent déjà couvert par
un vecteur frais. Le catalogue refuse une sélection incohérente de plus de
512 faces avant l’accès au fichier.

La fraîcheur est relative au dernier index. Les photos entièrement fraîches
évitent les accès NAS. Le rapport sépare leur nombre de celui des originaux
dont le stamp a été contrôlé. La reconnaissance autonome accepte uniquement
le catalogue et le chemin du modèle.

Une dimension ajoutée ou modifiée est un changement de contrat qui exige
une nouvelle identité technique. Une inscription v8 reste consultable avec
une dimension absente. La réinscription d’un descripteur incompatible sous
la même identité est refusée. La validation des résultats SFace utilise le
descripteur de l’instance active. Voir le [protocole de validation locale](docs/catalogue-sqlite.md#validation-locale-r3b-sous-windows).

Le propriétaire a validé sur Windows le calcul officiel SFace, la
persistance et le rejeu de douze embeddings. La comparaison numérique
avec OpenCV et les mesures de reproductibilité sont consignées dans le
[catalogue SQLite](docs/catalogue-sqlite.md#résultats-windows-du-10-décembre-2026).
Le comparateur Python journalise les erreurs ONNX Runtime par défaut et
réactive les avertissements avec `--warnings`. Le protocole PowerShell
interrompt la validation si l’empreinte du modèle diffère ou si une commande
native échoue. Les tests moteur acceptent l’erreur d’accès Windows lors du
remplacement volontairement invalide d’un répertoire et vident les pools
SQLite avant de supprimer leurs fixtures. Le test d’échec de sauvegarde
occupe la destination exacte avec un identifiant injecté et vérifie que
le catalogue reste en v7 et que la destination est préservée. Le chemin de
migration ordinaire conserve un identifiant aléatoire. Pour la validation WPF,
`--background` couvre l’intégration des contrôles sans activation. La
validation des entrées système nécessite un bureau Windows interactif et
la fenêtre au premier plan. V1c est reportée à R4a.

## Recherche de similarité faciale R4a

La commande `--similar-occurrence` charge les représentations actuelles
d’un seul fournisseur dans un instantané détaché. La lecture groupée valide
le type, la taille et la valeur des BLOB. Une représentation invalide est
comptée séparément. La recherche compare les vecteurs en mémoire et renvoie
les occurrences candidates avec leurs références techniques. Les noms et
les associations de personnes n’entrent pas dans le calcul.

Le classement utilise la similarité cosinus brute avec un départage par
UUID. Les résultats d’un instantané peuvent devenir historiques après sa
construction. La commande ouvre le catalogue en lecture et n’initialise
aucun modèle. Voir les [contrats R4a](docs/catalogue-sqlite.md#recherche-exacte-r4a).

Pour distinguer une cible indisponible d’une cible sans voisin, utiliser
`FindOccurrence` avant d’interpréter une liste vide. La CLI traduit la
cible indisponible par le code 2. Toute future publication devra revalider
la cible et les candidats utilisés, la génération du fournisseur et
les décisions humaines. Le mode V1c autonome lit et valide les embeddings
persistés sans accès aux photos ni initialisation du moteur d’inférence.

## Regroupement incrémental R4b

Le moteur regroupe les embeddings frais d’un fournisseur sélectionné par
politique JSON. Les associations automatiques et humaines occupent la
même relation d’appartenance. L’origine et la date nullable de confirmation
distinguent leurs statuts. Le détail des décisions et des rejets durables
est stocké séparément. Les noms transmis aux consommateurs qui exigent
une confirmation continuent de dépendre d’une décision humaine.

La campagne compare les représentations en mémoire, puis revalide
l’observation par une époque SQLite transactionnelle avant de publier une
photo. Une personne peut être créée avec un visage fondateur sans nom ni
score. Les liens fragiles sont visibles dans l’espace Personnes et ne
deviennent pas des références. Une ambiguïté reste sans attribution.
La marge tient compte des concurrents sous le seuil d’admission. Les
dépendances des preuves sont validées par campagne avec mémoïsation.
Après recalcul compatible, un fondateur peut de nouveau servir d’ancrage.
La disponibilité des ancrages est évaluée pour les personnes manuelles et
automatiques. Par défaut, une identité avec une occurrence courante sans
ancrage peut différer une nouvelle création. Une identité uniquement
historique ne bloque pas la campagne. Le paramètre JSON
`AllowNewPeopleWithoutReferences` permet de créer malgré cette incertitude,
avec un risque de doublon.

Les fusions journalisent les rencontres entre rejets et confirmations.
Les contradictions restent détectables après des fusions successives.
Une nouvelle attribution explicite peut les résoudre sans effacer les
rejets historiques. Les journaux incluent les rejets et preuves concernés
dans leur empreinte.

La CLI et WPF lancent le même moteur avec les mêmes seuils. L’annuaire
indique la dernière évaluation persistée et sa fraîcheur directe. Un
report est présenté comme un résultat du dernier regroupement. Il
affiche séparément la confiance de détection, le cosinus brut et la
confirmation humaine.
Voir la [migration, la politique et le protocole de validation](docs/catalogue-sqlite.md#regroupement-incrémental-r4b).

## Reconnaissance faciale dans WPF

L’espace **Personnes → Traitements** donne accès à quatre commandes.
**Détecter et indexer les visages** utilise l’indexeur YuNet et enregistre
les occurrences et les portraits. **Calculer les embeddings** utilise le
même moteur incrémental SFace que la CLI. **Regrouper les personnes** utilise
les représentations inscrites dans le catalogue et demande un choix
explicite si plusieurs fournisseurs sont inscrits. Cette commande
fonctionne sans charger le modèle SFace. **Reconnaissance complète**
valide le modèle local (dont l’empreinte et le contrat), puis enchaîne
indexation, calcul et regroupement.

Le périmètre est affiché avant l’exécution. Les traitements de dossier
utilisent la sélection capturée et les identifiants SQLite. Le traitement
récursif inclut les sous-dossiers. Les commandes de détection peuvent
découvrir les fichiers du dossier choisi. Sur le catalogue entier, elles
reprennent exclusivement les chemins déjà indexés dans les racines
enregistrées. La restriction des nouvelles décisions conserve les
références admissibles dans les autres dossiers. L’ordre de campagnes par
dossier peut donc produire un ordre de constitution différent d’une
campagne unique.

Les préférences enregistrent le chemin facultatif du modèle ONNX dans
le même fichier atomique que les réglages Ollama. Les seuils de départ
sont 0,35, 0,40 et 0,02. Le réglage qui autorise la création quand des
références manquent est désactivé par défaut. Les champs acceptent la
virgule décimale et le fichier contient des nombres. Les éditeurs
repartent de la préférence complète et les écritures concurrentes depuis
le même espace de préférences sont exclues.

L’indexation du ruban principal, les six traitements de Personnes et
l’analyse s’excluent dans l’application. Les transactions SQLite par
photographie et les protections contre un autre processus restent
actives. La progression publie des instantanés aux frontières des
photographies et l’affichage est limité à environ dix mises à jour par
seconde par étape. Fermer Personnes laisse le traitement visible dans le
catalogue de la fenêtre principale. **Arrêter** attend les frontières
coopératives et la libération du fournisseur. La fermeture principale
annule puis attend le traitement. Les publications déjà réussies sont
conservées, et la consultation des personnes se rafraîchit après les
publications sans recharger tous les portraits par photographie.

Les erreurs de modèle sont signalées avec leur état technique. Les
erreurs individuelles sont comptées dans le bilan. Après une erreur
individuelle, les représentations encore admissibles peuvent être
regroupées. Une erreur globale, une annulation ou un refus de
publication pendant la reconnaissance empêche le passage à l’étape
suivante. Les conflits du regroupement sont signalés dans son bilan.
Voir le [protocole Windows](docs/reconnaissance-wpf.md).

## Galerie de validation des identités

La galerie Personnes conserve ses rangées virtualisées, ses raccourcis
et sa sélection par occurrence. Elle propose **Portraits élargis**,
**Visages** et **Photos complètes**. Le cadrage par défaut multiplie le
rectangle facial par 1,8 et le translate aux bords de l’image, dans le
repère orienté, avant de l’arrondir en pixels. Le cadrage, la taille des
tuiles et le zoom du visualiseur constituent des réglages indépendants.

Les images détaillées sont produites uniquement à partir d’originaux
dont l’empreinte, la version et l’orientation sont compatibles avec la
détection. Les miniatures externes restent des aperçus et les portraits
SQLite servent de repli explicite. Une cellule recyclée annule son
abonnement et un décodage partagé reste actif pour ses autres
consommateurs. Le cache de rasters détaillés ajoute 32 Mio au workspace
et réutilise les créneaux locaux et distants des miniatures.

Le tri chronologique ou par statut précède la pagination. Le visualiseur
conserve l’identifiant de l’occurrence ouverte depuis la galerie.
Les préférences d’affichage sont persistées avec celles de l’application.
Voir les [contrats de présentation et le protocole Windows](docs/validation-identites.md).

La demande d’ouverture ne sert qu’à la navigation initiale. Lors des
actualisations, l’occurrence sélectionnée reste prioritaire dans la requête
du visualiseur, y compris si elle est devenue historique. Un lecteur
annulable distinct suit la sélection unique et retire immédiatement le
portrait précédent en cas de changement. Une modification technique
signalée par le catalogue retire les régions et les cadrages concernés dès
le passage sur le Dispatcher. Le renouvellement des listes peut attendre
la fin de l’indexation. Une relocalisation de racine invalide tous les
chemins. La régénération d’un portrait renouvelle la lecture par occurrence.

La galerie distingue les contraintes techniques des décisions humaines.
Si le cadrage borné manque de pixels, elle peut conserver le visage SQLite
plus détaillé, explicitement identifié. Les flèches pilotent le contrôle
qui a le focus. La visibilité des régions et les préférences de galerie
sont sauvegardées en série. Un nouvel enregistrement réussi de la galerie
retire son seul diagnostic. Les tests portables contrôlent la concurrence,
les badges et la résolution utile. Les tests Windows ajoutent le clavier,
le zoom et la sélection de deux portraits hors ligne après actualisation.

## Gestion des identités et des candidatures R5a bis

En v11, PersonLifecycle ne mémorise que les personnes classées inconnues.
Elles restent utilisables par la reconnaissance. La fusion vérifie le
classement des deux personnes et conserve celui de la destination.
La première v11 expérimentale est refusée sans modification. Conserver
ce catalogue et repartir d’une copie de la sauvegarde v10 pour migrer.

La suppression est physique et irréversible. Après confirmation, DeletePerson
revalide la prévisualisation, parcourt les sources absorbées, nettoie les
journaux et les preuves dépendantes, libère les liens, supprime les identités
et actualise FTS5 dans une transaction. Une campagne antérieure ne peut pas
publier son ancien résultat. Les dépendances nominatives suivent les liens
restants. Les données photographiques et embeddings sont préservés.
[Audit et règles de nettoyage](docs/catalogue-sqlite.md#suppression-physique-définitive)

Un rejet rend la preuve historique. L’examen manuel se poursuit dans le
même dialogue et la même file tant qu’une candidature reste disponible.
La confirmation explicite lève les veto directs et redirigés de la seule
destination. Une correction isolée est notifiée sans réindexation FTS.
R5a bis a conservé la stratégie R4b. R4c conserve ses seuils et change la sélection des ancrages.

Le blanc désigne une décision humaine et le gris bleuté une échelle
indisponible. Le rouge signale aussi les preuves à réexaminer. Pour les
liens fragiles, la plus faible similarité entre meilleur score et ancrage
est interpolée entre rouge, jaune et jaune-vert selon les seuils historiques.
Le vert est réservé aux liens solides documentés. Les libellés, le cadrage
et la sélection restent indépendants. Les tests couvrent les bornes, les
données incomplètes, les rejets, la concurrence, les journaux historiques,
les dépendances indirectes et le rollback d’une suppression.
[Échelle et contrôles Windows](docs/validation-identites.md#lecture-des-portraits-associés)

## Regroupement et actions contextuelles de Personnes (R5a bis)

Le regroupement réutilise les preuves v10 dont la sérialisation ancienne
correspond exactement à la décision courante. L’absence de champs
d’affichage ne déclenche plus de publication isolée. Les critères de
reconnaissance et la transaction par photographie restent inchangés.
Le rapport conserve les compteurs du périmètre et les références globales
observées dans le même instantané. Le panneau dépliable **Dernier compte
rendu du catalogue** permet de copier le résultat. La fin de campagne
relit aussi les projections sans écriture. Voir la [comparaison entre
révisions et le diagnostic Windows](docs/reconnaissance-wpf.md#diagnostiquer-un-regroupement-sans-résultat).

La suppression physique peut effacer la provenance automatique initiale
d’un lien transféré humainement. La confirmation, l’identifiant du lien,
le fond blanc et son admissibilité comme référence humaine sont préservés.
La perte d’une dépendance invalide la preuve, sans abandonner un examen
manuel encore possible. Les marges affichées restent celles de la comparaison
initiale. [Détails du nettoyage](docs/catalogue-sqlite.md#provenance-et-examen-manuel-après-suppression).

Le dernier espace manipulé détermine les outils contextuels du ruban.
Le registre de la fenêtre fournit les commandes aux menus détachés de
l’arbre WPF. La sélection, la génération du menu et la disponibilité du
catalogue sont contrôlées avant exécution sur le Dispatcher. Les écritures
conservent leurs observations transactionnelles. La galerie résout la
tuile au moment du clic. Les cadres vérifiés désignent l’UUID exact de
l’occurrence. Le dialogue de comparaison partage ses commandes entre
boutons et menus. [Actions, sélections et vérifications Windows](docs/validation-identites.md#actions-contextuelles-et-examen-après-suppression).

Les tests couvrent notamment le rejeu migré, la disparition des deux rangs
de candidature, une dépendance indirecte, la correction d’un veto suivie
d’une fusion et d’une suppression, les sélections mixtes et les six couples
traitement/périmètre du regroupement et de la reconnaissance complète.
La compilation native sous Linux ne valide pas les entrées Windows.

## Stabilisation des menus et du diagnostic R5a bis

Une actualisation de disponibilité conserve le menu si le catalogue,
la navigation et les identifiants de sa surface restent valides. Une
nouvelle intention supplante la précédente pendant la lecture de la personne.
Les commandes recontrôlent le contexte puis les transactions vérifient les
observations. Les liens de la fiche photo se modifient sans dépendre de la
page des régions. Seule la consultation visuelle demande le chargement de
l’occurrence exacte. [Cycle de vie et associations historiques](docs/validation-identites.md#durée-de-validité-dun-menu).

Le dernier compte rendu appartient à une tentative en mémoire. Les sorties
anticipées, annulations, erreurs et échecs de réouverture conservent le
contexte initial et les transactions validées sur l’instance. Les notifications
tardives sont ignorées. La fenêtre principale permet de copier le rapport
après une déconnexion. Les références du catalogue entier et les occurrences
du périmètre sont distinguées. Un volet séparé expose les personnes qui ont
effectivement bloqué au moins une création après application des rejets.
Il ne change ni les seuils ni le choix des ancrages.
[Compteurs et protocole Windows](docs/reconnaissance-wpf.md#dernière-tentative-et-décisions-différées).

Les tests couvrent les dépendances des preuves v10, les liens historiques
absents de la projection, les décisions différées et les états de campagne.
Les contrôles natifs des ouvertures concurrentes, menus et pertes de connexion
nécessitent Windows. Le [rejeu historique](docs/catalogue-sqlite.md#rejeu-des-anciennes-comparaisons)
conserve les scores absents sans enrichissement artificiel.

## Reconnaissance multi-ancrages R4c

Le modèle, le contrat des représentations et SQLite v11 restent inchangés.
La stratégie 3 sélectionne par cosinus le meilleur ancrage humain, à défaut
le meilleur fondateur compatible. Le classement et la marge comparent les
maxima bruts de personnes distinctes. Les liens fragiles ne propagent pas
une reconnaissance. Les preuves v2 compatibles restent utilisables.
Les photos portant des liens solides sont réexaminées avant celles ne portant
que des liens fragiles pour retirer les appuis devenus ambigus dès ce passage.
La création dérogatoire reste facultative et signale les comparaisons incomplètes.

Les commandes CLI et WPF de réexamen et de rapprochement sont explicites.
Le réexamen classe les références solides et les ancrages indépendants,
après exclusion de la cible et de sa descendance. Il peut raccourcir une
preuve en remplaçant une chaîne automatique par des appuis humains directs.
Une invalidation se propage aux descendants et ambiguïtés dans la même
transaction. Les racines humaines coupent ce parcours. Il publie par photographie les promotions à
propriétaire constant et les invalidations. Les visages libres, y compris
les reports et ambiguïtés, restent traités par le regroupement incrémental.
La recherche de doublons exige des ancrages directement similaires et un
choix réciproque. Elle n’écrit rien. Les suggestions restent en mémoire.
La validation reprend les transactions d’association et de fusion existantes.
Une suggestion de fusion reste liée à l’époque de la recherche jusqu’à la
validation SQLite. Les conflits sont consultables à part sans action de fusion.
Le bilan des rapprochements distingue les créations encore en attente,
comparables et concernées par une proposition. La validation humaine
résout l’incertitude sans effacer le motif initial.

Les tests couvrent les apparences multiples, la compatibilité v2, les
corrections, le rejeu, la non-transitivité et les trois périmètres hors ligne.
Voir [l’audit et les mesures](docs/multi-ancrages.md) et
[le parcours WPF](docs/reconnaissance-wpf.md#réexamen-et-rapprochements-r4c).

### Cohérence transactionnelle du réexamen R4c

Une promotion qui perd son appui dans la même photographie est abandonnée
avant écriture. Les compteurs distinguent promotions effectives, abandons,
invalidations directes et propagées, y compris hors sélection. Un indicateur
signale les campagnes pouvant bénéficier d’un autre passage explicite.
Après modification du catalogue, les transferts proposés sont revérifiés
sur l’état final avant présentation. L’annulation d’une fusion contrôle les
onze champs des preuves et refuse les changements techniques non classables.
Les tests couvrent notamment les décisions simultanées, le rejeu, la
propagation et les altérations isolées du journal de preuves.
Voir [les garanties de lot](docs/multi-ancrages.md#cohérence-du-lot-de-réexamen).

## R6a — Projection explicite des identités

`CatalogStore.SyncPeopleAsync` pilote le CLI et le traitement de la fenêtre Personnes. Il capture les associations applicables dans SQLite v12 puis libère la lecture avant tout accès au compagnon. Les confirmations humaines sans conflit sont retenues par défaut. L’option des liens solides valide récursivement les références. Les personnes inconnues ou anonymes sont exclues. Une présence globale alimente IPTC sans région artificielle. Les noms MWG sont liés aux occurrences persistantes et contrôlés géométriquement. La détection reste anonyme.

La commande explicite peut initialiser des régions absentes à partir d’une détection autonome vérifiée. La simple consultation ou la restauration passive ne les écrit toujours pas. Le writer partagé vérifie la provenance et la fraîcheur, puis publie uniquement les différences. La simulation ne crée ni fichier ni sauvegarde. La commande relit même les photos sans lien pour nettoyer les noms gérés après suppression. Une annotation externe incompatible bloque la photo. Les notifications WPF d’écriture sont réservées aux publications réelles.

Voir le [contrat R6a](docs/synchronisation-identites-xmp.md) pour les options, exemples XML, garanties de concurrence, limites, mesures et vérifications ExifTool. Les tests PeopleXmpTests et FaceCacheTests couvrent le cycle de vie, les conflits, l’idempotence, les orientations et les protections du writer. Les tests WPF vérifient les libellés de consultation et les réglages initiaux.

### Stabilisation R6a — autorité nominative et coût de vérification

Une sauvegarde de détection, avec ou sans catalogue, laisse en place les régions nommées et leur registre. La prochaine synchronisation explicite du propriétaire traite ensemble les anciens noms MWG, les valeurs IPTC et Publication. Le contrôle strict du JSON et l’empreinte Geometry protègent aussi un retrait après suppression physique. Une région déjà absente peut être oubliée. La consultation signale un registre invalide sans masquer le texte éditorial.

Un rejeu conforme vérifie les observations et le compagnon sans relire intégralement l’original. Si le document change, le SHA-256 disponible est contrôlé après préparation, y compris en simulation. Le rapport reprend la taille renvoyée par le writer et distingue absence, attente de vérification, modification concurrente et conflit documentaire. PublicationTests couvre ces transitions, la conservation de la date après substitution et le cas RDF sans cible. Les [mesures de lectures locales](docs/synchronisation-identites-xmp.md) complètent les essais de volume du catalogue.

### R6a — contrôles communs de simulation et de publication

Pour un changement préparé, le writer vérifie la projection et la source avant et après l’unique calcul SHA-256 éventuel. Il contrôle à nouveau le compagnon existant et l’annulation avant d’accepter la simulation ou de publier. Le rejeu conforme reste sans lecture du contenu de l’original. La simulation travaille en mémoire et ne teste pas les droits de remplacement du NAS.

Les descriptions RDF portant un autre sujet ne servent pas de cible. Le contrôle de Publication, Detection, Regions et PersonInImage y examine éléments et attributs, y compris les versions inconnues de Publication. La consultation compare la géométrie MWG à l’empreinte déclarée dans le compagnon. Les tests PublicationTests couvrent ces contrôles, les anciennes publications et les changements concurrents à la fin du calcul de l’empreinte.

## Analyse référencée R6b

ReferenceRunner ouvre la session et confie la stratégie référencée à CatalogPipeline. Les observations locales validées, les lots de synthèse et les révisions sont sauvegardés dans le JSON atomique. Le compagnon Analysis v2 permet le rejeu après finalisation. La portée de la série est contrôlée avant publication puis à la fin. L’atomicité concerne chaque fichier séparément. Les noms sont résolus à la publication. Voir le [guide et les mesures](docs/analyse-semantique-referencee.md).

Le profil collectif IC-aliases/5 sépare la scène commune des observations issues des lots initiaux. Le checkpoint LocalFacts les groupe par image. Chaque révision consomme uniquement ses indications locales validées. Sa clé dépend de la projection, du texte initial, du profil individuel et du contexte réellement transmis. Analysis v2 conserve uniquement les faits de sa photo et deux empreintes distinctes de portée et d’appartenance. Les anciennes synthèses incompatibles sont recalculées en conservant les observations individuelles compatibles.

Le moteur contrôle les dépendances en sortie d’inférence, aux frontières collectives et à intervalles bornés pendant les écritures. En cas d’interruption, conserver les compagnons déjà publiés et relancer la même sélection sans forçage. ReferenceSeriesTests couvre les homonymes, les occurrences, les réductions, les accès concurrents et la reprise. StateStore mesure les écritures logiques JSON sans journal supplémentaire.

### Contexte documentaire et écriture R6b

ReferenceRunner capture les options et XmpFaceCache mémorise les candidats OriginalMetadata par photo pour la campagne. Les en-têtes sont relus lors d'une nouvelle analyse, même en cas de réutilisation sans décodage. La clé documentaire porte sur les entrées filtrées. Le checkpoint référencé v2 distingue cette clé des dépendances collectives. Les textes sources et termes générés sont séparés dans l'extension éditoriale de Analysis v2. La vérification finale porte sur la provenance attendue de chaque publication, en tolérant un nouveau rendu nominatif compatible. Les identifiants sont vérifiés dans les valeurs JSON décodées.

XmpMerge modifie des propriétés du sujet RDF principal dans la transaction fichier du rédacteur partagé. La reconstitution autonome ne fait aucune requête d'inférence. Le catalogue est réconcilié après publication et peut nécessiter un rattrapage. Voir les [règles de fusion, correspondances et mesures](docs/fusion-metadonnees-xmp.md).

### Consolidation documentaire T1 à T12

La capture applique en mémoire le plan de récupération au sujet RDF principal avant de construire les alias. Un même plan est appliqué au remplacement atomique. Preserve dans les politiques IA laisse agir Complete dans la récupération. Les identifiants durables IPTC embarqués compatibles sont exploitables sans synchronisation intermédiaire. Les références gérées gardent la priorité. Les axes et altitudes communs sont comparés après normalisation. Les profils EXIF de secours utilisent le parseur TIFF existant.

La synthèse reçoit les indices filtrés avec chaque observation et mutualise les documents identiques d'un lot. Le profil de configuration individuel et la clé collective évoluent. Les nouvelles propriétés facultatives de la source v2 suivent les termes externes, originaux, générés et écartés. L'adoption explicite exige la vérification de l'ancienne publication avant emploi du texte corrigé. Les contrôles hors ligne distinguent la lecture rapide du contrôle documentaire. Les options et limites sont décrites dans le [rapport de consolidation](docs/consolidation-r6b.md).

Au rejeu, la comparaison des octets exacts permet de réutiliser une observation validée. La préparation du remplacement peut employer les octets déjà capturés et conserve la vérification finale. Une publication identique sans récupération en attente évite le rédacteur. ReferenceSeriesTests vérifie notamment le rejeu sans publication intermédiaire, le GPS et les corrections manuelles.

## R6b — Récupération tardive et diagnostic

Le lecteur vérifie le registre contre les champs physiques avant de préparer la vue enrichie. Après une récupération autonome, il actualise le sceau des champs fixes modifiés sans valider une autre scène, une autre série ou un nouveau contexte documentaire. Les références persistantes restent résolubles hors ligne si la projection humaine reste compatible. Une modification de contexte peut nécessiter une nouvelle analyse distincte. La fusion des mots-clés distingue les sources, les propositions et les ajouts effectifs. La [procédure détaillée](docs/fusion-metadonnees-xmp.md) décrit les conflits, les suppressions et le GPS.

L’extraction des profils pendant une campagne est partagée par chemin et timbre de source. Le premier lecteur vérifie le timbre après extraction. Un échec évince précisément la tentative fautive. Un autre timbre impose une nouvelle lecture. Une reconstitution autonome relit son propre en-tête. Les vérifications du compagnon et de l’original précèdent le remplacement atomique de chaque fichier. Ni une modification à taille et date identiques de l’original, ni une course externe dans le dernier intervalle entre vérification et remplacement ne sont exclues. Aucune transaction globale de série.

Dans WPF, la [consultation des erreurs](docs/reconnaissance-wpf.md#consulter-une-exception) reste disponible pendant la progression. Les gestionnaires capturent l’exception avant de la réduire à un message. La notification des échecs parallèles conserve les branches de Task.WhenAll tout en laissant remonter l’exception initiale. Il n’y a ni fichier de trace supplémentaire ni envoi automatique.

### Rédaction centrée sur la photographie

Les consignes Ollama des trois phases utilisent les indices pour préciser le contenu visible et excluent la répétition de la date, de l’appareil et des réglages dans le texte généré. En analyse référencée, PersonReferences convertit les mentions explicites entre crochets en pointeurs TEI de personne ou de visage. Ollama reçoit les alias, avec les noms en mode nominatif. Une désignation exacte et unique entre crochets est aussi acceptée. Seules les nouvelles réponses nominatives passent par le contrôle des noms sans crochets. Le profil de série passe à references/6-unified/1 et le profil autonome à 5. La résolution hors ligne conserve les anciens modèles. Les champs XMP lisibles affichent toujours le nom résolu. Les [règles de désambiguïsation](docs/analyse-semantique-referencee.md#légendes-et-noms-écrits-en-clair-par-le-modèle) décrivent les limites. Les tests simulent les trois requêtes HTTP, une désignation entre crochets puis son renommage hors ligne, les homonymes, les crochets invalides et le maintien des mots ordinaires. Les scripts de contrôle couvrent en complément le GPS, la reprise et les transitions de mots-clés.

### Échanges Ollama et fin effective du traitement

Le [contrat des identités](docs/analyse-semantique-referencee.md#identités-établies-et-contrôle-des-omissions) s’applique après synchronisation XMP. La transmission nominative est automatique en boucle locale en l’absence de choix et requiert une autorisation ailleurs. Le profil de génération inclut ce choix, sans faire du nom une clé de calcul. Le [guide de confidentialité](docs/confidentialite-ollama.md) distingue demande, rendu local et publication.

Le client commun utilise [chat](https://docs.ollama.com/api/chat) avec stream activé et le niveau de réflexion demandé pour la campagne. ResponseHeadersRead et le jeton temporisé couvrent la lecture du [flux NDJSON](https://docs.ollama.com/api/streaming) après les en-têtes. Chaque tentative a son propre tampon. Limites de 4 Mio par flux, 512 Kio par ligne et 65 536 caractères de réponse. Une [erreur en cours de flux](https://docs.ollama.com/api/errors), une fin par limite de longueur ou l’absence de done=true interdit la validation. Une réponse en un seul objet final est acceptée. Seule la réponse reconstituée et validée peut alimenter le pipeline. Les erreurs HTTP transitoires ont jusqu’à trois essais réseau par tentative de contenu.

La barre [ouvre la conversation](docs/reconnaissance-wpf.md#suivi-du-traitement). AnalysisViewModel conserve la session et ignore les progressions tardives. Complete peut annoncer la finalisation. Le succès attend le retour du traitement, les écritures, le bilan du checkpoint et les actualisations demandées. Une notification de compagnon déjà écrit peut encore actualiser sa présence dans la même session sans changer l’état terminal.

Contrôles R6b sous Linux, .NET 10. Les tests ConversationTests couvrent le découpage UTF-8, le blocage après en-têtes, les refus et les flux concurrents. EnrichmentTests compare les arbres XMP produits en une ou plusieurs trames. Le serveur local de tools/verify-reference-recovery.py vérifie aussi le passage au mode nominatif avec deux homonymes, suivi d’un rejeu silencieux.

Sur 500 photographies synthétiques sans identités, le rejeu Release a pris 1,602 s avec 500 compagnons inchangés, aucun appel modèle et aucun décodage. Observation séparée de ConversationTests en Release, médianes de trois passages après chauffe sur 500 réponses HTTP courtes en mémoire, sans interface graphique. Le client seul prend 49 ms, avec suivi séquentiel 337 ms et avec suivi sur quatre travailleurs 268 ms. Les 64 entrées conservées représentent 121 984 octets UTF-16 cumulés pour les demandes, réponses et validations, hors objets, tampons et diagnostics. Ce comptage ne mesure ni la mémoire totale du processus ni le coût du rendu WPF. Ces simulations ne mesurent pas la qualité du modèle. Suivre le [protocole Windows](docs/reconnaissance-wpf.md#contrôle-sur-poste-windows-avec-modèle-local) pour compléter ces contrôles.

### Consolidation R6b

La [règle de divulgation](docs/confidentialite-ollama.md#choix-initial-et-migration) compare localement l’adresse configurée à la boucle locale et respecte les refus enregistrés. En mode nominatif, les [mentions non balisées](docs/analyse-semantique-referencee.md#contrôle-des-nouvelles-mentions-nominatives) sont contrôlées avant persistance et avant révision. Seul un sujet composé exact et non ambigu dans un contexte restreint peut être converti automatiquement. Les autres cas suspects déclenchent un essai correctif. L’allocation locale et collective réserve les désignations avant de numéroter les alias. La règle des 12 % reste complémentaire.

Le rédacteur référencé transmet le résultat éditorial issu du même arbre RDF après le retour de l’écriture gardée. Le diagnostic reste hors des checkpoints. La session mémorise les 64 derniers résultats par chemin complet, y compris simulations identifiées et résolutions locales. [Résultats XMP et finalisation](docs/reconnaissance-wpf.md#résultats-xmp-et-finalisation) décrit les limites. MetadataDirectory associe une révision à chaque demande, capture la borne couverte au départ de la lecture et libère les attentes après application. Les tests couvrent les passes supplémentaires et remplacées, les échecs, la navigation et l’annulation, ainsi que l’indépendance des publications, la fusion et la confidentialité des synthèses.

Le diagnostic décrit le résultat de la fusion. Une erreur de l’observateur ne modifie ni les compteurs ni le résultat de la réconciliation. Le contrôle CLI de tools/verify-reference-recovery.py associe des noms réservés à des personnes sans région, inspecte la synthèse, puis renomme hors ligne un sujet initialement fourni sans crochets. Le serveur vérifie stream=true et think=false à chaque requête.


### Analyse unifiée dans WPF et en ligne de commande

Les deux entrées passent par ReferenceRunner puis CatalogPipeline et ReferenceCampaign. La détection facultative précède la capture des dépendances. Une projection vide suit exactement les mêmes étapes. Les commandes de résolution, de restauration et de détection seules restent indépendantes. Les commandes de détection attendent la révision des métadonnées du dossier visible si un compagnon a changé. Voir les [contrôles et la compatibilité des anciens états](docs/analyse-semantique-referencee.md#parcours-unique).

Dans le titre comme dans la description, Ollama encadre les identités fournies de crochets. Un nom propre hors projection encadré par erreur est conservé comme texte ordinaire après retrait des crochets. Seules les références résolues suivent les renommages.

Une campagne avec catalogue contrôle aussi les associations précédemment exportées par ce catalogue. Une dissociation, une réaffectation ou une preuve automatique devenue inadmissible peut ainsi imposer une synchronisation avant analyse. Les détails de provenance et les limites des anciens exports sont décrits dans [le catalogue SQLite](docs/catalogue-sqlite.md). Le [projet d’édition manuelle](docs/fusion-metadonnees-xmp.md#feuille-de-route-pour-la-correction-manuelle) précise comment conserver les références lors d’une correction de légende.

En analyse réelle avec catalogue, la préparation vérifie chaque compagnon après la détection et avant Ollama. Une projection confirmée incomplète passe par le synchroniseur IPTC/MWG, puis le moteur relit et valide le résultat. Cette étape respecte les annotations externes et la convention de nommage du compagnon. Les contrôles pendant la campagne restent en lecture seule. La simulation ne publie aucune identité.

Les mots-clés suivent la même convention que le titre et la description. Par exemple, « portrait de [IC_F1] » conserve une référence à l’occurrence et « [Annecy] » devient « Annecy » si ce nom est absent du contexte. La synthèse reçoit les alias de sa portée. Le compagnon XMP publie les termes lisibles. Un renommage hors ligne actualise les termes introduits par l’analyse dont la valeur est encore intacte.

La synthèse accepte une chaîne ou une liste de chaînes pour les lieux, activités, objets et incertitudes. Les valeurs d’une liste sont réunies dans leur ordre avant les contrôles de portée et la sauvegarde. Une liste vide omet le champ facultatif.

Dans le journal d’erreurs WPF, le détail copiable d’un échec Ollama inclut le texte de la demande de la tentative concernée et le texte reçu du modèle. Une interruption indique que la réponse est partielle. Ces textes utilisent les mêmes limites et le même masquage des secrets que la conversation. Les images encodées et les en-têtes HTTP en sont exclus.

Si Ollama signale la limite de génération pendant la synthèse, le journal conserve le dernier fragment reçu. Le moteur demande une synthèse plus courte au prochain essai, dans la limite existante de trois tentatives. Seule une réponse complète et validée peut alimenter le checkpoint.

### Réflexion Ollama et reprise

Le client utilise les [contrôles de réflexion](https://docs.ollama.com/capabilities/thinking) et le [flux de conversation](https://docs.ollama.com/capabilities/streaming). Les paramètres WPF appliquent un délai de 350 ms après édition du modèle avant d’interroger `POST /api/show`. Le cache en mémoire conserve jusqu’à 64 couples adresse et modèle. **Actualiser** force une nouvelle lecture. Une réponse détaillée fournit `thinking.values` et éventuellement `thinking.default`. Avec `[false]`, la réflexion est indisponible. Sans valeur booléenne false, la désactivation ne peut pas être garantie. Sans liste détaillée, les commandes simples sont proposées avec un avertissement. Une valeur antérieure absente de la liste reste enregistrée et signalée jusqu’au choix explicite d’une autre valeur.

La préférence `Think` est une chaîne. Les valeurs `false` et `true` deviennent des booléens JSON, `default` omet le champ et les niveaux nommés conservent leur casse. Le préfixe `level:` permet de transmettre un nom littéral réservé. Le même client assure l’analyse, la synthèse, la révision et les corrections. `ReferenceRunner` et le cache sémantique intègrent le niveau demandé dans l’empreinte, avec maintien des clés historiques pour `false`. La résolution locale reste indépendante. Le serveur peut choisir un autre niveau, notamment si les capacités changent sans changement de nom de modèle.

`ShowThinking` vaut initialement faux. Cette préférence modifie uniquement le rendu des snapshots. Les fragments `message.thinking` restent dans un tampon distinct de 32 768 caractères UTF-16 par tentative, même si la réflexion est masquée. L’excédent est ignoré avec un marqueur de troncature. Seul `message.content` alimente le validateur et la publication. Le texte de réflexion est exclu des copies globales, des détails d’exception, des checkpoints et du XMP. Les tests simulent notamment des lectures UTF-8 fractionnées, une annulation, des flux simultanés et le changement de clé de reprise.

La réflexion peut consommer des tokens de génération avant la réponse. Sa part exacte dépend du modèle et du serveur. Aucun multiplicateur automatique n’est appliqué. Si `done_reason=length` et que la demande diffère de `false`, le client interrompt cette tentative sans relance automatique et signale les budgets. Avec `false`, la correction historique reste disponible. Les valeurs initiales restent de 16 384 tokens de contexte et 300 secondes par tentative. La limite HTTP de 4 Mio inclut les deux champs et l’enveloppe NDJSON, indépendamment de la limite d’affichage.

Le paramètre WPF « Limite de réponse » et l’option CLI `--num-predict` règlent le nombre maximal de tokens générés par appel Ollama. La valeur initiale est 2048. Une valeur positive fixe le plafond et -1 demande à Ollama de générer sans plafond de sortie explicite. La fenêtre de contexte, les délais et les limites de réception du client restent applicables. La valeur est capturée au démarrage et participe à la clé de reprise.

Dans les paramètres WPF, la liste **Modèle IA** interroge le serveur Ollama à l’ouverture via `GET api/tags`. Après avoir changé l’adresse, cliquez sur **Actualiser**. La liste présente tous les modèles installés, y compris les modèles sans vision. Choisissez un modèle compatible avec les images. La saisie manuelle reste disponible hors connexion.

Les paramètres Windows comportent quatre onglets. **Moteur de description** regroupe Ollama, les limites de traitement et les données transmises. **Détection des visages** regroupe la détection et la reconnaissance SFace. **Fichiers** regroupe le fichier d’état, la simulation et les règles d’écriture XMP. **Prompts** affiche directement les trois éditeurs. Les modifications restent en attente lors du passage d’un onglet à l’autre.

Dans l’onglet **Prompts**, modifiez séparément les consignes d’analyse, de synthèse et de révision. **Réinitialiser** restaure le texte d’origine du champ correspondant. **Réinitialiser les trois prompts** restaure les consignes d’origine en une seule fois sans modifier les autres paramètres. **Annuler** permet de conserver les consignes enregistrées. **Enregistrer** applique les modifications. Les règles de format JSON et de gestion des identités restent intégrées. Les consignes personnalisées participent aux clés de cache de l’analyse et de l’enrichissement XMP. Les valeurs par défaut conservent les clés historiques.

La validation rejette les identifiants techniques en texte libre et les désignations ambiguës sans crochets. Seul un nom complet non ambigu en position de sujet devant un verbe reconnu peut être converti automatiquement en référence. Les tests portables vérifient les alias, la découverte des modèles, la persistance et la réinitialisation des prompts ainsi que les messages des trois phases sur un serveur simulé.

Dans WPF, la consigne additionnelle appartient au dossier affiché. Elle est lue depuis `prompt.md` et ses modifications sont enregistrées en UTF-8 au lancement d’une analyse ou réanalyse, au changement de dossier et à la fermeture. Un dossier sans fichier présente une consigne vide. Effacer une consigne existante enregistre un fichier vide.

La synthèse peut conserver un fait de scène rattaché à une photo sans personne ni visage. Dans le texte d’un fait identifié, les alias entre crochets doivent correspondre à sa personne ou à son occurrence. Une réserve citant des personnes du lot est écartée du contexte commun pour éviter sa diffusion aux autres photos.

### Contrôles explicites de recherche

La recherche lit MetadataState et les conclusions du dernier contrôle local et collectif dans PhotographFacts.Fields (v12). Une fiche sans contrôle reste indéterminée. Le remplacement de la fiche par l’indexeur efface ces conclusions. La comparaison de modèle et de consigne reste celle de la campagne effective. Les albums v1 sans ces critères restent sans restriction supplémentaire.

### Traitement de la sélection

Recherche mémorise les UUID marqués et recoupe le périmètre avec un instantané avant confirmation. Les commandes de traitement réutilisent AnalysisViewModel, CatalogRecognitionWorkflow, CatalogIndexer et InspectSeriesAsync. Les dossiers ont des consignes indépendantes. La série volontaire utilise un checkpoint par catalogue dans les données locales et une consigne commune qui ne modifie aucun prompt.md. Les tests portables couvrent la séparation des groupes.

Les groupes de WindowsTests sont exécutés dans des processus STA séparés. Les options --r7, --r8 et --navigation isolent les contrôles correspondants. Reveal recalcule la position après la mise en page et vérifie le conteneur associé au nœud.

Le banc --bench-r8 mesure aussi les intersections, mots-clés et états indéterminés hors ligne jusqu’à 100 000 lignes et vérifie l’intégrité SQLite et les clés étrangères de chaque corpus.

La préparation asynchrone de l’éditeur R7 réserve le droit de mutation avant la lecture de la fiche. Le catalogue reste consultable. La fermeture de l’éditeur ou une erreur libère les commandes. Le contrôle natif --r8 vérifie cette garde et la disponibilité des lectures.

Le contrôle explicite par dossier compare aussi la configuration visuelle via CampaignIdentity.ConfigurationKey et la projection via SemanticProjectionGuard sans publication. Il distingue la consolidation désactivée et une observation initiale en attente. La sélection globale lit les seuls UUID. Les chemins sont matérialisés pour les membres retenus au lancement. Les tests simulent les changements de modèle et de consigne, deux dossiers distincts, une série volontaire et son annulation.

Le [rapport de stabilisation R8](docs/r8-validation.md) rassemble les résultats Debug et Release, les contrôles SQLite et les mesures comparatives jusqu’à 100 000 photos.
