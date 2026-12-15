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
<icp:Publication>{"Owner":"…","Names":["Ada"],"Regions":{"f1":"Ada"},"Links":null}</icp:Publication>
```

- MWG Regions emploie `http://www.metadataworkinggroup.com/schemas/regions/`. Le nom est un texte de la région de type Face. Le cache `ic:Detection` et les identifiants `ic:Occurrence` restent dans `https://warny.github.io/ImageCatalog/ns/faces/1.0/`.
- IPTC Extension emploie `http://iptc.org/std/Iptc4xmpExt/2008-02-29/`. Le sac RDF non ordonné contient une entrée par libellé distinct, comparaison ordinale. Les homonymes et les apparitions répétées partagent donc le même texte public. Chaque région conserve son identité. Aucun nom n’est ajouté à `dc:subject`.
- La propriété privée `Publication` de `https://warny.github.io/ImageCatalog/ns/people/1.0/` évolue indépendamment du cache. Son littéral JSON contient l’empreinte SHA-256 des octets .NET de CatalogId, les valeurs ajoutées au sac et les noms gérés par occurrence. Sur demande, Links précise Name, Occurrence, Person et Association. Aucun vecteur, score de regroupement, rejet, historique, date de naissance ou note privée. Le marqueur d’origine ne constitue pas une signature de sécurité.

Un nom externe identique suffit à l’affichage et ne donne aucun droit de retrait. Le retrait du dernier lien admissible supprime uniquement les valeurs toujours conformes à la publication précédente. Les autres liens justifiant le même nom le maintiennent. Une divergence externe, un doublon géré ambigu, une autre origine de catalogue ou une structure incompatible bloquent la publication de la photo entière. Pour résoudre le conflit, comparer les valeurs privées, protéger le fichier, puis restaurer la valeur précédente si le catalogue doit la remplacer. Une valeur IPTC supprimée ou remplacée est comparée à l’ensemble du sac, sans supposer de correspondance par position. Deux textes identiques échangés sans changement de provenance restent indiscernables.

Une nouvelle inférence peut retirer une ancienne région seulement si sa géométrie correspond à la précédente détection et si toutes ses propriétés sont reconnues, y compris son éventuel nom géré inchangé. Les extensions tierces et les annotations externes empêchent ce retrait. Une nouvelle occurrence ne reçoit jamais le nom de l’ancienne par proximité. Relancer la synchronisation pour réconcilier aussi la liste globale et la provenance.

## Publication et limites

La lecture SQLite se termine avant les accès au système de fichiers. La racine, le chemin, la disponibilité, les liens symboliques, les répertoires réservés, les collisions et la convention de nommage sont contrôlés. L’original est vérifié par taille et date, avec vérification SHA-256 si une empreinte existe. Une modification conservant taille et date peut échapper aux observations sans empreinte. Les chemins UNC dépendent des garanties du serveur.

Le verrou par chemin est partagé dans le processus avec les écritures sémantiques et les détections. Analyse XML bornée, DTD interdites, contrôle de la projection et des octets, temporaire dans le même dossier puis remplacement avec sauvegarde pour un fichier existant. La simulation prépare le document en mémoire. Un fichier conforme garde sa date. La dernière vérification ne verrouille pas les applications tierces ni les autres processus. Il reste une fenêtre de concurrence avant remplacement. Après publication, la projection est relue. Une divergence est signalée comme différée même si le compteur de publications a progressé. Il n’existe pas de transaction distribuée SQLite/NAS. L’absence d’original ou de NAS ne revient jamais sur une suppression SQLite.

## Références et interopérabilité

- [IPTC Photo Metadata Standard](https://iptc.org/std/photometadata/specification/IPTC-PhotoMetadata#person-shown-in-the-image), [TechReference 2021.1 du 15 mars 2022](https://github.com/nitmws/iptc-photometadata-engine/tree/master/auxiliary-files), propriété personInImageNames multivaluée.
- [Adobe XMP, Dublin Core 1.1](https://developer.adobe.com/xmp/docs/XMPNamespaces/dc/) et [RDF/XML W3C](https://www.w3.org/TR/rdf-syntax-grammar/).
- [MWG Regions, implémentation ExifTool 13.25](https://github.com/exiftool/exiftool/blob/13.25/lib/Image/ExifTool/MWG.pm) et [IPTC Extension, XMP2.pl](https://github.com/exiftool/exiftool/blob/13.25/lib/Image/ExifTool/XMP2.pl). Le site IPTC direct était inaccessible depuis l’environnement de validation. Les contrôles reposent sur la référence technique publiée et les implémentations disponibles.

Sur une image synthétique, ExifTool 13.25 a reconnu RegionName (Éva deux fois et une région externe Tiers) et PersonInImage (Lou, Éva). La réécriture du titre avec `exiftool -overwrite_original -XMP-dc:Title="Titre externe" copie.xmp` a conservé les deux identifiants, les trois noms de région, la liste IPTC, les littéraux Detection et Publication et une note tierce, vérifiés en relisant le XML. Utiliser des préfixes explicites évite la classification générique observée avec des espaces de noms par défaut. Aucun import dans un catalogueur tiers ni essai sur le NAS du propriétaire n’a été réalisé.

## Mesures reproductibles

`dotnet run -c Release --project ImageCatalog.Tests -- --benchmark-people-xmp DOSSIER_NEUF` génère des JPEG synthétiques locaux de 80 × 40 pixels, deux occurrences de la même personne par photo, une présence globale supplémentaire sur la première, identifiants activés. Utiliser un dossier vide dédié. Les fichiers interop-N.xmp sont des copies du premier compagnon pour les essais externes. Le chronométrage exclut la préparation SQLite et les modifications métier. Une passe Linux par scénario, processeur partagé avec des compilations pendant la série de 1 000. Les valeurs sont indicatives, particulièrement le renommage pendant la compilation.

La projection inclut les contrôles de fraîcheur. Tx compte les lectures SQLite après capture du périmètre. Scans compte les énumérations ciblées par nom de base, y compris les contrôles avant publication. XMP compte les documents lus, chacun relu pour vérifier les octets. Source compte les ouvertures pour l’en-tête et les EXIF. Aucun décodage de pixels ni inférence. Chaque modification produit une sauvegarde, chaque création ou modification une écriture. Les octets mesurent les nouveaux compagnons, hors sauvegardes. Les allocations cumulées du processus ne mesurent pas la mémoire résidente.

| Photos | Passe | Total ms | Projection ms | Tx | Scans | XMP | Source | Créés | Modifiés / sauvegardes | Octets | Mio alloués |
|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 | Initiale | 918 | 596 | 300 | 200 | 0 | 200 | 100 | 0 | 355971 | 27.8 |
| 100 | Rejeu | 520 | 373 | 200 | 200 | 100 | 0 | 0 | 0 | 0 | 19.0 |
| 100 | Renommage | 1032 | 732 | 400 | 300 | 100 | 0 | 0 | 100 | 353971 | 37.9 |
| 100 | Un lien | 581 | 389 | 202 | 201 | 100 | 0 | 0 | 1 | 3549 | 19.2 |
| 100 | Arrêt à mi-parcours | 572 | 401 | 200 | 150 | 50 | 0 | 0 | 50 | 176511 | 19.0 |
| 100 | Reprise | 784 | 553 | 300 | 250 | 100 | 0 | 0 | 50 | 176500 | 28.5 |
| 100 | Suppression | 1042 | 728 | 400 | 300 | 100 | 0 | 0 | 100 | 289111 | 32.5 |
| 500 | Initiale | 3712 | 2788 | 1500 | 1000 | 0 | 1000 | 500 | 0 | 1779171 | 134.9 |
| 500 | Rejeu | 2374 | 1780 | 1000 | 1000 | 500 | 0 | 0 | 0 | 0 | 94.1 |
| 500 | Renommage | 4893 | 3571 | 2000 | 1500 | 500 | 0 | 0 | 500 | 1769171 | 188.2 |
| 500 | Un lien | 2639 | 1796 | 1002 | 1001 | 500 | 0 | 0 | 1 | 3549 | 94.5 |
| 500 | Arrêt à mi-parcours | 2544 | 1759 | 1000 | 750 | 250 | 0 | 0 | 250 | 882511 | 94.3 |
| 500 | Reprise | 3988 | 2646 | 1500 | 1250 | 500 | 0 | 0 | 250 | 882500 | 141.6 |
| 500 | Suppression | 5558 | 3549 | 2000 | 1500 | 500 | 0 | 0 | 500 | 1445511 | 160.8 |
| 1000 | Initiale | 8576 | 6165 | 3000 | 2000 | 0 | 2000 | 1000 | 0 | 3558171 | 269.9 |
| 1000 | Rejeu | 8068 | 5546 | 2000 | 2000 | 1000 | 0 | 0 | 0 | 0 | 188.4 |
| 1000 | Renommage | 34238 | 22325 | 4000 | 3000 | 1000 | 0 | 0 | 1000 | 3538171 | 376.7 |
| 1000 | Un lien | 7628 | 4443 | 2002 | 2001 | 1000 | 0 | 0 | 1 | 3549 | 188.9 |
| 1000 | Arrêt à mi-parcours | 6160 | 3797 | 2000 | 1500 | 500 | 0 | 0 | 500 | 1765011 | 188.7 |
| 1000 | Reprise | 9222 | 5241 | 3000 | 2500 | 1000 | 0 | 0 | 500 | 1765000 | 283.3 |
| 1000 | Suppression | 13136 | 7063 | 4000 | 3000 | 1000 | 0 | 0 | 1000 | 2891011 | 321.7 |

Les mesures précèdent le dernier nettoyage du sac IPTC vide. Après suppression, les documents finaux sans annotation tierce sont donc légèrement plus petits. `PRAGMA integrity_check` a renvoyé `ok` sur les trois catalogues v11 et `PRAGMA foreign_key_check` n’a renvoyé aucune ligne. La suite moteur couvre aussi un renommage par une seconde instance immédiatement après publication, le signalement de la divergence et le rejeu après retour de la source.
