# Enrichir une photographie déjà documentée

## Diagnostic et périmètre

L'ancien lecteur de consultation savait afficher des EXIF présents dans le JPEG. Cela ne les copiait pas dans le compagnon. Le rédacteur de texte classique écrivait essentiellement les deux valeurs par défaut et les mots-clés. Il pouvait remplacer une valeur éditoriale existante et reconstruire une forme RDF non reconnue. Le parcours référencé refusait même le premier enrichissement d'un texte externe. Les profils IPTC et XMP embarqués n'alimentaient pas systématiquement ce parcours. L'absence d'une propriété dans le fichier voisin ne prouve donc aucune perte dans l'original.

On peut recopier une valeur encore disponible, y compris depuis une sauvegarde par une intervention séparée. Une ancienne légende écrasée et absente de toutes les sources, un lieu inconnu ou un fuseau manquant ne sont pas récupérables par ce mécanisme. Conserver les sauvegardes. Une suggestion du modèle ne constitue jamais une réparation EXIF.

## Reconstitution locale

Exemples pour un exécutable publié, sans catalogue ni Ollama.

```sh
ImageCatalog.Cli --restore-xmp Photos --recursive --dry-run
ImageCatalog.Cli --restore-xmp Photos --restore-mode complete
ImageCatalog.Cli --restore-xmp Photos/image.jpg --restore-mode repair-technical --property '{http://ns.adobe.com/tiff/1.0/}Model'
ImageCatalog.Cli --restore-xmp Photos --restore-mode reconstruct --naming append
```

Utiliser la convention existante (stem pour image.xmp ou append pour image.jpg.xmp). Pour restreindre les propriétés, séparer les noms développés par des points-virgules dans un même argument protégé. Examiner les divergences et les éléments non transférés dans la simulation avant toute réparation. La simulation décrit les changements prévus sans écrire le compagnon.

* **Complete** crée ou complète les propriétés absentes. Une propriété déjà présente reste prioritaire, même si sa valeur semble erronée.
* **RepairTechnical** autorise le remplacement d'une liste fermée de champs de prise de vue et dimensions. Il exclut notamment les dates, l'orientation, le GPS et les textes. Restreindre la sélection si une correction volontaire doit survivre.
* **Reconstruct** complète et réunit aussi les mots-clés. Aucun effacement global. Un XML illisible doit être mis à l'abri et examiné séparément.
* **Preserve** désactive l'import technique pendant l'analyse.

Dans WPF, ouvrir Métadonnées puis Reconstituer les métadonnées XMP. Choisir la sélection (Ctrl ou Maj), le dossier ou la récursion, le mode et la simulation. Le traitement utilise le lecteur commun en arrière-plan. Contrôler le compte rendu et l'actualisation du catalogue actif après une écriture réelle.

## Correspondances et arbitrages

OriginalMetadata utilise Ping de Magick.NET pour les dimensions et profils de la première image, JpegExifReader et le lecteur PNG pour les balises TIFF, AddExif et GpsMetadata pour les valeurs normalisées. Les capacités varient avec le décodeur.

| Source | Destination privilégiée |
|---|---|
| Dimensions, fabricant, modèle, orientation, logiciel, résolution | tiff:ImageWidth, ImageLength, Make, Model, Orientation, Software, XResolution, YResolution, ResolutionUnit et exif:PixelXDimension, PixelYDimension |
| Prise de vue | exif:DateTimeOriginal, DateTimeDigitized, ExposureTime, FNumber, FocalLength, ISOSpeedRatings (Seq), ExposureBiasValue, ExposureProgram, MeteringMode, ExposureMode, WhiteBalance et aux:Lens |
| Horodatage IFD0, auteur, droits | xmp:ModifyDate, dc:creator (Seq), dc:rights (Alt) |
| GPS exploitable | exif:GPSLatitude, GPSLongitude, GPSAltitude et GPSAltitudeRef selon disponibilité |
| IPTC Title, Caption, Keyword, Byline, CopyrightNotice | dc:title, description, subject, creator, rights |
| IPTC City, Country, ProvinceState, Source, Credit, Headline, SpecialInstructions | photoshop:City, Country, State, Source, Credit, Headline, Instructions |
| XMP embarqué | Propriétés du sujet principal, y compris structures autonomes et espaces de noms inconnus |

Pour préparer une valeur absente, priorité au relevé technique EXIF pour les champs réparables, les dates de capture, l'orientation et le groupe GPS. Le XMP embarqué fournit notamment les valeurs éditoriales et IPTC complète les lacunes avec réunion des mots-clés. Les fractions et décalages horaires sont repris lorsqu'ils sont lisibles. Les composantes GPS communes doivent être compatibles avant tout complément. Pas de copie brute de MakerNotes, numéros de série EXIF, miniatures, profils binaires ou graphe RDF nommé. Les propriétés privées ImageCatalog embarquées et les références nodeID sont écartées. Les tags propriétaires non mappés peuvent manquer sans diagnostic individuel. Le rapport ne constitue pas un inventaire exhaustif du fichier.

XmpMerge identifie les propriétés par URI et nom local. Il sait compléter, remplacer explicitement, modifier la langue x-default d'un Alt et réunir les termes d'un Bag (comparaison Unicode NFC, espaces de bord et casse). Il conserve les traductions, l'ordre des séquences et les structures étrangères sans promettre une sérialisation identique octet par octet. Il refuse les remplacements ambigus. Les régions et identités restent sous la responsabilité de R6a. Une récupération active projette les données embarquées avant analyse. Un groupe humain déjà présent est protégé. Un registre valide permet désormais de compléter des lacunes après analyse.

## Analyse et reprise

```sh
ImageCatalog.Cli --analyze-references Photos --metadata-mode enrich --title-mode preserve --description-mode enrich --keywords-mode merge --folder-depth 1
ImageCatalog.Cli --analyze-references Photos --restore-mode preserve --no-filename --no-collective
ImageCatalog.Cli --resolve-people-references Photos
ImageCatalog.Cli --check-analysis-freshness Photos
```

Les réglages WPF sont capturés au démarrage. Par défaut le titre et la description sont enrichis, les mots-clés réunis et la technique complétée. Preserve fige le champ, Complete cible les lacunes, Enrich confie au modèle la reformulation avec contexte, Replace autorise une substitution (y compris de la liste complète pour les mots-clés). Pour les textes, Enrich et Replace autorisent tous deux la réécriture de x-default. La fidélité de la reformulation dépend du modèle. Choisir Preserve pour une légende intangible. Une divergence externe bloque la réécriture même forcée, sauf adoption explicite et vérifiée.

Le contexte JSON associe textes sources, mots-clés manuels, informations de prise de vue, lieux nommés, titre IPTC et indices de classement. Le nom sans extension est inclus par défaut, zéro à cinq parents sur demande. Ni chemin complet ni coordonnées GPS brutes dans cette sélection. Les noms connus et les identifiants sont masqués dans les indices documentaires. Une projection séparée peut communiquer les noms sur option explicite. Les homonymes ne sont pas devinés. Les références du modèle utilisent des alias locaux et les chaînes JSON collectives sont contrôlées après décodage. Des noms inconnus en texte libre, des indices géographiques et les pixels peuvent identifier des personnes. Désactiver les sources sensibles et protéger les fichiers, journaux et checkpoints locaux. Le masquage ne rend pas les images anonymes.

L'extension facultative de Analysis v2 conserve la base éditoriale, la politique, les termes générés et les masquages pour éviter de réinjecter la production comme nouvelle source. La clé du contexte consommé rejoint le checkpoint référencé v2. Une modification utile invalide l'observation concernée et ses dérivés. Un renommage compatible se résout localement. Un simple changement de politique de sortie peut réutiliser les réponses. Les anciennes projections restent résolubles hors ligne, une nouvelle analyse peut être nécessaire faute de clé documentaire. Le contrôle hors ligne de fraîcheur visuelle ne remplace pas la relecture documentaire.

Le même remplacement atomique publie technique, texte et provenance par photo. Après publication la campagne vérifie aussi la clé éditoriale attendue, indépendante du rendu nominatif. Un autre résultat valide mais différent interrompt la campagne. Il n'y a pas de transaction de dossier ni de verrou universel contre un éditeur extérieur. Les timbres ne détectent pas toutes les substitutions à taille et date constantes.

## Exemple reproductible

EnrichmentTests utilise une image synthétique nommée « 20090719 - rando tournette - 001.jpg ». Le JPEG porte Camera, 1/200 s, 19 juillet 2009 à 12 h 34 min 56 s, Annecy et une propriété privée Custom. Une première simulation sans compagnon ne crée rien. Complete récupère ces valeurs. Le test ajoute ensuite un modèle corrigé, « Tournette avec Élise Marty », la traduction Hike, « lac et montagnes », le mot-clé lac, une note 4, un réglage Camera Raw et une séquence privée. Complete conserve la correction. Une réparation ciblée restitue Camera.

Avec l'identité publiée, le modèle simulé reçoit notamment « Tournette avec [personne] », la date, le nom sans extension, lac et montagnes. Il propose « Randonnée sur la Tournette » et « Portrait de <ptr type="face" target="#IC_F1"/> pendant une randonnée sur la Tournette. » L'alias devient une référence persistante locale. Le rendu donne « Portrait d'Élise Marty pendant une randonnée sur la Tournette. » Le renommage en Paul permet une résolution sans inférence. Les autres langues, la note, les réglages, les structures privées et le terme lac survivent à la fusion. L'élision française devant une voyelle reste limitée. Ce scénario vérifie le transport et la publication, sans évaluer la qualité visuelle du modèle.

## Contrôles locaux et protocole complémentaire

ExifTool 13.25, lecture indépendante avec `exiftool -n -s -G1 image.jpg image.xmp` sur JPEG synthétique. Le compagnon expose Sony, DSC, Optique, ISO 250, 1/250 s, f/4, 35 mm, 2009:07:19 12:34:56.321+02:00, latitude 45,81234, longitude 6,27345, altitude 1 300 m, Annecy, La Tournette, Photographe, Copyright, note 4 et Lac. SHA-256 du JPEG identique. Ce contrôle a conduit à qualifier explicitement les noms XML pour que le lecteur applique les conversions ISO et GPS.

Sur dix copies locales de ce JPEG, six lancements distincts de la CLI Release sous Linux pendant les builds, démarrage inclus. Simulation 7 787 ms sans création, création 2 863 ms (20 530 octets de XMP au total), rejeu 2 342 ms, complément de dix compagnons limités à la note 5 en 2 422 ms (16 570 octets), reconstruction 2 376 ms et rejeu 2 755 ms. Les deux rejeux conservent les octets et les dix originaux restent identiques. Une seule passe par cas, sans extrapolation au NAS.

Sur un compagnon riche de la fixture CLI, le premier passage prend 2 939 ms. Ajouter manuellement un mot-clé fait passer le contexte de 41 à 61 octets et déclenche trois appels simulés, un décodage, une publication, douze lectures de compagnon (82 132 octets logiques) et cinq checkpoints (8 305 octets) en 2 811 ms. Le rejeu prend 2 695 ms avec six lectures (41 106 octets), un checkpoint de 223 octets et aucun appel, décodage ou remplacement XMP. Chaque passage relit un en-tête. Les mesures en processus séparés sous charge incluent le coût de lancement. Les volumes logiques n'incluent pas les octets lus par le codec dans l'original. Les temps de publication englobent la fusion et les contrôles du rédacteur.

Pour compléter la validation sur les machines cibles, utiliser des copies autorisées et vérifier les empreintes des originaux avant et après.

1. Sur bureau Windows interactif, lancer `dotnet run -c Release --project ImageCatalog.Wpf.WindowsTests`. Vérifier aussi la sélection multiple, l'annulation, la simulation, la persistance des options après redémarrage, la déconnexion du catalogue et le rattrapage.
2. Sur NAS, comparer cache froid et chaud, les octets SMB, les temps de relecture et les conflits avec un éditeur concurrent sur les mêmes sélections.
3. Avec Ollama et qwen3.5:4b, fixer le digest et le corpus annoté. Comparer la version précédente, contexte sans collectif, collectif puis enrichissement de légendes existantes. Relever les erreurs d'identité, omissions, lieux inventés, contradictions, style, préservation des faits et coûts. Aucun résultat de qualité multimodale ne découle du serveur simulé.

### Campagne de mesure Release antérieure à T1–T12

Une passe locale, JPEG synthétiques 800 × 400, transport HTTP simulé, vrais XMP et checkpoints, série de dix avec projections. Les trois temps sont en millisecondes. La référence provient de la campagne précédente. Les conditions de charge ne sont pas contrôlées.

| Photos | Référence analyse / rejeu / résolution | Nouvelle analyse | Rejeu | Résolution hors ligne sans changement |
|---:|---|---:|---:|---:|
| 1 | 330 / 15 / 4 | 752 | 21 | 6 |
| 10 | 463 / 50 / 21 | 1282 | 103 | 46 |
| 100 | 2515 / 324 / 168 | 7845 | 787 | 350 |
| 500 | 12455 / 962 / 548 | 24699 | 2603 | 1140 |

| Photos et phase | En-têtes | Décodages | Lectures XMP | Octets XMP lus | HTTP | Contexte (o) | XMP finaux (o) | Écritures XMP | Publication (ms) | Checkpoints | JSON écrit (o) | Checkpoints (ms) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 initial | 1 | 1 | 2 | 5856 | 3 | 38 | 2928 | 1 | 116 | 5 | 7301 | 82 |
| 1 replay | 1 | 0 | 6 | 17568 | 0 | 38 | 2928 | 0 | 4 | 1 | 223 | 0 |
| 10 initial | 10 | 10 | 68 | 334674 | 21 | 380 | 44202 | 10 | 222 | 32 | 396161 | 131 |
| 10 replay | 10 | 0 | 60 | 265212 | 0 | 380 | 44202 | 0 | 30 | 1 | 223 | 1 |
| 100 initial | 100 | 100 | 350 | 1024800 | 204 | 3800 | 292800 | 100 | 1614 | 305 | 34168940 | 1849 |
| 100 replay | 100 | 0 | 600 | 1756800 | 0 | 3800 | 292800 | 0 | 267 | 1 | 223 | 4 |
| 500 initial | 500 | 500 | 1750 | 5124000 | 1012 | 19000 | 1464000 | 500 | 5817 | 1513 | 845861524 | 9430 |
| 500 replay | 500 | 0 | 3000 | 8784000 | 0 | 19000 | 1464000 | 0 | 820 | 1 | 223 | 2 |

Le surcoût observé mérite une nouvelle mesure à charge comparable. Le parcours documentaire ouvre chaque original même au rejeu. La sérialisation JSON complète persiste à chaque checkpoint et le volume cumulé augmente plus vite que le nombre de photos. Aucun journal supplémentaire. Le test de résolution mesure une projection déjà à jour. Séparément, la fixture CLI réalise cent résolutions en 773 ms avec un seul appel HTTP lors de l'analyse initiale.

Les règles actualisées, options et mesures comparatives figurent dans le [rapport T1 à T12](consolidation-r6b.md).

## Compléter une analyse existante

Exemple synthétique du test de récupération différée. Le JPEG contient le titre XMP embarqué `EMBEDDED_XMP_ONLY_SENTINEL`, la description « Lac » et le mot-clé « parc » dans plusieurs profils. L’analyse avec conservation des champs et sources embarquées désactivées a enregistré ses modèles et ses dépendances, mais le compagnon n’a ni titre, ni légende, ni liste de mots-clés. Le titre et la légende ne sont pas sous contrôle de l’IA.

1. Vérifier la publication antérieure sur les valeurs physiques. Une divergence éditoriale ne devient pas automatiquement une correction approuvée.
2. En mode Complete, ajouter les champs absents. Préserver les valeurs existantes, traductions, données étrangères et groupes humains déjà publiés. Reconstruct permet en outre une réunion explicite des termes.
3. Enregistrer les valeurs fixes et les termes originaux, puis recalculer la preuve de publication dans la même écriture. Les modèles, pointeurs, clés de contexte et historique de série sont conservés. Une ancienne analyse sans source détaillée ne reçoit pas de provenance inventée.
4. Le test retrouve les trois propriétés et un registre courant. La récupération autonome ne fait aucun appel HTTP. À configuration et contexte identiques, le rejeu ne sollicite pas Ollama et les octets restent identiques. Un ajout d’identité ou un changement du contexte divulgué mérite un contrôle documentaire avant réutilisation.

### Contributions et suppressions

Supposons que l’original indique Randonnée et Annecy, que le compagnon contienne Annecy et Vacances et que le modèle propose Randonnée, Annecy et Portrait. En fusion avec récupération, les quatre termes restent présents. Annecy a trois contributions. Randonnée reste justifiée par l’original. Vacances vient du compagnon. Seul Portrait a été introduit exclusivement par l’IA.

* OriginalTerms décrit les termes originaux observés, ExternalTerms le relevé externe initial et Keywords les termes manuels retenus. Generated mémorise les propositions acceptées, Introduced les ajouts effectifs suivis. Une proposition identique à une valeur existante ne confère aucun droit exclusif.
* Sans proposition ultérieure, Merge conserve les anciens termes. Si le photographe retire Portrait, Suppressed mémorise l’absence d’un ajout IA pour éviter sa réintroduction au rejeu. Une réapparition observée lève cette suppression. Un retrait externe est respecté dans la liste publiée. Un terme retiré peut rester une information de l’original accessible selon les autorisations.
* Passer de Merge à Preserve fige la liste. Complete cible une lacune. Revenir à Merge ne donne pas un droit de retrait. Replace autorise explicitement une nouvelle liste et réinitialise les suppressions. Reconstruct peut réimporter les termes originaux. Au premier enrichissement avec Merge, les termes originaux complètent aussi une liste partielle. Un rejeu ordinaire ne reconstruit pas systématiquement cette liste.
* Les clés communes éliminent les espaces périphériques et normalisent en NFC avec comparaison de casse invariante. ÉTÉ et la forme décomposée de été coïncident, Ete reste distinct. Conservation de la graphie existante en RDF. Le contexte est haché sur le JSON effectivement préparé, y compris ordre et graphie transmise. Aucun changement de format des clés. Les nouveaux champs facultatifs absents ne modifient pas les anciens sceaux. L’historique incomplet ne prouve pas l’auteur d’une saisie identique.

### Groupes GPS

Les axes sont normalisés pour la comparaison (tolérance 0,000001 degré), l’altitude avec sa référence (0,01 m). Une paire originale complète peut remplir une position absente, même si seule une altitude compatible existe. Cette altitude ne démontre aucune correspondance horizontale. Un axe existant doit coïncider avant de compléter l’autre. En cas de divergence, donnée invalide ou sélection partielle du groupe, conserver les valeurs et examiner le diagnostic. Une altitude contradictoire empêche aussi de mélanger les groupes. Référence 0 au-dessus du niveau de la mer, 1 au-dessous, grandeur rationnelle positive. Aucun nouvel encodage, aucune reprise de la direction ni de l’heure GPS. Voir CIPA Exif, GPS IFD, et Adobe XMP Part 2, schéma EXIF (GPSCoordinate et Rational).


### Publication commune aux commandes d’analyse

La fusion sélective de R6b s’applique aussi sans personne identifiée. Seuls les termes générés passent par le nettoyage des hashtags, la normalisation NFC, le retrait des entrées vides et la déduplication sans distinction de casse. Le nombre de termes ne déclenche ni troncature ni rejet. Les protections éditoriales et la provenance des termes manuels restent applicables. La notification du résultat est isolée après comptabilisation et tentative de réconciliation. Sa défaillance ne masque pas une erreur réelle du catalogue.

## Feuille de route pour la correction manuelle du titre et de la description

La fiche WPF et ImageMetadataViewModel savent déjà présenter le texte résolu. L’éditeur devra aussi charger le fragment TEI, la projection locale et une observation du compagnon lors de l’ouverture. Une chaîne résolue seule perd la différence entre un nom tapé, une personne et une occurrence. La zone de saisie pourra présenter des segments éditables et un sélecteur limité aux identités et occurrences admissibles de cette photo. L’insertion explicite produira un pointeur TEI existant. Un nom tapé restera du texte ordinaire.

À la sauvegarde, revalider les dépendances des pointeurs et l’observation du compagnon. En cas de divergence, proposer une relecture. Le rédacteur devra mettre à jour ensemble le fragment, le rendu x-default et la provenance éditoriale du champ corrigé. Les traductions, les mots-clés, les propriétés étrangères et les parties intactes du document devront traverser cette opération. Le remplacement atomique et les protections du rédacteur XMP pourront être réutilisés. Il reste à définir comment distinguer durablement un modèle TEI corrigé par l’utilisateur de la dernière révision générée.

Une réanalyse devra appliquer la politique du champ et protéger la correction manuelle. Le renommage hors ligne devra résoudre les seuls pointeurs restés présents. Après écriture, réutiliser CatalogIndexer.SynchronizeAsync pour la photo concernée et l’actualisation ciblée du dossier visible. L’écriture du compagnon et l’indexation sont deux opérations distinctes. Si la seconde échoue, l’interface devra conserver la correction et signaler la réconciliation en attente.
