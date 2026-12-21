# Synchroniser les personnes dans les XMP (R6a)

## Choisir ce qui sera publié

Une publication révèle des noms à toute personne ayant accès aux compagnons. Les sauvegardes peuvent conserver des noms retirés par la suite. Commencer par une simulation.

Dans **Personnes → Traitements**, sélectionner le dossier courant, son arborescence ou le catalogue entier. La case de limitation à la sélection prend l’intersection avec les photos des visages sélectionnés, la photo sélectionnée ou la photo ouverte. Une sélection vide ne s’élargit jamais à tout le catalogue. Cliquer sur **Synchroniser les personnes dans les XMP**. La simulation et les liens confirmés sont cochés à l’ouverture. Après consultation du rapport, décocher la simulation pour publier. Les choix sont propres à cette fenêtre. **Arrêter** interrompt la campagne et laisse les compagnons déjà publiés en place. Les détails nominatifs des conflits ont leur propre volet.

```powershell
dotnet run --project ImageCatalog.Cli -c Release -- --sync-people-xmp --catalog D:\Photos.imc --directory D:\Photos\2026 --recursive --dry-run
dotnet run --project ImageCatalog.Cli -c Release -- --sync-people-xmp --catalog D:\Photos.imc --all-catalog --sidecar-naming stem
```

La commande autonome exige un catalogue existant à jour et exactement un périmètre. Sans `--recursive`, le dossier exclut les sous-dossiers. `--sidecar-naming append` utilise `photo.jpg.xmp`, `stem` utilise `photo.xmp`. L’absence de `--dry-run` autorise les écritures. `--exclude-human` retire les confirmations de la projection. `--include-solid politique.json` sélectionne le contrat JSON de regroupement et son fournisseur enregistré, sans charger de modèle. WPF utilise les seuils enregistrés et demande le fournisseur en cas de choix multiple. `--include-ids` ajoute les identifiants internes des liens gérés. Une politique vide demande le retrait des noms gérés. Aucun traitement implicite au démarrage ou lors d’une modification des personnes.

La sortie JSON distingue la simulation, les différences, les publications, les sauvegardes, les liens exclus et les incidents par photographie. Les compteurs de noms portent sur les propriétés MWG et les valeurs IPTC. Un renommage dans le sac IPTC compte un retrait et un ajout. Un changement purement privé peut modifier le fichier sans modifier ces compteurs. Les détails nominatifs sont exclus du rapport par défaut. `--private-conflicts` les envoie sur la sortie d’erreur. Les chemins éventuels restent à vérifier avant partage. Codes de sortie 0 pour une campagne complète, 1 pour une erreur de lancement, 2 pour une campagne incomplète et 130 après Ctrl+C.

## Parcours des données et décisions

1. Les modifications de noms, fusions, annulations, réaffectations, suppressions et changements de visibilité passent par les transactions du catalogue. `WritePeople` notifie après validation. Les notifications peuvent désigner une personne, des occurrences ou un ensemble incomplet de photos. Elles ne survivent pas à un arrêt et ne couvrent pas les autres processus.
2. La commande capture les chemins et racines indexés avec `CaptureRecognitionScope`. Elle examine aussi les photographies sans lien actuel. Pour chaque photo, `ProjectPeople` lit dans une même transaction le catalogue, le chemin, la version de contenu, taille/date, empreinte éventuelle, orientation, dimensions, détection et géométries, liens applicables et nom principal. Une présence globale dépend de la version de contenu. Un visage dépend de la détection courante. `FaceOccurrenceId` est la clé SQLite, `XmpOccurrenceId` la clé opaque de région. Ils ne sont jamais substitués.
3. Les confirmations humaines applicables sans conflit sont exportées par défaut. Les personnes absorbées, anonymes ou classées inconnues, les occurrences ignorées, les liens historiques et les contradictions sont écartés. Les associations automatiques exigent une option explicite et une référence solide validée récursivement par `GroupingValidity`, y compris ses dépendances concurrentes. Les fondateurs automatiques, liens fragiles, invalidés ou à revoir et les candidatures ambiguës sont exclus. Un instantané par époque suffit, y compris pour les dépendances hors périmètre. La relecture ciblée compare la projection de la seule photographie. Un changement d’époque impose de reprendre le graphe avant cette comparaison.
4. Le writer partagé rapproche le XMP de cet état. La photographie entière alimente seulement la liste IPTC. Pour une région il faut l’identifiant persistant, les dimensions et la projection MWG cohérente après orientation EXIF 1 à 8. Un cache compatible conserve ses coordonnées. Une détection SQLite autonome vérifiée peut initialiser un cache absent avec les routines de projection existantes après lecture de l’en-tête. Une détection dépendante du XMP ne permet pas de le recréer. Un cache divergent est signalé, sans inférence forcée.
5. Seule une écriture réelle déclenche `CompanionWritten` dans WPF. Le service de métadonnées invalide la photographie et actualise la fiche. Le lecteur distingue la liste IPTC et les régions nommées avec leur provenance déclarée. Cette lecture ne confirme aucune personne. L’indexation ordinaire relira le compagnon modifié et vérifiera la clé de détection avant de conserver le lien au cache.

La reprise explicite coûte une lecture des compagnons existants sur le périmètre. Une table de versions par photo ne détecterait pas à elle seule une modification externe. Une file durable exigerait de suivre toutes les invalidations transitives et les suppressions dans les opérations métier. La reprojection évite ces deux mécanismes, conserve SQLite v11 et fonctionne même après suppression physique du dernier propriétaire. Rejouer le même périmètre après interruption, retour du NAS ou correction d’un conflit. Aucun journal d’attente, aucune synchronisation permanente.

## Propriétés et provenance

Les extraits suivants omettent les déclarations, l’aire et les champs inchangés. Avant publication, la région anonyme porte déjà son identifiant.

```xml
<mwg-rs:Extensions rdf:parseType="Resource"><ic:Occurrence>f1</ic:Occurrence></mwg-rs:Extensions>
```

Après publication, dans cette même région et dans la description de l’image respectivement, on trouve les propriétés suivantes.

```xml
<mwg-rs:Name>Ada</mwg-rs:Name>
<Iptc4xmpExt:PersonInImage><rdf:Bag><rdf:li>Ada</rdf:li></rdf:Bag></Iptc4xmpExt:PersonInImage>
<icp:Publication>{"Owner":"…","Names":["Ada"],"Regions":{"f1":"Ada"},"Links":null,"Geometry":{"f1":"…"}}</icp:Publication>
```

- MWG Regions emploie `http://www.metadataworkinggroup.com/schemas/regions/`. Le nom est un texte de la région de type Face. Le cache `ic:Detection` et les identifiants `ic:Occurrence` restent dans `https://warny.github.io/ImageCatalog/ns/faces/1.0/`.
- IPTC Extension emploie `http://iptc.org/std/Iptc4xmpExt/2008-02-29/`. Le sac RDF non ordonné contient une entrée par libellé distinct, comparaison ordinale. Les homonymes et les apparitions répétées partagent donc le même texte public. Chaque région conserve son identité. Aucun nom n’est ajouté à `dc:subject`.
- La propriété privée `Publication` de `https://warny.github.io/ImageCatalog/ns/people/1.0/` évolue indépendamment du cache. Son littéral JSON contient l’empreinte SHA-256 des octets .NET de CatalogId, les valeurs ajoutées au sac et les noms gérés par occurrence. Sur demande, Links précise Name, Occurrence, Person et Association. Aucun vecteur, score de regroupement, rejet, historique, date de naissance ou note privée. Le marqueur d’origine ne constitue pas une signature de sécurité.

Un nom externe identique suffit à l’affichage et ne donne aucun droit de retrait. Le retrait du dernier lien admissible supprime uniquement les valeurs toujours conformes à la publication précédente. Les autres liens justifiant le même nom le maintiennent. Une divergence externe, un doublon géré ambigu, une autre origine de catalogue ou une structure incompatible bloquent la publication de la photo entière. Pour résoudre le conflit, comparer les valeurs privées, protéger le fichier, puis restaurer la valeur précédente si le catalogue doit la remplacer. Une valeur IPTC supprimée ou remplacée est comparée à l’ensemble du sac, sans supposer de correspondance par position. Deux textes identiques échangés sans changement de provenance restent indiscernables.

### Détection et synchronisation différée

La stratégie A sépare les responsabilités. Dans les chemins CLI, WPF ou autonomes, `SaveAsync` reçoit une détection sans autorité nominative. Son appel à `Merge` ne retire que les régions anonymes exclusivement gérées et géométriquement cohérentes. Une région nommée est toujours conservée, y compris si le même catalogue est à l’origine du traitement. Le cache actif ne lit que les identifiants de sa propre détection. Une nouvelle occurrence, même au même endroit, ne reçoit aucun ancien nom.

Pendant cet intervalle, une détection vide ou renouvelée peut coexister avec les anciennes régions nommées, le sac IPTC et leur registre inchangé. Cet état survit à une interruption. Un logiciel tiers peut donc encore afficher ces noms jusqu’au prochain passage explicite. Une suppression immédiate par le cache seul ne permettrait pas de décider si un homonyme ou une présence globale justifie encore le texte. Seul le catalogue propriétaire réconcilie ces champs ensemble dans `SyncNamesAsync`. Il contrôle aussi l’ancien nom et sa géométrie quand la projection souhaitée est vide.

Le champ privé facultatif Geometry associe à chaque occurrence gérée le SHA-256 du tableau JSON des six nombres MWG normalisés par le lecteur numérique .NET (largeur et hauteur en pixels, x, y, largeur et hauteur de l’aire). Le type Face et les unités sont vérifiés séparément. Cette observation permet de contrôler une région après renouvellement du cache. Si l’occurrence existe encore dans Detection, sa projection orientée et les dimensions de référence doivent également correspondre. La synchronisation retire un nom devenu injustifié. Elle retire toute la région seulement si elle a quitté la détection et ne porte aucune autre annotation. Une extension tierce maintient donc la région. Une région déjà absente permet de purger son entrée de registre. Un déplacement, un doublon, un changement de type ou un cache absent ou invalide pour une région à retirer bloquent le fichier.

Le namespace privé 1.0 reste le contrat. Les publications initiales sans Geometry utilisent la détection d’origine et peuvent être enrichies lors du premier passage. Si cette détection a déjà été remplacée sans empreinte géométrique, la suppression d’une région encore présente est refusée faute de preuve. Vérifier alors manuellement le compagnon avant de relancer. Aucun identifiant de personne supprimée n’est requis dans SQLite.

Le lecteur refuse les versions inconnues, les membres JSON répétés ou inconnus, les champs obligatoires absents, les types incorrects, les empreintes non canoniques (64 chiffres hexadécimaux majuscules), les noms vides ou répétés dans Names, les clés d’occurrence invalides et les liens incohérents. Links est nul ou décrit les valeurs gérées avec UUID non vides et associations uniques. Deux occurrences peuvent partager le même nom. Limites du document XMP de 512 K caractères, profondeur JSON de cinq niveaux et 512 régions gérées. Un registre rejeté ne donne aucun droit de retrait. La consultation restitue les propriétés éditoriales avec un avertissement.

### Sujets RDF et consultation

Une description identifiée par un autre sujet (about non vide, ID ou nodeID) ne devient pas la cible des écritures. Si elle porte Publication, Detection, Regions ou PersonInImage, même sous forme d’attribut compact, la synchronisation refuse de réunir ces sujets. Ce refus inclut les versions inconnues du namespace de Publication. Une description indépendante sans ces propriétés est préservée.

Dans la fiche, « ImageCatalog » indique que l’identifiant, le nom et l’empreinte de géométrie concordent avec le registre du document. La consultation distingue les régions déplacées, les géométries non vérifiables, les anciennes publications sans empreinte, les provenances invalides et les noms externes. Elle ne relit pas l’original pour ce contrôle et ne vérifie ni le catalogue courant ni l’intégralité de la détection. La mention ne constitue donc pas une autorisation d’écriture.

## Publication et limites

La lecture SQLite se termine avant les accès au système de fichiers. La racine, le chemin, la disponibilité, les liens symboliques, les répertoires réservés, les collisions et la convention de nommage sont contrôlés. La conformité au catalogue repose sur la taille et la date de l’original, la projection relue et les octets du compagnon. Un rejeu conforme ne lit pas le contenu de l’original et ne certifie donc pas son empreinte. Pour un document à modifier ou créer, y compris en simulation, le SHA-256 disponible est contrôlé une seule fois après préparation et contrôle de l’observation SQLite. Une modification de même taille et date pendant la préparation est alors détectée. En simulation comme en publication réelle, le writer revérifie après le calcul la projection, la taille et la date de la source, le chemin du compagnon, sa présence, les collisions et l’annulation. Pour un compagnon existant, il compare aussi les octets et répète le contrôle de l’observation. La simulation ne teste ni la capacité à créer un temporaire ni les droits de remplacement. Sans empreinte, ou si le contenu change pendant la lecture du flux ou après son passage, une substitution conservant taille et date peut échapper aux contrôles. Les chemins UNC dépendent des garanties du serveur.

Le verrou par chemin est partagé dans le processus avec les écritures sémantiques et les détections. Analyse XML bornée, DTD interdites, contrôle de la projection et des octets, temporaire dans le même dossier puis remplacement avec sauvegarde pour un fichier existant. La simulation prépare le document en mémoire. Un fichier conforme garde sa date. La dernière vérification ne verrouille pas les applications tierces ni les autres processus. Il reste une fenêtre de concurrence avant remplacement. Après publication, la projection est relue. Une divergence est signalée comme différée même si le compteur de publications a progressé. Il n’existe pas de transaction distribuée SQLite/NAS. L’absence d’original ou de NAS ne revient jamais sur une suppression SQLite.

Le writer renvoie chemin, taille et empreinte des octets publiés. Le rapport comptabilise cette publication avant la notification et la vérification finale, sans rouvrir le compagnon pour en mesurer la taille. La convention de résolution reste inchangée. Une description RDF créée pour préparer une fusion sans effet est abandonnée.

Le rapport commun CLI/WPF indique par photographie l’absence déjà indexée ou constatée à la lecture, une racine indisponible ou un compagnon inaccessible. Un contenu en attente, un déplacement, un changement de catalogue ou une modification concurrente appellent un rejeu. Les conflits de provenance et de géométrie demandent une vérification du document. La distinction entre accès refusé et disparition reste tributaire des informations fournies par le système de fichiers. Les codes CLI restent inchangés.

## Références et interopérabilité

- [IPTC Photo Metadata Standard](https://iptc.org/std/photometadata/specification/IPTC-PhotoMetadata#person-shown-in-the-image), [TechReference 2021.1 du 15 mars 2022](https://github.com/nitmws/iptc-photometadata-engine/tree/master/auxiliary-files), propriété personInImageNames multivaluée.
- [Adobe XMP, Dublin Core 1.1](https://developer.adobe.com/xmp/docs/XMPNamespaces/dc/) et [RDF/XML W3C](https://www.w3.org/TR/rdf-syntax-grammar/).
- [MWG Regions, implémentation ExifTool 13.25](https://github.com/exiftool/exiftool/blob/13.25/lib/Image/ExifTool/MWG.pm) et [IPTC Extension, XMP2.pl](https://github.com/exiftool/exiftool/blob/13.25/lib/Image/ExifTool/XMP2.pl). Le site IPTC direct était inaccessible depuis l’environnement de validation. Les contrôles reposent sur la référence technique publiée et les implémentations disponibles.

Sur une image synthétique, ExifTool 13.25 a reconnu RegionName (Éva deux fois et une région externe Tiers) et PersonInImage (Lou, Éva). La réécriture du titre avec `exiftool -overwrite_original -XMP-dc:Title="Titre externe" copie.xmp` a conservé les deux identifiants, les trois noms de région, la liste IPTC, les littéraux Detection et Publication et une note tierce, vérifiés en relisant le XML. Utiliser des préfixes explicites évite la classification générique observée avec des espaces de noms par défaut. Aucun import dans un catalogueur tiers ni essai sur le NAS du propriétaire n’a été réalisé.

## Mesures reproductibles

`dotnet run -c Release --project ImageCatalog.Tests -- --benchmark-people-xmp DOSSIER_NEUF` génère des JPEG synthétiques locaux de 80 × 40 pixels, deux occurrences de la même personne par photo, une présence globale supplémentaire sur la première, identifiants activés. Utiliser un dossier vide dédié. Les fichiers interop-N.xmp sont des copies du premier compagnon pour les essais externes. Le chronométrage exclut la préparation SQLite et les modifications métier. Une passe Linux par scénario. Le processeur était partagé avec les compilations et les tests, surtout sur 1 000 fichiers. Ces temps indicatifs ne constituent pas une mesure isolée de régression. La passe de nouvelle détection mesure la réconciliation après remplacement par une détection vide sur une photo. La suppression suivante touche donc N−1 compagnons.

La projection inclut les contrôles de fraîcheur. Tx compte les lectures SQLite après capture du périmètre. Scans compte les énumérations ciblées par nom de base, y compris les contrôles avant publication. XMP compte les documents lus, chacun relu pour vérifier les octets. Source compte les ouvertures pour l’en-tête et les EXIF. Aucun décodage de pixels ni inférence. Chaque modification produit une sauvegarde, chaque création ou modification une écriture. Les octets mesurent les nouveaux compagnons, hors sauvegardes. Les allocations cumulées du processus ne mesurent pas la mémoire résidente.

| Photos | Passe | Total ms | Projection ms | Tx | Scans | XMP | Source | Créés | Modifiés / sauvegardes | Octets | Mio alloués |
|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 | Initiale | 813 | 546 | 300 | 200 | 0 | 200 | 100 | 0 | 377671 | 29.0 |
| 100 | Rejeu | 548 | 362 | 200 | 200 | 100 | 0 | 0 | 0 | 0 | 25.5 |
| 100 | Renommage | 1088 | 732 | 400 | 300 | 100 | 0 | 0 | 100 | 375671 | 44.4 |
| 100 | Un lien | 712 | 427 | 202 | 201 | 100 | 0 | 0 | 1 | 3766 | 25.6 |
| 100 | Arrêt à mi-parcours | 468 | 340 | 200 | 150 | 50 | 0 | 0 | 50 | 187361 | 22.2 |
| 100 | Reprise | 716 | 517 | 300 | 250 | 100 | 0 | 0 | 50 | 187350 | 35.0 |
| 100 | Après détection | 492 | 351 | 202 | 201 | 100 | 0 | 0 | 1 | 1266 | 25.6 |
| 100 | Suppression | 874 | 667 | 398 | 299 | 100 | 0 | 0 | 99 | 275319 | 37.1 |
| 500 | Initiale | 3247 | 2584 | 1500 | 1000 | 0 | 1000 | 500 | 0 | 1887671 | 140.4 |
| 500 | Rejeu | 2323 | 1699 | 1000 | 1000 | 500 | 0 | 0 | 0 | 0 | 124.6 |
| 500 | Renommage | 4657 | 3444 | 2000 | 1500 | 500 | 0 | 0 | 500 | 1877671 | 219.4 |
| 500 | Un lien | 2485 | 1691 | 1002 | 1001 | 500 | 0 | 0 | 1 | 3766 | 124.9 |
| 500 | Arrêt à mi-parcours | 2386 | 1699 | 1000 | 750 | 250 | 0 | 0 | 250 | 936761 | 109.9 |
| 500 | Reprise | 3738 | 2501 | 1500 | 1250 | 500 | 0 | 0 | 250 | 936750 | 172.4 |
| 500 | Après détection | 2681 | 1662 | 1002 | 1001 | 500 | 0 | 0 | 1 | 1266 | 125.1 |
| 500 | Suppression | 5216 | 3401 | 1998 | 1499 | 500 | 0 | 0 | 499 | 1387719 | 185.0 |
| 1000 | Initiale | 10827 | 7815 | 3000 | 2000 | 0 | 2000 | 1000 | 0 | 3775171 | 281.0 |
| 1000 | Rejeu | 6262 | 4291 | 2000 | 2000 | 1000 | 0 | 0 | 0 | 0 | 249.3 |
| 1000 | Renommage | 12610 | 8412 | 4000 | 3000 | 1000 | 0 | 0 | 1000 | 3755171 | 438.9 |
| 1000 | Un lien | 6938 | 3986 | 2002 | 2001 | 1000 | 0 | 0 | 1 | 3766 | 249.7 |
| 1000 | Arrêt à mi-parcours | 5908 | 3584 | 2000 | 1500 | 500 | 0 | 0 | 500 | 1873511 | 219.8 |
| 1000 | Reprise | 23446 | 12626 | 3000 | 2500 | 1000 | 0 | 0 | 500 | 1873500 | 344.8 |
| 1000 | Après détection | 33097 | 17134 | 2002 | 2001 | 1000 | 0 | 0 | 1 | 1266 | 250.2 |
| 1000 | Suppression | 49816 | 25009 | 3998 | 2999 | 1000 | 0 | 0 | 999 | 2778219 | 370.5 |

Sur ces fichiers de 173 octets sans empreinte, une trace Linux sur la préparation du même format montre 173 octets lus pour les EXIF et 346 pour l’en-tête avec retour au début du flux. Soit 519 octets par fichier à la création, 51 900, 259 500 et 519 000 octets pour les trois lots. Les autres passes n’ouvrent aucun original pour ces lots. Les mesures de la colonne XMP excluent la relecture de contrôle et la validation du temporaire.

### Coût d’une empreinte connue

`dotnet run -c Release --project ImageCatalog.Tests -- --benchmark-xmp-hashes DOSSIER_NEUF` produit des JPEG synthétiques de 4 000 × 3 000 complétés après la fin des données JPEG pour atteindre les tailles indiquées. Le catalogue contient le SHA-256 de chaque fichier. Le remplissage reproduit le volume logique à hacher, sans reproduire la compression, les EXIF ou les accès réseau d’un reportage. Le test supprime ses originaux synthétiques après chaque série.

La trace séparée des appels de lecture Linux (`strace -f -yy -e trace=openat,pread64,read,close`) donne 4 096 octets pour les EXIF et 20 480 pour le contrôle de l’en-tête à chaque création, zéro pour ces deux postes pendant les rejeux et renommages. Les volumes incluent les relectures des tampons par les bibliothèques. Ils ne mesurent pas le trafic SMB ni les lectures physiques du disque. Durées locales hors traçage, avec démarrage à froid sur 5 Mio et charge partagée. La durée SHA inclut la lecture du flux. La colonne XMP compte les documents existants lus, hors contrôle final des octets.

| Mio | Passe | Total ms | Projection ms | Ouvertures original | Octets SHA | SHA ms | XMP | Publications |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 5 | Création | 616.96 | 51.67 | 3 | 5242880 | 88.27 | 0 | 1 |
| 5 | Rejeu | 147.83 | 51.29 | 0 | 0 | 0.00 | 1 | 0 |
| 5 | Renommage | 71.22 | 20.63 | 1 | 5242880 | 35.52 | 1 | 1 |
| 15 | Création | 116.85 | 67.04 | 3 | 15728640 | 43.35 | 0 | 1 |
| 15 | Rejeu | 36.68 | 35.50 | 0 | 0 | 0.00 | 1 | 0 |
| 15 | Renommage | 89.19 | 15.43 | 1 | 15728640 | 25.26 | 1 | 1 |
| 40 | Création | 171.75 | 9.12 | 3 | 41943040 | 125.00 | 0 | 1 |
| 40 | Rejeu | 23.82 | 15.40 | 0 | 0 | 0.00 | 1 | 0 |
| 40 | Renommage | 134.69 | 16.10 | 1 | 41943040 | 110.95 | 1 | 1 |

Ces mesures isolent le coût évité au rejeu. Sur un NAS, chaque publication avec empreinte nécessite toujours la lecture du volume complet. La latence des contrôles de chemin et des relectures de compagnons subsiste même sans publication. Sur les six catalogues, le schéma est resté en v11, `PRAGMA integrity_check` a renvoyé `ok` et `PRAGMA foreign_key_check` aucune ligne. L’aller-retour ExifTool 13.25 décrit ci-dessus a été répété avec Geometry et a conservé le littéral Publication complet.

## Analyse référencée R6b

L’option `--public-person-ids` publie des URI IPTC persistantes corrélables entre photos. Une synchronisation de nom peut rééditer les textes gérés hors ligne. Un changement de rattachement retire le modèle de texte dépendant et ses traductions x-default gérées. Vérifier ensuite la série entière. Voir le [guide et les mesures](analyse-semantique-referencee.md).

Les références TEI persistantes conservent leurs URI. Les alias temporaires IC_P, IC_I et IC_F servent au protocole du modèle. Les faits de révision conservés dans le registre Analysis sont liés au périmètre et à la projection de la photo. Un changement de nom compatible ne modifie pas cette projection.

## Interaction avec la reconstitution R6b

L'import de métadonnées ne remplace ni les projections privées ni un groupe humain existant. Ne pas déduire une association confirmée d'un nom figurant dans une légende. Une résolution locale peut republier un nouveau nom sans modifier la référence persistante. Lors du retrait structurel d'une projection, les champs éditoriaux gérés peuvent revenir à leur source, qui peut elle-même contenir des noms. Voir les [limites de confidentialité](fusion-metadonnees-xmp.md).

La récupération intégrée complète le groupe humain absent avant la construction des références. Un identifiant IPTC externe valide reste une indication non localisée. Les régions MWG externes ne deviennent pas des détections gérées et les noms seuls ne génèrent pas de références. L'import documentaire ne crée aucune confirmation SQLite. Le registre de publication R6a reste prioritaire.

## Récupération après analyse référencée

La récupération conserve les groupes humains existants (publication, détection, régions ou identités). Elle ne remplace ni les URI persistantes ni les pointeurs des modèles par le nom affiché. Si la récupération ajoute des identités précédemment absentes, vérifier la projection et la fraîcheur avant toute nouvelle inférence. Un renommage compatible se résout avec `ImageCatalog.Cli --resolve-people-references Photos` sans modèle. Un changement de présence ou de géométrie peut exiger une nouvelle analyse. Le [registre documentaire](analyse-semantique-referencee.md#provenance-et-contexte-transmis-à-ollama) ne donne aucun droit de retrait sur les projections de personnes.
