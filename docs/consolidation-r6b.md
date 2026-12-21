# R6b — Consolidation de la fusion documentaire

## Utilisation

```sh
ImageCatalog.Cli --check-analysis-freshness Photos
ImageCatalog.Cli --check-analysis-freshness Photos --documentary --filter DocumentaryStale
ImageCatalog.Cli --analyze-references Photos --adopt-edits --title-mode preserve --dry-run
ImageCatalog.Cli --analyze-references Photos --restore-mode complete --metadata-mode preserve --keywords-mode preserve
```

Le contrôle rapide signale Unchecked. Le contrôle documentaire relit les profils et compare le contexte recalculé avec la politique demandée. Utiliser les mêmes réglages que pour l'analyse. Filtres complémentaires disponibles en CLI et dans l'état des analyses WPF.

| Filtre | Interprétation |
|---|---|
| DocumentaryStale | Indices ou mode collectif modifiés |
| Unchecked | Pas de comparaison documentaire |
| Rename | Résolution des références nécessaire |
| Publish | Politique de sortie différente ou complément potentiel, sous réserve de la comparaison finale |
| Inference | Dépendances locales ou de révision à recalculer |

Conserver les diagnostics séparés. Une ligne peut nécessiter plusieurs actions. Un conflit éditorial bloque la résolution hors ligne. Une ancienne source sans clé reste indéterminée. La comparaison ne distingue pas chaque contribution géographique, textuelle ou technique et ne vérifie pas le digest du modèle installé.

## Audit et décisions

1. **T1** La récupération excluait les champs éditoriaux en analyse. La capture prépare désormais le plan de fusion en mémoire. Le rédacteur réapplique ce plan dans son remplacement unique. Preserve limite l'IA et Complete peut récupérer un champ original absent. Une analyse existante protège ses champs. Une transition vers Complete fige les textes déjà renseignés par Enrich.
2. **T2** Les détails IPTC intégrés sont lus après consolidation. Une URI durable compatible autorise une référence non localisée. Les noms seuls restent des annotations. Aucune région MWG tierce ne sert de détection. Le groupe humain déjà publié reste prioritaire. L'export R6a ne permet pas de reconstituer à lui seul tous les degrés de confirmation SQLite.
3. **T3** Le blocage global des groupes GPS partiels cède la place à une comparaison des composantes communes normalisées par GpsMetadata. Les tolérances de comparaison sont de 0,000001 degré et 0,01 m. Un désaccord, une valeur inexploitable ou l'absence de composante commune empêchent l'assemblage. Les propriétés présentes conservent leur représentation initiale. La sélection partielle du groupe source reste prudente.
4. **T4** JPEG et JPEG long utilisent APP1 et le parseur TIFF, PNG utilise eXIf. Lorsque la liste est vide, le profil EXIF exposé par Magick.NET est analysé avec le même parseur, y compris pour GIF et BMP. Pour ces deux derniers formats, seules les dimensions sont systématiquement attendues. La disponibilité des profils EXIF, XMP et IPTC dépend du décodeur. Pas de nouveau format, de copie générale des MakerNotes ni d'inférence de date. Voir la [table des correspondances](fusion-metadonnees-xmp.md).
5. **T5** Le rapprochement IPTC reconstruisait dc:subject à partir de chaînes. La fusion travaille maintenant sur une copie du sac RDF et ajoute les éléments manquants avec leurs attributs. Les structures non fusionnables restent protégées. Les alternatives multilingues et les séquences ordonnées ne sont pas assimilées à des sacs.
6. **T6** L'option adopt-edits vérifie la provenance privée contre le rendu antérieur reconstruit avant de promouvoir les seuls champs corrigés. Un changement simultané de nom empêchant de retrouver l'ancien rendu provoque un refus prudent. Le mode forcé ne donne aucun droit d'adoption. L'observation initiale inclut la correction et les contrôles suivants refusent une nouvelle divergence. Les empreintes détectent les incohérences, sans constituer des signatures authentifiées.
7. **T7** Chaque observation de feuille inclut un objet documentary filtré avant transmission. Les documents strictement identiques dans un lot sont représentés une fois, avec sameDocumentaryAs pour les suivants. Les synthèses supérieures reçoivent les réductions validées. Les noms connus et identifiants sont masqués, sans garantie d'anonymisation des pixels et textes libres.
8. **T8** Le contrôle rapide reste disponible. Le contrôle complet compare la clé de contexte et les choix de sortie, sans appel HTTP. Une divergence documentaire peut affecter le reste de la série. Ce diagnostic conservateur ne prédit pas le nombre exact d'appels.
9. **T9** OriginalTerms, ExternalTerms, Keywords, Generated et Suppressed représentent respectivement le profil original, la base externe observée, les termes éditoriaux, les contributions IA et les disparitions de termes générés. Les appartenances peuvent se recouper. La comparaison ignore casse et espaces périphériques et normalise en NFC. Une proposition IA retirée ne revient pas au simple rejeu. Une reconstitution explicite peut réimporter un terme de l'original. Les anciens registres ne permettent pas de prouver l'auteur d'une modification passée.
10. **T10** Le protocole et les résultats comparatifs figurent ci-dessous. Le stockage JSON et le schéma SQLite restent inchangés.
11. **T11** La campagne conserve jusqu'à 512 observations de compagnons de 64 Kio au plus chacune pour réutiliser le résultat du parseur lorsque chemin, timbre, configuration et octets sont identiques. Une absence de changement sans récupération en attente évite le rédacteur. Une écriture utilise les octets observés et conserve la vérification avant remplacement. Les différentes barrières de contrôle restent actives.
12. **T12** Les en-têtes sont partagés sur une campagne. Sans récupération ni sources EXIF, IPTC ou XMP embarquées, la lecture documentaire peut être évitée. Le décodage de l'aperçu reste séparé, car la décision de réutilisation précède le besoin de pixels. Aucun nouveau cache persistant. Les compteurs Header mesurent les opérations du flux, Ping et les profils. Les durées en ticks utilisent Stopwatch.Frequency. La phase profils inclut la conversion des propriétés. Les octets de l'aperçu et le trafic physique SMB ne sont pas mesurés.

Références de correspondance consultées : [Adobe XMP EXIF](https://developer.adobe.com/xmp/docs/xmp-namespaces/exif/), [CIPA DC-X010 §8](https://cipa.jp/std/documents/e/DC-X010-2017.pdf#page=23) et [IPTC Photo Metadata 2025.1](https://www.iptc.org/std/photometadata/specification/IPTC-PhotoMetadata-2025.1.html). Les tolérances relèvent du choix applicatif.

## Exemple vérifié

Le scénario Tournette d'EnrichmentTests part d'un JPEG synthétique avec date de capture, boîtier, exposition et ville. Le compagnon déjà documenté porte « Tournette avec Élise Marty », Hike, lac et montagnes, une séquence privée, une note et un réglage de développement. La fusion conserve ces derniers éléments et complète la technique. Le contexte de feuille inclut notamment Tournette, le classement, la date et les indices éditoriaux filtrés. Le transport simulé répond « Randonnée sur la Tournette » pour le contexte collectif. La révision désigne le visage par un pointeur local qualifié, converti en cible persistante puis résolu en « Portrait d'Élise Marty pendant une randonnée sur la Tournette. » Le rejeu n'ajoute aucun appel aux trois requêtes initiales. Le renommage en Paul reste local.

Le nouveau scénario embedded-only commence sans compagnon. Le JPEG contient le titre Tournette, une URI IPTC, un terme parc qualifié, Annecy en IPTC et une position GPS. Le transport reçoit le titre et IC_P1 dans le lot sans le nom ni l'URI. Après publication avec Preserve, le titre original, Annecy et l'attribut du terme parc subsistent. Le rejeu conserve les octets. La latitude 45,30N réécrite en 45.5 permet le complément de longitude. Une latitude de 46 provoque un conflit. Un terme manuel rend la documentation obsolète. La correction « Tournette corrigée » est d'abord protégée puis explicitement adoptée.

Tests indépendants avec ExifTool 13.25 sur images de laboratoire. JPEG et PNG dérivé exposent Sony, DSC, ISO 250, latitude 45.81234 et largeur 640 dans les compagnons. La date JPEG conserve .321+02:00 et le SHA-256 du JPEG est inchangé. Les copies BMP et GIF exposent la largeur et signalent l'absence de balises EXIF exploitables. Ces résultats ne garantissent pas la récupération de profils supprimés par un transcodeur.

## Mesures comparatives

A désigne 1e2bdd9, B désigne b0f5cc9 et C désigne cette consolidation. Les trois versions utilisent le même SDK .NET 10 et le même disque Linux. Le test Release lance un processus par taille, avec cinq passages successifs, sans compilation simultanée. Le chronomètre interne exclut le lancement du processus et la création des JPEG 800 × 400. La première analyse part sans résultat réutilisable. Les données de dix photos incluent des projections. Le rejeu et la résolution à chaud suivent dans le même processus. Le cache du système d'exploitation n'est pas purgé. Il ne s'agit pas de mesures de disque froid. Les temps utilisent les transports simulés du dépôt et de véritables publications et checkpoints.

Médiane [minimum–maximum] puis écart type de population, en millisecondes.

| Version | Photos | Analyse | Rejeu | Résolution |
|---|---:|---:|---:|---:|
| A | 1 | 569 [473–787] ±123 | 20 [16–31] ±5 | 9 [7–12] ±2 |
| A | 10 | 926 [698–1238] ±183 | 83 [73–103] ±10 | 40 [34–51] ±7 |
| A | 100 | 4559 [4005–5686] ±558 | 601 [528–874] ±120 | 297 [249–339] ±35 |
| A | 500 | 22562 [20785–24048] ±1137 | 1811 [1628–3229] ±591 | 930 [856–1198] ±124 |
| B | 1 | 715 [635–977] ±125 | 25 [21–28] ±2 | 10 [8–12] ±1 |
| B | 10 | 1054 [848–1363] ±165 | 159 [107–244] ±47 | 52 [44–75] ±12 |
| B | 100 | 5379 [4827–5728] ±310 | 854 [796–1227] ±159 | 277 [252–343] ±31 |
| B | 500 | 26179 [24241–30433] ±2066 | 2312 [2248–2702] ±163 | 1118 [1016–1181] ±61 |
| C | 1 | 640 [586–670] ±37 | 15 [14–17] ±1 | 13 [12–15] ±1 |
| C | 10 | 832 [713–892] ±59 | 46 [38–46] ±3 | 40 [39–47] ±3 |
| C | 100 | 4531 [4166–5526] ±455 | 414 [382–658] ±103 | 488 [430–667] ±94 |
| C | 500 | 22119 [21550–23690] ±730 | 1471 [1285–1616] ±132 | 1015 [934–1059] ±42 |

La comparaison à hôte constant ne reproduit pas le doublement suggéré par les passages historiques de 12 455 et 24 699 ms. B ajoute environ 16 % à la médiane A sur 500 photos. Les checkpoints passent de 789 049 024 à 845 861 524 octets cumulés et de 8 064 à 9 186 ms. Les vérifications passent de 2 729 à 3 350 ms et la capture de 248 à 583 ms. Ces phases peuvent se recouvrir et ne sont pas additives.

C ramène la médiane de l'analyse à 22 119 ms et celle du rejeu à 1 471 ms, soit environ 15,5 % et 36,4 % de moins que B. Ce résultat local ne permet pas de prédire une accélération sur NAS. Les 847 336 993 octets de JSON cumulés et les 8 953 ms de checkpoints en analyse restent significatifs. Le format complet est maintenu.

Sur le rejeu C de 500 images, le contrôle lit 2 000 compagnons contre 3 000 pour B, soit 5 964 000 octets contre 8 784 000. Les quatre lectures par photo couvrent capture, vérification avant la phase d'écriture, observation au moment de publier et contrôle final de série. Descendre à une ou deux lectures demanderait de revoir ces barrières. La comparaison exacte évite 1 500 nouvelles interprétations de documents. La phase de publication passe de 791 à 263 ms. Les 500 en-têtes coûtent 147 ms en médiane avec 500 Ping, 500 lectures EXIF natives, 1 500 accès aux profils, 16 500 lectures de flux, 6 500 déplacements et 1 485 500 octets logiques. Le contexte total représente 19 000 octets. Aucun décodage, appel HTTP ou remplacement au rejeu. Un checkpoint de 223 octets demeure.

### Corpus documentaire riche

Mesure complémentaire sur C, une passe par taille, CLI Release en processus distincts avec démarrage inclus. Ces valeurs ne sont donc pas directement comparables au chronomètre interne précédent. JPEG synthétiques avec EXIF, GPS, titre XMP, droits et mots-clés IPTC. Les compagnons de départ contiennent une identité externe synthétique stable. La CLI complète puis rejoue la récupération avant la première analyse. Transport HTTP local simulé et fichiers réels. Modification du seul nom IPTC sur toute la série, puis de la ville sur une photographie, passage à Preserve pour le titre, puis désactivation du collectif. L'indexation mesure un rattrapage explicite sur un catalogue local neuf, hors création. Durées en millisecondes.

| Photos | Complément | Rejeu du complément | Analyse | Rejeu | Renommage | Ville | Politique | Sans collectif | Indexation |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 623 | 801 | 1174 | 1323 | 709 | 1538 | 1158 | 1319 | 657 |
| 10 | 923 | 752 | 1985 | 923 | 581 | 1292 | 1068 | 1296 | 754 |
| 100 | 975 | 907 | 8370 | 1417 | 1446 | 3811 | 2889 | 5001 | 2441 |
| 500 | 4379 | 3100 | 36597 | 7322 | 6719 | 22679 | 23839 | 35359 | 10142 |

Sur 500 photos, les phases ci-dessous indiquent les appels individuels, collectifs et de révision, hors surcoût de transport. Les métriques de lecture détaillées concernent le parcours d'analyse et ne couvrent pas tous les modes autonomes.

| Phase | Analyses | Lots | Révisions | Décodages | Ping | Lectures XMP | Octets XMP lus | Publications | Checkpoints | Octets JSON |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| first | 500 | 28 | 500 | 500 | 500 | 7000 | 18816000 | 500 | 1529 | 956316096 |
| replay | 0 | 0 | 0 | 0 | 500 | 2000 | 9018000 | 0 | 1 | 223 |
| local | 1 | 28 | 1 | 1 | 500 | 6002 | 27027034 | 500 | 531 | 482960273 |
| policy | 0 | 0 | 0 | 0 | 500 | 4500 | 20286268 | 500 | 501 | 457213078 |
| series | 0 | 0 | 500 | 0 | 500 | 5500 | 24808272 | 500 | 1002 | 885596026 |

Le changement d'une ville laisse 499 observations réutilisables. Les 28 lots sont refaits et la provenance collective est republiée sur les 500 fichiers, même lorsque le texte simulé reste identique. Un changement de politique seul repasse par les publications sans requête IA. Le rejeu documentaire reste sensiblement plus coûteux que sur les images simples. Le volume des métadonnées et les lectures répétées demeurent des points à surveiller. Le maximum RSS cumulé observé parmi les processus enfants est de 238.2 Mio. Une seule passe riche ne donne aucune dispersion fiable.

Pour les essais Windows, NAS et Ollama, suivre le [protocole complémentaire](fusion-metadonnees-xmp.md#contrôles-locaux-et-protocole-complémentaire). Inclure les deux niveaux de diagnostic, la correction avant et pendant traitement, la transition Preserve puis Enrich et les métriques SMB à cache froid et chaud. Ne pas interpréter le transport simulé comme une validation de qualité rédactionnelle.

## Audit complémentaire U1 à U8 depuis 6fe542e

| Point | Constat et décision | Contrôle |
|---|---|---|
| U1 confirmé | La seule présence d’Analysis bloquait des lacunes. Vérification du rendu antérieur avant fusion et actualisation des champs fixes dans la publication unique. | Récupération tardive en Preserve, fraîcheur, rejeu identique, anciennes publications v2. |
| U2 confirmé | Generated pouvait confondre suggestion et propriété. Introduced distingue les ajouts, sans suppression destructive en fusion. | Origines communes, ajout externe et retrait manuel d’une proposition. |
| U3 confirmé | Plusieurs chemins ne normalisaient pas pareil. TermKey unifie les comparaisons sans assimiler les graphies non accentuées. | NFC/NFD, casse, espaces, RDF qualifié, changements de politique. |
| U4 confirmé | Un accord sur l’altitude ne suffit pas à valider un axe. Contrôle séparé des composantes puis conservation du groupe en conflit. | ExifTool, latitude et longitude isolées, altitude négative, sélection, limites et deuxième passage. |
| U5 confirmé | Le chemin seul ne garantissait pas la version de l’en-tête. Extraction partagée par timbre, vérifiée après lecture. | Huit captures concurrentes, changement pendant et après lecture et désactivation de l’extraction. |
| U6 confirmé pour les valeurs récupérées | La projection locale pouvait faire passer une valeur embarquée pour un apport externe. Marquage par valeur et filtrage avant constitution du contexte. | Corps HTTP des trois phases sur transport simulé, origines désactivées et séparées, catégorie lieu, terme commun. |
| U7 maintenu | Les états collectifs conservateurs ne prouvent pas la nécessité de refaire chaque observation. | Aucune nouvelle heuristique. L’invalidation fine des lots reste reportée. |
| U8 confirmé | La conversion en message perdait la pile. Capture locale avant traduction et conservation des échecs parallèles. | Exceptions imbriquées, concurrence, Data illisible, masquage, annulation et test de fenêtre compilé. |

Voir les [exemples de provenance](fusion-metadonnees-xmp.md#compléter-une-analyse-existante), le [contrat des sources](analyse-semantique-referencee.md#provenance-et-contexte-transmis-à-ollama) et le [protocole WPF](reconnaissance-wpf.md#consulter-une-exception). Les données synthétiques et réponses programmées contrôlent le protocole et les fichiers produits. Elles ne mesurent pas la qualité de rédaction.

### Reproduire les contrôles

Depuis la racine après compilation Debug et Release, avec Python 3, ImageMagick et ExifTool dans le PATH, exécuter les commandes suivantes. La variable EXIFTOOL peut aussi désigner l’exécutable.

```sh
python3 tools/verify-gps-recovery.py
python3 tools/verify-reference-recovery.py
dotnet ImageCatalog.Tests/bin/Release/net10.0/ImageCatalog.Tests.dll --benchmark-references 500
```

Sur un poste avec Ollama et un NAS, utiliser des copies séparées d’une même série sur disque et sur partage. Relever les empreintes des JPEG avant et après. Conserver les rapports JSON et chronométrer les commandes à froid puis à chaud.

```powershell
ollama pull qwen3.5:4b
$photos = '\\nas\photos\TestR6b'
ImageCatalog.Cli --restore-xmp $photos --restore-mode complete --dry-run
ImageCatalog.Cli --restore-xmp $photos --restore-mode complete
ImageCatalog.Cli --analyze-references $photos --model qwen3.5:4b --ollama-url http://localhost:11434/
ImageCatalog.Cli --check-analysis-freshness $photos --documentary
ImageCatalog.Cli --resolve-people-references $photos
```

Répéter la commande d’analyse sans modification, puis modifier une seule ville et comparer les appels, lectures, publications et durées. Sur une copie de la série de la Tournette, contrôler manuellement les formulations et les visages cités. Changer ensuite seulement le nom associé à une URI stable et vérifier la résolution hors ligne avec le serveur arrêté. Ne pas envoyer de photos personnelles à un serveur non approuvé.

### Mesures U sur images simples

Même banc Release sous Linux avec HTTP simulé, cinq processus par taille. Médianes en millisecondes. Les colonnes indiquent 6fe542e puis cette correction.

| Photos | Analyse | Rejeu | Résolution |
|---:|---:|---:|---:|
| 1 | 640 → 665 | 15 → 16 | 13 → 12 |
| 10 | 832 → 860 | 46 → 59 | 40 → 44 |
| 100 | 4 531 → 4 732 | 414 → 414 | 488 → 420 |
| 500 | 22 119 → 22 302 | 1 471 → 1 438 | 1 015 → 1 015 |

À 500 photos, les intervalles observés sont 21 402–24 526, 1 305–1 774 et 972–1 193 ms. Le décalage d’analyse de +0,83 % reste dans la dispersion. À 10 photos, le rejeu varie de 45 à 198 ms. Ces mesures globales n’isolent pas le coût CPU de chaque comparaison. Les cinq rejeux de 500 conservent 500 extractions de profils, 2 000 lectures de compagnons, zéro appel HTTP, zéro décodage et zéro écriture XMP. Les octets XMP lus passent de 5 964 000 à 6 038 000, soit 37 octets supplémentaires par compagnon et par lecture pour la provenance sur ce corpus. Le checkpoint du rejeu reste à 223 octets. Pas de modification des checkpoints ni des barrières de publication.

Sur des copies de deux anciens lots de test conservant le timbre des JPEG, le retrait volontaire de PixelXDimension suivi d’une récupération restaure la dimension. Une seconde récupération et la résolution hors ligne gardent le même SHA-256 du compagnon. Une copie sans conservation du timbre déclenche bien le refus pour détection périmée.

Le scénario CLI de reprise injecte ensuite un terme externe, une variante Unicode décomposée et la suppression d’un apport généré. Il traverse Preserve → Merge → Complete → Merge → Replace → Merge. Le dernier passage révélait un faux conflit après publication. Le contexte conservait les termes masqués par le remplacement pendant une observation de trop. La liste antérieure reste désormais une dépendance uniquement tant que Replace est maintenu. La protection de concurrence reste active.

Les cinq passages simples ci-dessus précèdent les derniers ajustements de rédaction, de remplacement des noms en clair et de transition Replace → Merge. Les tests de rédaction vérifient les consignes dans les requêtes. Le transport renvoie aussi volontairement un nom littéral dans le titre avant un changement de nom hors ligne. La résolution doit suivre la même URI sans requête supplémentaire.

### Contrôle du code final

Après redémarrage de l’environnement, cinq passages Release supplémentaires sur 500 photos simples donnent 24 117 ms pour l’analyse (21 775–27 032), 1 758 ms au rejeu (1 388–1 834) et 1 060 ms pour la résolution (1 009–1 252). Les médianes dépassent la référence 6fe542e de 9,0 %, 19,5 % et 4,4 %. Les cinq rejeux conservent 2 000 lectures de compagnons, zéro appel HTTP, zéro décodage et zéro publication. Les médianes de capture, vérification et publication au rejeu passent respectivement de 622 à 765, de 405 à 469 et de 263 à 312 ms. Ces phases ne sont pas additives. Le temps des en-têtes passe de 147 à 172 ms. Le ralentissement est mesurable sur ces passages. La dispersion et le changement d’environnement empêchent de l’attribuer à une opération isolée. Surveiller ce coût sur le poste cible avant toute optimisation.

Sur 100 photos riches synthétiques avec EXIF, IPTC, XMP et identités, une passe CLI donne 1 072 ms pour la récupération, 769 ms pour sa répétition sans écriture, 6 304 ms pour l’analyse, 1 348 ms au rejeu et 1 268 ms pour le renommage hors ligne. La série précédente donnait respectivement 975, 907, 8 370, 1 417 et 1 446 ms. Le rejeu ne recalcule et ne republie rien. Après modification d’une ville, une seule image est redécodée, mais sept synthèses et cent publications restent nécessaires dans ce cas. Une passe ne suffit pas pour conclure à un gain.

Debug et Release, 1 297 vérifications moteur et 525 vérifications WPF portables par configuration, compilation des tests natifs et publications CLI linux-x64, CLI win-x64 et WPF win-x64. Contrôles ExifTool 13.25 et scripts Python réussis. L’exécution native, le NAS et le modèle réel restent à vérifier.
