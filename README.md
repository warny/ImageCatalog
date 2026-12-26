# ImageCatalog

Documentation de référence du fonctionnement et de l'architecture : [FONCTIONNEMENT.md](FONCTIONNEMENT.md). Documentation technique et README de chaque projet : [docs/README.md](docs/README.md).

Migration C# de ProcessPhotos.ps1. Les originaux JPG/JPEG, PNG, GIF et BMP sont ouverts uniquement en lecture. Titres, descriptions et mots-clés sont enregistrés dans des fichiers XMP compagnons. Aucune écriture EXIF intégrée ni réencodage de l'original n'est implémenté.

## Interface graphique Windows

Avec le SDK .NET 10 sur Windows, depuis la racine du dépôt :

```powershell
dotnet build ImageCatalog.sln -c Release
dotnet run --project ImageCatalog.Wpf -c Release
```

L’application s’ouvre sur **ImageCatalog — Recherche**. Ouvrez ou créez un catalogue, puis utilisez **Répertoires** pour indexer un dossier ou **Personnes** pour gérer les identités. La recherche fonctionne hors ligne avec les données indexées, sans démarrer Ollama, YuNet ou SFace. Le panneau de gauche combine texte, personnes, mots-clés, dates, emplacements, données techniques et états. Le panneau de droite permet de consulter la sélection, de l’éditer avec R7 et de gérer les albums dynamiques.

Pour traiter un album, exécutez-le, choisissez **Tous les résultats** puis **Traiter la sélection…**. Le contrôle de fraîcheur est explicite. Par défaut, chaque dossier conserve sa consigne et sa propre synthèse. Pour réunir plusieurs dossiers, cochez **Série unique pour l’analyse** et saisissez une consigne commune. Vérifiez la liste des fichiers et le mode de publication avant de confirmer.

**Première ouverture en v12.** Le catalogue est sauvegardé avant migration. Les critères supplémentaires apparaissent au fil des indexations. Pour compléter les anciennes fiches, réindexez les dossiers accessibles. Consultez le [guide de recherche, les mesures et la feuille de route](docs/recherche-photographique.md).

### Répertoires

Ouvrez un dossier depuis la barre d’outils, l’arborescence ou le champ de chemin (Entrée). Les chemins locaux, les lecteurs montés et les chemins UNC sont acceptés. **Actualiser** recharge les images, les sous-dossiers immédiats et les dossiers voisins. Utilisez Ctrl + molette ou les boutons de la barre de statut pour ajuster les miniatures. Les miniatures suivent l’orientation EXIF, y compris les miroirs, et la galerie tente de conserver la position lors du zoom. La consigne d’analyse est facultative et peut couvrir plusieurs lignes.

Les boutons **Galerie** et **Vue détaillée** changent la présentation et mémorisent le choix. Survolez une miniature pour consulter ses métadonnées EXIF et XMP, ou ouvrez la vue détaillée pour les lire à côté de la photo. Une étoile dorée signale la présence d’un fichier XMP compagnon. La fiche signale séparément son éventuelle ambiguïté ou erreur de lecture. La consultation ouvre les originaux et leurs compagnons en lecture seule.

**Actualiser** force la relecture des métadonnées affichées, même si les fichiers ont conservé leur taille et leur date de modification. Si un fichier change pendant sa lecture, la fiche retente une fois et signale une modification persistante. Les références GPS restent liées à leur source, y compris pour les altitudes sous le niveau de la mer.

Pour corriger une photo indexée, ouvrez **Modifier les métadonnées…** depuis sa vignette (Ctrl+M) ou la vue détaillée. Le titre et la description peuvent rester vides. Insérez une personne avec `@` sur la photo ou `@@` dans le catalogue. **Ajouter une zone** permet de représenter une personne même de dos. Les corrections restent en mémoire jusqu’à l’enregistrement. L’éditeur utilise le catalogue ouvert et le compagnon XMP sans modèle d’IA. Voir le [guide d’édition et de reprise](docs/edition-manuelle-metadonnees.md).

Pour les réponses générées, le titre doit être renseigné. Ollama reçoit une consigne de concision sans limite de caractères. Le titre complet est conservé dans le JSON de reprise et le XMP, et consultable dans la fiche de métadonnées.

Les titres et descriptions XMP indiquent la variante linguistique choisie. Une valeur `x-default` différente apparaît aussi dans la fiche. La priorité des variantes françaises reste identique. Un XML invalide et inchangé peut être mis en cache avec son avertissement. **Actualiser** permet de vérifier un fichier corrigé, même si sa taille et sa date sont identiques.

Un échec d’accès ordinaire apparaît dans la barre de statut et dans l’infobulle du nœud marqué en rouge. Le dernier dossier ouvert et ses miniatures restent disponibles pendant que vous réessayez.

Le champ affiche des suggestions pour les lecteurs, les dossiers et les chemins UNC. Utilisez les flèches pour parcourir la liste, Tab ou le clic pour compléter, Entrée pour ouvrir le dossier et Échap pour fermer la liste. La saisie et la navigation laissent le moteur de reconnaissance inactif. Les actions **Analyser** et **Forcer une réanalyse** lancent le moteur.

Sous **Ce PC** se trouvent les lecteurs locaux ou montés. Développez **Réseau** pour découvrir les ordinateurs signalés par Windows. Développer un ordinateur ou valider son nom UNC charge ses partages SMB tout en conservant la dernière galerie. Les infobulles distinguent la dernière découverte, les ressources historiques et les véritables échecs d’accès. Après une complétion par Tab ou clic, l’autocomplétion propose le niveau suivant. Le bouton **Actualiser le réseau** relance la découverte et conserve les ordinateurs connus. La visibilité des ordinateurs dépend du réseau, du VPN, du pare-feu, des services et des autorisations Windows. Vous pouvez toujours saisir un chemin UNC autorisé, même si Windows ne liste pas le serveur ou ses autres partages.

Tests de navigation sous Windows, sur un bureau interactif. Les tests clavier et souris utilisent une fenêtre de test au premier plan. La sonde native facultative s’exécute dans un processus isolé avec une limite externe de 45 secondes.

```powershell
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release
# Intégration WPF en arrière-plan, sans activation des fenêtres ni entrée système
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release -- --background
# Test facultatif des fournisseurs natifs et des partages d’un serveur autorisé
$env:IMAGECATALOG_TEST_UNC_SERVER = 'NAS'
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release -- --network --shell-diagnostics
```

Le [protocole des tests WPF](VERIFICATION.md#infobulle-de-métadonnées-sous-windows)
décrit les options de diagnostic et la campagne au premier plan.

Dans les paramètres WPF, la liste **Modèle IA** interroge le serveur Ollama à l’ouverture via `GET api/tags`. Après avoir changé l’adresse, cliquez sur **Actualiser**. La liste présente tous les modèles installés, y compris les modèles sans vision. Choisissez un modèle compatible avec les images. La saisie manuelle reste disponible hors connexion.

Les paramètres Windows comportent quatre onglets. **Moteur de description** regroupe Ollama, les limites de traitement et les données transmises. **Détection des visages** regroupe la détection et la reconnaissance SFace. **Fichiers** regroupe le fichier d’état, la simulation et les règles d’écriture XMP. **Prompts** affiche directement les trois éditeurs. Les modifications restent en attente lors du passage d’un onglet à l’autre.

Dans l’onglet **Prompts**, modifiez séparément les consignes d’analyse, de synthèse et de révision. **Réinitialiser** restaure le texte d’origine du champ correspondant. **Réinitialiser les trois prompts** restaure les consignes d’origine en une seule fois sans modifier les autres paramètres. **Annuler** permet de conserver les consignes enregistrées. **Enregistrer** applique les modifications. Les règles de format JSON et de gestion des identités restent intégrées. Les consignes personnalisées participent aux clés de cache de l’analyse et de l’enrichissement XMP. Les valeurs par défaut conservent les clés historiques.

Dans **Paramètres**, renseignez l’adresse Ollama et un modèle vision utilisable sur le serveur. Le mode **Simulation** enregistre les analyses sans écrire de fichiers XMP. **Analyser** reprend automatiquement le dernier état compatible, y compris après un redémarrage. **Forcer une réanalyse** démarre avec un nouveau fichier d’état. La barre de statut indique le chemin effectivement utilisé. Le bouton **Annuler l’analyse** conserve les points de reprise écrits.

### Réflexion Ollama

Pour séparer l’analyse visuelle de la consolidation, décochez **Consolider après l’analyse des photos** dans **Paramètres → Moteur de description**. Les observations initiales sont alors publiées dans les compagnons. Lancez ensuite **Analyse → Consolider uniquement** pour les synthétiser et les réviser sans renvoyer les images. Les champs **Modèle de synthèse et de révision** et **Réflexion de la consolidation** permettent de choisir un modèle texte et un niveau indépendants. Par défaut, la consolidation reste automatique et reprend les réglages de l’analyse.

En CLI, utilisez la même configuration d’analyse et le même dossier lors des deux passages. Remplacez les noms de modèles par ceux du serveur.

```sh
ImageCatalog.Cli --analyze-references Photos --model vision --no-consolidation
ImageCatalog.Cli --analyze-references Photos --model vision --consolidate-only --consolidation-model texte --consolidation-think high
```

Modifier le prompt de révision permet de conserver les observations et la synthèse en mode automatique. Les paramètres signalent un niveau de réflexion hérité incompatible ou non vérifié. La commande séparée exige une observation compatible pour chaque photo. Voir [les règles de reprise](docs/analyse-semantique-referencee.md#consolidation-facultative).

Dans **Paramètres → Moteur de description**, sélectionnez le modèle puis le **Niveau de réflexion** pour la prochaine campagne. **Actualiser** relit les capacités du serveur. La réflexion et son affichage sont désactivés initialement. Dans la conversation accessible depuis la progression, cochez **Afficher la réflexion dans la conversation** pour lire le texte fourni par Ollama pendant ou après la génération. Ce choix est mémorisé indépendamment du niveau.

La CLI accepte `--think false`, `--think true`, `--think default` ou un nom exact proposé par le modèle, par exemple `low`, `medium` ou `high`. Avec `default`, le serveur choisit. Ajoutez `--show-thinking` pour afficher le texte reçu sur stderr à la fin de chaque tentative. La sortie JSON reste séparée.

```powershell
dotnet run --project ImageCatalog.Cli -- --analyze-references 'C:\Photos' --think default --show-thinking --dry-run
```

Le niveau demandé intervient dans la reprise. La visibilité ne déclenche aucun appel au modèle. En cas de génération tronquée, vérifiez `--num-predict` et `--context-window` ou réduisez la réflexion. Voir le [suivi des échanges](docs/reconnaissance-wpf.md#suivi-du-traitement).

Les préférences d’analyse sont enregistrées dans `%LocalAppData%\ImageCatalog\preferences.json`. Le chemin du fichier d’état est relatif au dossier des images par défaut. Choisissez un chemin local absolu pour conserver l’état sur le poste, par exemple si les images sont sur un NAS.


La galerie et la vue détaillée consultent le cache mémoire, les sous-répertoires de miniatures configurés, puis le cache Windows avant d’améliorer l’image à partir de l’original. Une consultation trop lente laisse la place au fournisseur suivant. **Actualiser** renouvelle aussi les miniatures dont la taille et la date n’ont pas changé. Une tuile provisoire déjà visible après un échec de décodage se renouvelle à sa prochaine demande ou lors d’une actualisation manuelle. Les décodages locaux disposent de créneaux distincts des décodages réseau.

Le fichier `thumbnail-providers.json`, livré à côté du CLI et de WPF, utilise par défaut `.thumb/{FileName}.jpg`. Dans l’environnement du propriétaire, Lightcraft associe ainsi `DSC08344.JPG` à `.thumb/DSC08344.JPG.jpg`. Les autres règles explicites peuvent utiliser `{FileNameWithoutExtension}` et `{Extension}`. Les dossiers déclarés sont en lecture seule et exclus de la sélection, y compris avec `--recursive`. Le moteur IA utilise toujours les originaux.

## Démarrage sous Windows / PowerShell

Installer le SDK .NET 10 et Ollama, puis un modèle vision, par exemple :

```powershell
ollama pull qwen3.5:4b
dotnet build ImageCatalog.sln -c Release
dotnet run --project ImageCatalog.Tests -c Release
dotnet run --project ImageCatalog.Wpf.Tests -c Release
# Première passe : aucun XMP écrit, mais toutes les analyses sont conservées localement.
dotnet run --project ImageCatalog.Cli -c Release -- --directory '\\nas\photos\Serie' --state 'C:\Temp\serie.json' --dry-run
# Même commande sans --dry-run : réutilise les résultats et écrit les XMP.
dotnet run --project ImageCatalog.Cli -c Release -- --directory '\\nas\photos\Serie' --state 'C:\Temp\serie.json'
```

Depuis la racine du projet, `dotnet run --project ImageCatalog.Cli -- --help` donne toutes les options.

```powershell
dotnet run --project ImageCatalog.Cli -c Release -- --directory '\\nas\photos\Serie' --model 'qwen3.5:4b' --ollama-url 'http://localhost:11434/' --readers 2 --ai-workers 1 --queue-capacity 4 --instruction 'Décrire les éléments architecturaux visibles.' --include-extensions 'jpg;jpeg;png' --include-pattern 'IMG_*;DSC_*' --exclude-pattern '_temp|\.tmp' --state 'C:\Temp\serie.json'
```

La lecture n'est pas récursive par défaut, comme dans le script. Utiliser `--recursive` pour inclure les sous-dossiers ; l'ensemble sélectionné forme alors une seule série. Choisir un dossier et un état séparés par série ayant un contexte cohérent.

## Fonctionnement

1. Le moteur oriente la première trame selon les EXIF et conserve le cadre entier dans un aperçu PNG de 512 pixels sur le plus grand côté. Les régions normalisées restent alignées.
2. Une file bornée transmet les aperçus aux traitements IA. `--readers` et `--ai-workers` règlent séparément les accès disque et les appels HTTP. Il peut y avoir au plus la capacité de la file, les aperçus détenus par les lecteurs et ceux détenus par les consommateurs en mémoire ; chaque lecteur conserve aussi une image décodée. Pour de très gros fichiers, réduire `--readers`. Le décodage peut nécessiter une lecture complète du fichier sur le NAS.
3. Quand toutes les analyses sont terminées, toutes leurs descriptions alimentent la synthèse du contexte. Au-delà de `--context-batch-chars` (12000 caractères), la synthèse est hiérarchique : synthèses par groupes, puis synthèse des synthèses. Ce sont des limites en caractères et non en tokens. `--context-window` (16384 tokens) doit correspondre aux capacités et à la mémoire disponibles pour le modèle ; augmenter la fenêtre ou réduire les lots en cas de troncature. Une observation trop longue fait échouer la phase explicitement, sans être tronquée silencieusement.
4. Chaque texte initial est révisé avec ce contexte. Les consignes imposent de ne pas inventer de lieux, dates ou identités et de distinguer les hypothèses de la série des détails réellement observés. Cela ne remplace pas une relecture humaine.
5. Après la réussite de toutes les révisions, les XMP sont écrits séquentiellement. Une erreur de lecture, d'analyse ou de révision empêche toute écriture XMP de cette exécution. Une erreur pendant la phase finale peut laisser certains XMP déjà écrits ; l'ensemble du lot n'est pas transactionnel.

Le modèle vision choisi est aussi utilisé pour les synthèses et révisions textuelles. Commencer avec un seul appel IA simultané : selon le serveur et le modèle, Ollama peut lui-même sérialiser les requêtes. Le client retente jusqu'à deux fois les erreurs réseau et HTTP 429/5xx ; les réponses JSON invalides arrêtent l'exécution pour conserver un résultat vérifiable. Ctrl+C annule les opérations en cours et garde les points de reprise déjà sauvegardés.

## Métadonnées et Lightcraft

Par défaut, `photo.jpg` produit `photo.xmp` (`--sidecar-naming stem`). `--sidecar-naming append` produit `photo.jpg.xmp`. Le programme refuse les collisions telles que `photo.jpg` et `photo.png` avec le mode `stem`. Le mode `append` évite cette collision, mais sa reconnaissance dépend du logiciel de catalogage.

Les propriétés écrites sont les propriétés XMP Dublin Core usuelles :

| Donnée | Propriété |
|---|---|
| Titre | `dc:title/rdf:Alt/rdf:li[@xml:lang='x-default']` |
| Description | `dc:description/rdf:Alt/rdf:li[@xml:lang='x-default']` |
| Mots-clés | `dc:subject/rdf:Bag` |

Les autres propriétés du XMP sont conservées, notamment les notes et réglages éventuels du catalogueur. Les traductions de titre et de description restent présentes ; seule la valeur `x-default` est remplacée. À chaque écriture, y compris après réanalyse d'une image dont le XMP existe déjà, les mots-clés IA révisés sont fusionnés avec les mots-clés présents, sans doublons insensibles à la casse. Les mots-clés manuels et les anciens mots-clés IA sont conservés (leur provenance n'est pas distinguée). Un sujet absent ou vide est complété ; un sujet ambigu ou de structure non prise en charge est refusé. Les valeurs précédentes du titre et de la description sont disponibles dans la sauvegarde du XMP. Un XMP invalide ou ambigu est refusé.

Un fichier temporaire est créé dans le même dossier que le XMP, puis déplacé ou remplacé. Chaque remplacement d'un XMP existant conserve une sauvegarde `*.xmp.<horodatage>.<identifiant>.bak`. Les fichiers originaux ne sont jamais copiés ni réécrits. Le système vérifie aussi que le XMP n'a pas changé pendant sa préparation ; fermer le catalogueur ou suspendre sa synchronisation pendant l'écriture reste conseillé, car cette vérification n'est pas un verrou partagé avec un autre logiciel. Les garanties de remplacement dépendent du NAS et du système de fichiers ; un remplacement non pris en charge échoue au lieu de revenir à une écriture destructive.

**Compatibilité Lightcraft à vérifier sur un petit lot** : aucun Lightcraft n'est installé dans l'environnement de développement. La lecture des XMP indiquée par l'utilisateur est prise en compte, mais le nom attendu des fichiers compagnons, la nécessité d'un rechargement et les formats acceptés doivent être vérifiés dans sa version. Le programme ne lit ni ne modifie sa base de catalogue. Il ne copie pas dans le XMP les métadonnées éventuellement intégrées à l'image ; celles-ci restent intactes dans l'original.

## Reprise et résultats

`--state` désigne l’état JSON, de préférence sur un disque local. Un chemin relatif est résolu dans le dossier de photos. Le CLI et WPF reprennent automatiquement un état compatible. La simulation conserve l’état avec les résultats IA et peut être suivie d’un traitement réel sans refaire les analyses valides. Après les écritures réelles, une dernière vérification des empreintes précède la suppression du JSON sous verrou. Si le nettoyage échoue, un avertissement distinct indique le chemin à reprendre.

Au redémarrage, la taille et la date UTC des sources sont vérifiées. Les écritures XMP sont réutilisées lorsque la révision et le contenu du compagnon correspondent. Les compagnons manquants ou modifiés passent par la fusion habituelle des métadonnées. Un XMP déjà conforme garde ses octets et ne crée aucune sauvegarde supplémentaire. Les sauvegardes existantes sont conservées.

Pour repartir de zéro, utiliser **Forcer une réanalyse** dans WPF ou `--force` dans le CLI. Pour reprendre après interruption, utiliser **Analyser** ou relancer le CLI sans `--force`. La réanalyse forcée marque les anciens états compatibles comme remplacés. Leurs résultats restent sur disque et sont exclus de la reprise automatique. Les états d’autres séries ou configurations restent inchangés.

Les fichiers `.lock` peuvent subsister après fermeture. Leur ouverture exclusive protège l’état et la sélection pour un même chemin configuré. Deux chemins d’état différents peuvent viser les mêmes XMP. Les garanties en cas de coupure électrique dépendent du système de fichiers. Voir [le fonctionnement de la reprise](FONCTIONNEMENT.md#4-cache-reprise-et-concurrence).

Le CLI renvoie 0 pour un succès ou l’aide, 1 pour une erreur et 130 après interruption utilisateur.

## Architecture

Tous les projets sont présentés dans la [documentation technique](docs/README.md). Les principaux :

- **ImageCatalog.Cli** : CommandLineParser, sélection des fichiers, configuration, annulation et code de sortie.
- **ImageCatalog.Core** : interfaces `IImageFile`, `IImageFileFactory`, `IReferenceStore`, `IReferenceModel`, pipeline borné, barrières entre phases et état de reprise.
- **ImageCatalog.Formats** : une classe par format, orientation/aperçu avec Magick.NET, écriture XMP indépendante du décodage. Appeler `WriteMetadataAsync` n'ouvre pas l'image.
- **ImageCatalog.Ollama** : analyse visuelle, synthèse et révision JSON par l’interface standard `IChatClient` (Microsoft.Extensions.AI), implémentée pour `/api/chat` d’Ollama.
- **ImageCatalog.Tests** : exécutable de tests d'intégration sans service extérieur ; lance de vraies opérations sur les quatre formats, contrôle les empreintes des originaux et la fusion XMP, puis teste les phases avec une IA simulée et les échanges HTTP Ollama avec un handler simulé. Un échec produit une sortie non nulle. Ce projet se lance avec `dotnet run`, pas `dotnet test`.

.NET 10 LTS ; CommandLineParser 2.9.1 ; Microsoft.Extensions.AI.Abstractions 10.11.1 ; Magick.NET-Q8-AnyCPU 15.1.0. Magick.NET est distribué sous licence Apache-2.0 ; ImageMagick et ses bibliothèques natives ont leurs propres notices, distribuées avec le paquet NuGet.

## Publication Windows

```powershell
dotnet publish ImageCatalog.Cli -c Release -r win-x64 --self-contained true -o publish/win-x64
.\publish\win-x64\ImageCatalog.Cli.exe --directory '\\nas\photos\Serie' --state 'C:\Temp\serie.json' --dry-run
```

Les binaires Windows ne sont pas inclus ; les sources et la solution permettent de les construire avec la commande ci-dessus.

## Détection locale des visages

La détection est facultative. Dans WPF, **Détecter les visages** travaille sur le
dossier affiché. Le réglage **Détecter les visages avant l’analyse** ajoute cette
phase avant le premier appel Ollama.

```powershell
ImageCatalog.Cli --directory "D:\Photos" --faces-only
ImageCatalog.Cli --directory "D:\Photos" --faces-only --save-face-cache
ImageCatalog.Cli --directory "D:\Photos" --detect-faces --save-face-cache
```

`--faces-only` renvoie un bilan JSON sur stdout, avec rectangles, scores et
échecs par photographie. Il fonctionne sans Ollama. YuNet tourne localement sur
CPU, avec son modèle MIT fourni dans `Models/`. Les coordonnées se rapportent
à l’original orienté. Une détection compatible peut être relue dans le compagnon
XMP sans charger le modèle. Ajoutez `--save-face-cache` ou activez **Enregistrer les
régions de visage dans les XMP** dans WPF pour conserver les détections anonymes.
`--force-face-detection` relance l’inférence locale. La simulation peut relire le
cache et conserve les XMP intacts. En analyse complète, le cache demandé est
écrit avant le premier appel Ollama et reste disponible si Ollama échoue.
Voir les commandes de benchmark dans [FONCTIONNEMENT.md](FONCTIONNEMENT.md#détection-locale-des-visages).

Chaque résultat expose sa provenance et les identifiants de ses occurrences.
La réutilisation d’un résultat XMP conserve ses identifiants et ne réécrit pas le
compagnon, même avec la sauvegarde activée. Une nouvelle inférence attribue de
nouveaux identifiants sans déplacer les annotations nominatives existantes.
L’API permet d’extraire jusqu’à 64 portraits d’une même détection avec un seul
décodage de l’original. Voir les [mesures du cache
et des portraits](FONCTIONNEMENT.md#mesures-locales-du-cache-xmp-et-des-portraits).

Le diagnostic facultatif `--faces-only --face-diagnostics "D:\Diagnostic"`
crée des SVG contenant les rectangles sur des copies réduites. Les fichiers
existants sont conservés. Les résultats incluent les cinq points YuNet lorsque
leurs coordonnées sont valides. Les photos haute résolution restent soumises
au champ utile de l’entrée de 640 pixels. Les mesures de résolution et de
mémoire figurent dans [FONCTIONNEMENT.md](FONCTIONNEMENT.md#stabilisation-sur-les-originaux-haute-résolution).

Dans la barre d’outils WPF, **Afficher les visages détectés** affiche les
rectangles sur les miniatures définitives de la galerie et de la vue détaillée.
La bascule est activée par défaut et mémorise le choix de l’utilisateur.
Les tuiles visibles consultent la mémoire, le catalogue connecté puis les
XMP, sans inférence ni nouveau décodage. La consultation du catalogue est
indépendante de son activation pour les analyses. Avec cette activation,
**Détecter les visages** réutilise les résultats compatibles et enregistre
les détections et portraits manquants dans SQLite.

## Catalogue photographique SQLite

Le catalogue permanent est facultatif. Placez la base sur un disque local et
laissez vos originaux sur leur support habituel. Dans WPF, le menu **Catalogue**
permet de choisir ou de créer la base, d’indexer le dossier courant et
d’activer l’intégration à l’analyse. Les métadonnées et les portraits
indexés restent consultables quand le dossier d’origine est indisponible.

```powershell
ImageCatalog.Cli --catalog photos.imc --create-catalog
ImageCatalog.Cli --catalog photos.imc --storage-root "P:\Photos" --directory "P:\Photos\2026" --index-only --recursive
ImageCatalog.Cli --catalog photos.imc --directory "P:\2026" --index-only --import-face-cache
ImageCatalog.Cli --catalog photos.imc --directory "P:\2026" --index-only --detect-faces
ImageCatalog.Cli --catalog photos.imc --search "montagne neige"
ImageCatalog.Cli --catalog photos.imc --backup-catalog sauvegarde.imc
ImageCatalog.Cli --catalog restaure.imc --restore-catalog sauvegarde.imc
```

Les nouveaux catalogues utilisent l’extension `.imc` et le format SQLite v12.
Le CLI complète l’extension pour les nouvelles destinations de création,
de sauvegarde et de restauration. Les fichiers `.sqlite`, `.sqlite3` et
`.db` restent ouvrables sous leur nom d’origine. WPF valide le chemin
mémorisé avant de connecter le catalogue. Une connexion réussie active les
options de catalogue et de détection de visages proposées dans le menu.
Les choix manuels s’appliquent aux analyses suivantes dans la session.


L’indexation autonome fonctionne sans Ollama et n’écrit pas de XMP.
`--import-face-cache` réutilise les détections sans lancer YuNet.
`--refresh-index` relit les métadonnées même si la taille et la date du XMP
n’ont pas changé. Utilisez `--rebuild-catalog-search` pour reconstruire FTS5.
Les dossiers imbriqués réutilisent les identifiants déjà enregistrés.
La commande `--estimate-detection-cleanup` estime l’historique supprimable
avant l’action explicite `--prune-detections`. Une ouverture normale migre
les catalogues SQLite v1 à v11 vers le schéma v12 en conservant leurs données.
Les identifiants sont des UUID binaires de 16 octets en ordre réseau.
Le type déclaré SQLite `UUID_BLOB` a l’affinité BLOB. Les nouveaux identifiants
générés sont des UUIDv7 et les UUID existants conservent leurs octets.
Les associations à une photo entière suivent la version de son contenu.
Une association héritée sans occurrence reste consultable et demande une
confirmation explicite avant d’alimenter les recherches et le contexte Ollama.
Un cache XMP déjà remplacé reste historique lors de la réindexation.
L’import explicite permet de sélectionner à nouveau cette version.
Le [schéma](docs/catalogue-sqlite.md) et les
[mesures](FONCTIONNEMENT.md#mesures-locales) détaillent le stockage et la reprise.


## Espace Personnes

Ouvrez un catalogue, puis choisissez **Gérer les personnes** dans l’onglet **Accueil** du ruban. Le ruban de la
fenêtre Personnes regroupe les commandes d’identité, d’association et d’indexation.
Le répertoire affiche les portraits représentatifs, les noms et le nombre de
photos distinctes. La recherche inclut les alias. Sélectionnez les visages avec
Ctrl ou Maj pour les associer à une personne existante ou en créer une. Le
répertoire permet également le renommage, la fusion, la scission et la
réaffectation. Un clic droit sur une miniature ouvre les associations de cette
photo, y compris les confirmations portant sur la photo entière.

**Indexer les personnes du dossier** lance une détection locale avec suivi et
annulation. Le réglage **Détecter les visages pendant l’analyse** réutilise le
même indexeur avant la phase sémantique. Les modifications d’identité sont
enregistrées dans SQLite. Les portraits déjà stockés restent accessibles
lorsqu’un original se trouve sur un NAS indisponible.

Dans la fiche photo, le zoom et les barres de défilement aident à examiner les
visages. Les régions interactives apparaissent après vérification de l’aperçu
de l’original. La liste des régions permet de sélectionner un visage lorsque
des rectangles se chevauchent. Les miniatures NAS configurées sont utilisées
pour les photos de différentes racines.

## Infrastructure de reconnaissance faciale

L’infrastructure locale de reconnaissance inclut un adaptateur SFace facultatif.
R2a permet d’inspecter hors ligne les signatures du modèle fourni. Consultez la
[référence du modèle et la vérification hors ligne](ImageCatalog.FaceRecognition.SFace/Models/SOURCES.md).
Le diagnostic hors ligne R3a vérifie aussi la signature ONNX attendue sur le
runtime CPU. Le fichier officiel doit être fourni localement par le propriétaire.
Le diagnostic utilise le niveau ONNX Error par défaut. Ajouter `--warnings`
pour comparer les temps de création de session avec les avertissements natifs.

### Reconnaissance incrémentale

Indexer les détections avec `--index-only --detect-faces`, puis lancer une
passe distincte avec le modèle officiel fourni localement.

```bash
dotnet run --project ImageCatalog.Cli -c Release -- --catalog /chemin/photos.imc --recognize-faces /chemin/face_recognition_sface_2021dec.onnx
```

Le JSON distingue les représentations réutilisées, calculées, publiées et
refusées. Les représentations sont conservées dans le catalogue et ses
sauvegardes. Voir le [cycle R3b](docs/catalogue-sqlite.md#reconnaissance-incrémentale-r3b).

La reconnaissance est une commande autonome. Actualiser préalablement
l’index lorsque des fichiers ont changé. Les photos entièrement fraîches
n’entraînent aucun accès à l’original. Le rapport distingue ce cas des
originaux dont le stamp a été vérifié durant le passage.

### Similarité faciale sur un catalogue existant

Exécuter avec l’identité technique exacte de `RecognitionProvider` et
l’UUID d’une occurrence connue. La commande ouvre un catalogue v12 sans
le migrer et fonctionne avec les représentations déjà calculées.

```bash
dotnet run --project ImageCatalog.Cli -c Release -- --catalog photos.imc --similar-occurrence UUID --similarity-provider 'IDENTITÉ' --similarity-top 10
```

Le seuil facultatif `--similarity-minimum` filtre le score cosinus brut.
Le code 2 indique que l’occurrence cible est absente de l’instantané
exploitable. Les résultats incluent les références du catalogue et du
fournisseur. Voir la [sélection des identifiants et le protocole V1c](docs/catalogue-sqlite.md#recherche-exacte-r4a).

### Regroupement incrémental des personnes

Enregistrer une politique locale, avec l’identité exacte du fournisseur
enregistré. Les seuils de départ sont exploratoires.

```json
{
  "ProviderIdentity": "IDENTITÉ_TECHNIQUE",
  "AdmissionThreshold": 0.35,
  "ReliableReferenceThreshold": 0.40,
  "MinimumCandidateMargin": 0.02,
  "AllowNewPeopleWithoutReferences": false
}
```

```bash
dotnet run --project ImageCatalog.Cli -c Release -- --catalog photos.imc --group-people politique.json
```

Dans WPF, **Personnes → Traitements → Regrouper les personnes** utilise
le même fichier. Les ambiguïtés et les liens automatiques fragiles
sont indiqués dans la galerie de visages. La confiance de détection,
le cosinus brut et la validation humaine sont affichés séparément. Le
regroupement utilise les représentations existantes. [Politique et garanties](docs/catalogue-sqlite.md#regroupement-incrémental-r4b)

### Reconnaissance faciale sous Windows

Dans **Personnes → Traitements**, ouvrez **Paramètres de reconnaissance**
pour sélectionner le modèle ONNX SFace officiel présent sur votre disque.
Choisissez le périmètre et lancez **Reconnaissance complète** ou une étape
individuelle. **Regrouper les personnes** peut réutiliser les embeddings
existants même si le modèle est indisponible. [Protocole Windows et limites](docs/reconnaissance-wpf.md)

### Valider une identité

Sélectionnez une personne dans **Personnes → Visages**. La galerie propose
les portraits élargis, les visages SQLite et les photos complètes, avec
un cadrage et une taille indépendants. Le tri **À vérifier d’abord**
affiche en priorité les problèmes d’association. Double-cliquez sur une
occurrence pour retrouver sa région dans le visualiseur. Le portrait SQLite
reste disponible hors ligne pour une sélection unique lorsque le catalogue
le contient. Il peut aussi être préféré à un cadrage trop peu détaillé.
Les mentions « Historique » et « Validation humaine » peuvent coexister.
[Guide et validation Windows](docs/validation-identites.md)

### Examiner les ambiguïtés et gérer les identités

Dans **Personnes**, choisissez **Accueil → Visages ambigus**, puis sélectionnez
un visage et cliquez sur **Examiner les candidatures**. Cliquez sur un portrait
pour ouvrir l’occurrence exacte dans sa photo. Depuis une personne, **Visages
candidats** retrouve les comparaisons où elle figure. Un rejet exclut la
paire lors du prochain regroupement. Une confirmation crée un lien humain.

**Associer à une personne** traite en une fois une sélection de visages libres
et déjà attribués. Le filtre **Inconnues** retrouve les personnes masquées
volontairement. **Remettre à identifier** conserve leurs éventuels noms.
**Supprimer la personne** efface définitivement cette identité et ses
sources absorbées. Les photographies, visages, portraits et embeddings
restent disponibles. Pour simplement masquer la personne, utilisez
**Déclarer comme inconnue**. [Garanties et migration v11](docs/catalogue-sqlite.md#migration-011-et-compatibilité)

Après un rejet, la comparaison permet de confirmer manuellement un autre
candidat. **Corriger un rejet** retire un veto sans attribuer le visage.
Le fond blanc indique une décision humaine, le vert un lien solide documenté
et le gris bleuté une échelle indisponible. Les liens fragiles passent du
rouge au jaune-vert. Le libellé distingue les preuves à réexaminer.
[Échelle et protocole Windows](docs/validation-identites.md#lecture-des-portraits-associés)

Dans l’annuaire, sélectionnez une personne pour retrouver **Supprimer la
personne** dans **Outils de personne** ou en fin de menu contextuel.
Un clic droit sur un visage sélectionné conserve le groupe. La touche Menu
ou Maj+F10 donne également accès aux [actions contextuelles](docs/validation-identites.md#actions-contextuelles-et-examen-après-suppression).
Après une suppression, un examen manuel déjà commencé peut continuer
avec les candidats admissibles. L’écart historique conserve son sens initial.

Si aucun regroupement n’apparaît, dépliez **Dernier compte rendu du catalogue**
dans **Personnes** et copiez le texte avec Ctrl+A puis Ctrl+C.
[Interpréter les résultats de campagne](docs/reconnaissance-wpf.md#diagnostiquer-un-regroupement-sans-résultat)

Dans la fiche photo, le menu d’un lien permet de le modifier même si le
visage est hors de la page. **Afficher l’occurrence exacte** permet de le
retrouver. Une actualisation des commandes conserve le menu tant que sa
cible reste valide.

Pour les décisions différées, dépliez **Identités bloquantes** dans le
dernier compte rendu. Ce volet nominatif est distinct du résumé. Après une
déconnexion, utilisez **Copier le dernier compte rendu du catalogue** dans
le menu Catalogue de la fenêtre principale avant de vous reconnecter.
[Diagnostic pas à pas](docs/reconnaissance-wpf.md#protocole-windows-sur-le-catalogue-existant)

### Reconnaissance multi-ancrages R4c

Dans **Personnes → Traitements**, **Regrouper les personnes** utilise les
différentes apparences confirmées. **Réexaminer les liens** peut renforcer
un lien automatique existant ou signaler une correction à valider.
**Rechercher les rapprochements** compare les identités et propose une
prévisualisation de fusion. Aucune fusion ni réaffectation automatique.
Ces opérations utilisent le catalogue local, sans modèle ni originaux.

```sh
ImageCatalog.Cli --catalog photos.imc --group-people politique.json --group-action group
ImageCatalog.Cli --catalog photos.imc --group-people politique.json --group-action review
ImageCatalog.Cli --catalog photos.imc --group-people politique.json --group-action consolidate
```

La CLI porte sur tout le catalogue. Le paramètre facultatif `--group-action`
vaut `group` par défaut. Utiliser la [politique existante](docs/catalogue-sqlite.md#regroupement-incrémental-r4b).
[Choix de la stratégie, mesures et limites](docs/multi-ancrages.md).

## Exporter les personnes dans les XMP

Dans **Personnes → Traitements**, choisir le périmètre puis **Synchroniser les personnes dans les XMP**. La simulation est cochée à l’ouverture. Seules les confirmations humaines applicables sans conflit sont proposées par défaut. Vérifier le rapport avant de publier des noms dans les compagnons.

```powershell
dotnet run --project ImageCatalog.Cli -c Release -- --sync-people-xmp --catalog D:\Photos.imc --directory D:\Photos\2026 --recursive --dry-run
```

Retirer `--dry-run` pour écrire. Le [guide R6a](docs/synchronisation-identites-xmp.md) décrit les options, la confidentialité, les conflits de provenance et la reprise sans nouvelle reconnaissance.

Après une nouvelle détection, relancer la synchronisation avec le catalogue propriétaire pour réconcilier les anciennes régions nommées. Un XMP conforme au catalogue ne garantit pas une nouvelle vérification intégrale du contenu de la photo. Une écriture prévue déclenche le contrôle SHA-256 si le catalogue possède cette empreinte.

## Analyse référencée R6b

**Analyser ou reprendre** et **Forcer la réanalyse** utilisent R6b, même pour un paysage sans identité. En CLI, lancer `ImageCatalog.Cli --directory Photos` et ajouter `--force` pour recalculer. Les options `--aliases-only`, `--send-reference-names`, `--metadata-mode preserve`, `--keywords-mode merge` et `--no-collective` sont aussi disponibles sur ce parcours. Les mots-clés générés ne sont plus limités à huit.

Avec un catalogue actif, Analyser ou reprendre et Forcer la réanalyse vérifient les identités de chaque photo. Avant le premier appel Ollama, les références confirmées manquantes sont publiées dans le compagnon avec leurs identifiants IPTC et leurs régions MWG. Une simulation conserve les fichiers en l’état. Les conflits et les associations révoquées restent signalés.

Pour une photo ou un dossier, on peut encore utiliser `--analyze-references` pour produire puis réviser les textes, `--check-analysis-freshness` pour contrôler la sélection et `--resolve-people-references` pour actualiser les noms sans Ollama. Commencer sur une copie avec `--dry-run` pour les écritures. L’export IPTC explicite permet de relier plusieurs photographies. Voir le [guide et les mesures](docs/analyse-semantique-referencee.md).

Le diagnostic distingue la validité locale, la cohérence historique et la compatibilité avec la sélection. Par exemple, `--check-analysis-freshness photos --filter SelectionChanged` repère les analyses à recontextualiser. Une sélection différente peut conserver des résultats individuels valides.

### Récupérer les métadonnées sans Ollama

Simuler avec `ImageCatalog.Cli --restore-xmp Photos --dry-run`, puis retirer `--dry-run` pour compléter les compagnons. Dans WPF, utiliser **Métadonnées → Reconstituer les métadonnées XMP**. L'original reste en lecture seule.

L'analyse référencée enrichit par défaut les textes existants. Pour les préserver et fusionner les mots-clés, utiliser `ImageCatalog.Cli --analyze-references Photos --metadata-mode preserve --keywords-mode merge`. Le nom de fichier et des métadonnées peuvent désormais faire partie du contexte envoyé au serveur. Consulter les [sources, réglages et limites de confidentialité](docs/fusion-metadonnees-xmp.md).

Pour contrôler les sources sans Ollama, ajouter `--documentary` à `--check-analysis-freshness Photos`. Le contrôle rapide laisse la fraîcheur documentaire non vérifiée. Après une correction manuelle, simuler `ImageCatalog.Cli --analyze-references Photos --adopt-edits --title-mode preserve --dry-run` avant d'appliquer. Cette option suppose une ancienne publication vérifiable. Elle ne force pas l'écrasement d'un conflit. Voir le [rapport de consolidation](docs/consolidation-r6b.md).

### Compléter un compagnon après analyse

Sur une copie de la série, simuler puis compléter les champs absents, sans serveur Ollama ni catalogue.

```sh
ImageCatalog.Cli --restore-xmp Photos --restore-mode complete --dry-run
ImageCatalog.Cli --restore-xmp Photos --restore-mode complete
ImageCatalog.Cli --check-analysis-freshness Photos --documentary
```

Utiliser `--restore-mode reconstruct` pour réunir explicitement les mots-clés originaux et ceux du compagnon. Cette opération peut réintroduire des termes retirés à la main. Lire les [règles de récupération et de divulgation](docs/fusion-metadonnees-xmp.md) avant une nouvelle analyse. Dans WPF, cliquer sur l’erreur d’analyse ou sur **Dernière erreur** pour [consulter la pile et copier le diagnostic](docs/reconnaissance-wpf.md#consulter-une-exception).

Les légendes demandées à Ollama décrivent la scène visible sans répéter la date ni le matériel EXIF. En [analyse référencée](docs/analyse-semantique-referencee.md#légendes-et-noms-écrits-en-clair-par-le-modèle), Ollama indique les personnes entre crochets, par exemple `[IC_P1]`. En mode nominatif, les mentions sans crochets sont contrôlées avant la synthèse et lors de la révision. Les anciens textes libres restent inchangés. Le titre et la description lisibles affichent le nom actuel.

### Suivre Ollama et utiliser les identités établies

Les alias suffisent pour résoudre les noms localement. Sans préférence enregistrée, les noms sont transmis sur la boucle locale uniquement. Vérifiez **Analyse référencée nominative** dans les paramètres. En CLI, utilisez `--aliases-only` pour masquer les noms ou `--send-reference-names` pour autoriser leur transmission au serveur configuré, même distant.

Cliquez sur la barre de progression pour suivre les tentatives et comparer la réponse brute, les références validées et le rendu local et les champs retenus après fusion dans **Résultats XMP**. Le vert indique la fin effective, l’orange un résultat incomplet ou un avertissement. Consultez les [limites de confidentialité](docs/confidentialite-ollama.md) avant de copier un échange.

Les mots-clés suivent la même convention que le titre et la description. Par exemple, « portrait de [IC_F1] » conserve une référence à l’occurrence et « [Annecy] » devient « Annecy » si ce nom est absent du contexte. La synthèse reçoit les alias de sa portée. Le compagnon XMP publie les termes lisibles. Un renommage hors ligne actualise les termes introduits par l’analyse dont la valeur est encore intacte.

Dans le journal d’erreurs WPF, le détail copiable d’un échec Ollama inclut le texte de la demande de la tentative concernée et le texte reçu du modèle. Une interruption indique que la réponse est partielle. Ces textes utilisent les mêmes limites et le même masquage des secrets que la conversation. Les images encodées et les en-têtes HTTP en sont exclus.

Le paramètre WPF « Limite de réponse » et l’option CLI `--num-predict` règlent le nombre maximal de tokens générés par appel Ollama. La valeur initiale est 2048. Une valeur positive fixe le plafond et -1 demande à Ollama de générer sans plafond de sortie explicite. La fenêtre de contexte, les délais et les limites de réception du client restent applicables. La valeur est capturée au démarrage et participe à la clé de reprise.

Dans WPF, la consigne additionnelle appartient au dossier affiché. Elle est lue depuis `prompt.md` et ses modifications sont enregistrées en UTF-8 au lancement d’une analyse ou réanalyse, au changement de dossier et à la fermeture. Un dossier sans fichier présente une consigne vide. Effacer une consigne existante enregistre un fichier vide.
