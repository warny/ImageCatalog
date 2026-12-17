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
