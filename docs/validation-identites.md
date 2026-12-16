# Galerie de validation des identités

R5a part de `079a5a2a8e467e43387cb6c9c5d5286e58e48e19`. L’audit a relevé
une galerie virtualisée par rangées, une sélection par occurrence, un
lecteur de portraits SQLite indépendant des originaux et un visualiseur
qui vérifie déjà la provenance de ses pixels avant de projeter les régions.
R5a conserve ces composants et le schéma SQLite v10.

## Modes et sélection

Dans **Personnes → Visages**, sélectionner une personne. La galerie
affiche trois modes dans le même onglet.

| Mode | Pixels affichés |
| --- | --- |
| Portraits élargis | Recadrage local d’un original compatible avec la détection. Le portrait SQLite sert d’aperçu pendant la lecture et de repli explicite en cas d’échec. |
| Visages | Portraits SQLite, compatibles avec la consultation hors ligne. La galerie indique les portraits absents. |
| Photos complètes | Aperçus progressifs selon les fournisseurs existants, avec les proportions de la photo. Une indication identifie les aperçus dont la géométrie est incertaine. |

Une cellule représente toujours un `FaceOccurrenceId`. Une photo peut
donc apparaître plusieurs fois avec différents cadres. Les opérations
manuelles continuent à utiliser les observations d’association existantes.
Les liens à une photo entière restent dans **Photographies**.

Le cadrage multiplie la largeur et la hauteur du rectangle orienté autour
de son centre. Le curseur va de 1 à 2,5 par pas de 0,1, avec 1,8 par
défaut. Aux bords, le rectangle est déplacé vers l’intérieur puis borné
si nécessaire. Les limites en pixels sont arrondies vers l’extérieur.
Le curseur **Taille des miniatures** agit sur les cellules de 64 à
256 pixels. Le zoom appartient au visualiseur. Le réglage du cadrage
est désactivé dans les deux autres modes.

Changer de mode ou de cadrage conserve la sélection et les rangées.
Le changement de taille conserve les identifiants sélectionnés et
tente de conserver la première rangée visible. Les tris sont appliqués
dans SQLite avant la pagination. Le tri chronologique est croissant
avec les dates illisibles par SQLite ou manquantes à la fin. Le tri
**À vérifier d’abord** place les contradictions, les preuves à revoir,
les liens fragiles, les ambiguïtés et reports, les preuves solides,
les fondateurs, puis les autres liens dans cet ordre. Une confirmation
humaine ordinaire est dans la dernière catégorie. L’ordre du catalogue
sert de départage. Lorsque le tri déplace une occurrence vers une
autre page, celle-ci sort de la sélection courante.

Entrée et le double-clic ouvrent la photo et sélectionnent précisément
la région d’origine. La région est mise en évidence même si elle
n’aurait pas figuré sur la première page selon l’ordre ordinaire.
Une occurrence historique demeure sélectionnable sans rectangle sur
une photo incompatible. Le visualiseur réutilise le portrait SQLite
si l’aperçu de la photo n’est pas disponible.

## Provenance et limites

Le catalogue matérialise les identifiants de photo, de détection et
d’occurrence, la version de contenu, l’orientation, les dimensions
orientées, l’empreinte rapide `SourceStamp` et la disponibilité. Une
ancienne détection ou une continuité à vérifier exclut le recadrage.
Le décodeur WIC applique une seule fois les huit orientations EXIF.
La galerie utilise le rectangle normalisé après orientation, comme
le visualiseur. Le rastrage détaillé compare l’empreinte avant et
après décodage. La galerie revalide l’empreinte et la projection avant
publication et vérifie l’orientation effective du raster. Un aperçu
NAS ou Windows ne peut pas servir au cadrage ou porter un rectangle
précis. Une empreinte rapide dépend de la taille et de la date, sans
preuve cryptographique pour un remplacement qui les conserverait.

Les fournisseurs NAS, Windows et original gardent leur priorité et
leurs limites. Si leurs vérifications exigent un original inaccessible,
la photo complète peut être indisponible. Le portrait SQLite est alors
signalé comme repli et les commandes de validation restent accessibles.

La résolution détaillée est choisie par paliers de 384, 768, 1 280 ou
1 920 pixels sur le plus grand côté, en fonction de la taille du visage
dans l’image et de la cellule. Un aperçu original vérifié déjà assez
détaillé est réutilisé. Un cadrage de résolution insuffisante est
signalé et affiché sans agrandissement forcé. Le chemin détaillé
refuse les trames de plus de 64 mégapixels. WIC peut lire plus de données
que le rectangle final, notamment avec les codecs sans décodage
régional efficace.

Le workspace conserve au maximum 32 Mio de portraits SQLite, 64 Mio
d’aperçus photo et 32 Mio de rasters détaillés, soit 128 Mio de pixels
comptabilisés en cache. Les tuiles réalisées, les buffers d’orientation
et les allocations natives de WIC s’y ajoutent. Les recadrages visibles
sont copiés à la taille de leur cellule et ne retiennent pas les
grands rasters. Le cache détaillé est par photo, version et résolution.
Deux occurrences peuvent partager une lecture. Les détaillés utilisent
les mêmes créneaux d’originaux que les miniatures du workspace, avec
deux accès locaux et deux accès distants. Un appel NAS déjà en cours
peut finir après l’annulation de sa dernière demande. Les cellules
recyclées ignorent sa réponse.

Le mode, la taille, le cadrage et le tri sont sauvegardés dans les
préférences atomiques après stabilisation des réglages. La consultation
n’écrit ni portrait, ni original, ni embedding.

## Choix du portrait et validité des pixels

Le PNG SQLite provient du rectangle facial serré, limité à 256 pixels.
Le cadrage élargi est limité si son grand côté est inférieur à la taille
demandée ou si le petit côté du visage mesure moins de 16 pixels. Dans
ce cas, le portrait SQLite reste affiché si son petit côté, plafonné à
la taille de la tuile, dépasse de plus de 25 % le petit côté du visage
dans le raster orienté. La marge laisse la priorité au contexte lorsque
les dimensions sont proches. Le libellé indique la représentation retenue.
Cette heuristique compare l’échantillonnage, sans mesurer le flou, la
compression ou la netteté réelle. Une interpolation ne crée aucun détail.
Le zoom volontaire reste disponible et ne change pas la décision du cache.

Le portrait du visualiseur suit une seule occurrence sélectionnée. Une
sélection multiple n’a pas de portrait unique. Le changement de catalogue
ferme la fenêtre. La disponibilité, une nouvelle détection, un déplacement
ou une modification d’original signalés par le magasin actif retirent les
pixels incompatibles sans attendre le bilan de campagne. Les chemins UNC
suivent la comparaison Windows sans distinction de casse. Les cellules
recyclées restent bloquées pour ces occurrences jusqu’à la projection
fraîche. Un changement de nom conserve les rasters détaillés. Le catalogue
ne détecte pas instantanément les écritures d’un autre processus ou une
modification de fichier sans changement d’empreinte observable.

## Coût du zoom du visualiseur

Le zoom à partir de 2× possède un créneau indépendant unique pour le
processus. Il ne bloque pas derrière les décodages de la galerie et ne
déloge pas ses rasters. Une même photo peut être décodée deux fois.
Pour un workspace, les quatre créneaux d’originaux de la galerie et le
zoom autorisent cinq décodages simultanés au total, dont au plus trois
distants. Les sondes, aperçus externes et la galerie principale ont leurs
propres ressources. Un NAS lent peut occuper le créneau du zoom après
annulation. Le changement de source annule la demande et retire l’image.
La publication exige la demande courante, la même empreinte vérifiée et
la même orientation. Aucune saturation réelle SMB n’a été mesurée.

Aux 128 Mio des trois caches du workspace peuvent s’ajouter le zoom
actif (jusqu’à environ 14,1 Mio en BGRA pour 1 920 × 1 920), les tuiles
visibles (jusqu’à 256 Kio par recadrage 256 × 256), des images encore
référencées après éviction et, temporairement, les tampons de copie,
les décodages concurrents et les allocations WIC. Le budget des caches
ne constitue donc pas une borne du processus.

## Protocole Windows

1. Ouvrir un catalogue de travail, sélectionner une personne comportant
   plusieurs occurrences, essayer les trois modes, régler cadrage et
   taille séparément. Inclure une photo en portrait et une photo miroir.
2. Sélectionner des occurrences avec Ctrl et Maj. Changer de mode, vérifier
   la sélection, confirmer une association, puis vérifier son statut.
3. Double-cliquer sur une occurrence parmi plusieurs de la même photo.
   Vérifier la sélection dans la liste et la surbrillance du bon visage.
   Agrandir dans le visualiseur puis revenir à la galerie.
4. Essayer les tris sur plusieurs pages. Vérifier la priorité aux
   associations fragiles ou à revoir et les dates manquantes.
5. Avec des portraits SQLite persistés, rendre le NAS temporairement
   inaccessible. Vérifier le repli explicite, l’annulation lors du
   défilement et l’ouverture de Personnes pendant une lecture.
6. Fermer puis rouvrir Personnes, puis redémarrer l’application. Vérifier
   les réglages de galerie et la conservation des paramètres SFace.
7. Sur plusieurs dizaines de photos, faire défiler rapidement, alterner
   mode et cadrage pendant une réindexation. Remplacer ou réorienter un
   original et vérifier le retrait des anciennes régions avant la fin.
8. Comparer les visages de groupe à 1, 2, 5 et 10 % de la largeur en
   paysage et en portrait. Vérifier le libellé SQLite ou la limitation
   du cadrage puis ouvrir le zoom volontaire.
9. Confirmer une association, rendre la détection historique, vérifier
   les deux mentions et l’absence de rectangle historique. Couper le NAS,
   renommer la personne, actualiser et alterner entre deux occurrences.
   Vérifier le maintien du bon portrait et l’absence de portrait précédent.
10. Essayer les flèches sur les quatre réglages, puis dans les tuiles
    avec Début, Fin, Entrée, Ctrl+A, Maj et Ctrl. Fermer et rouvrir
    rapidement pendant une sauvegarde et vérifier aussi la visibilité
    des régions, Ollama et les seuils de regroupement.

Sur un bureau Windows interactif, exécuter `dotnet run --project ImageCatalog.Wpf.WindowsTests -c Debug`
puis répéter en Release. Avec `-- --background`, la séquence nécessitant
le focus clavier natif est exclue. Les mesures portables ci-dessous ne
mesurent ni WIC ni SMB.
7. Si deux identités anonymes représentent la même personne, comparer
   leurs galeries et utiliser la fusion manuelle existante.

Les tests portables et les compilations Windows peuvent être exécutés
sur Linux. Le rendu WPF, WIC, la mesure de latence NAS et les tests
d’interaction sur un bureau Windows restent une validation distincte.
Le banc portable `dotnet run --project ImageCatalog.Wpf.Tests -c Release
-- --people-validation-benchmark` simule le cache et le cadrage de
20, 100 et 500 occurrences, sans temps de décodage ni accès au NAS.

| Occurrences parcourues | Demandes simulées | Rasters produits | Cache retenu | Allocations cumulées |
| ---: | ---: | ---: | ---: | ---: |
| 20 | 20 | 10 | 15 Mio | 15,0 Mio |
| 100 | 100 | 50 | 31,5 Mio | 75,0 Mio |
| 500 | 500 | 250 | 31,5 Mio | 375,2 Mio |

Relevé Linux x64 en Release avec deux occurrences par photo. Les
allocations couvrent le défilement simulé complet, tandis que le cache
reste sous son plafond. Le premier lot simulé a pris 17,0 ms à froid
pour 20 éléments et de 0,4 à 3,0 ms pour les deux lots suivants de
24 éléments. Ces temps excluent le décodage WIC, le rendu et le NAS.

## Lecture des portraits associés

| Fond | Lecture |
|---|---|
| Blanc | Association manuelle ou confirmée par une personne, même si sa première origine était automatique. |
| Vert | Association automatique solide selon la décision enregistrée. |
| Rouge, jaune puis jaune-vert | Association fragile, du seuil d’admission au seuil de référence fiable. Le jaune marque le milieu de l’intervalle. |
| Rouge avec « À réexaminer » | Preuve technique à revoir. La similarité peut avoir été élevée. |
| Gris bleuté | Visage libre ou fondateur sans comparaison exploitable. |

Le dégradé utilise le minimum du meilleur cosinus et du cosinus d’ancrage.
Avec les seuils historiques d’admission et de référence fiable, la position
est le rapport de la distance au seuil bas sur l’écart des seuils, borné
entre 0 et 1. L’interpolation sRGB relie le rouge `#FFABAB` à 0, le jaune
`#FFE790` à 0,5 et le jaune-vert `#D1E6A0` à 1. Les dépassements saturent
aux extrémités. Le vert `#A6E5B0` est réservé aux liens solides documentés.
Des seuils égaux ne définissent pas de dégradé pour un lien fragile.

Les liens automatiques sans score, ancrage ou seuil exploitable, avec
valeur non finie, hors de [-1, 1] ou seuils inversés sont gris bleuté
`#F0F3F8`. « À réexaminer » reste rouge et la confirmation humaine reste
blanche en priorité. Aucun paramètre courant ne recolore les anciennes
preuves. Il ne s’agit pas d’une probabilité. La sélection conserve son
contour bleu au survol et au focus clavier. Le contraste calculé du texte #172332 sur les six fonds de référence
varie de 8,82 à 15,87 pour 1. Le texte foncé et les badges
indiquent les conflits, l’historique, les rejets et la continuité.

Une personne anonyme n’a pas de nom principal. Une personne inconnue a
été masquée volontairement, avec ou sans nom. **Toutes les personnes
actives** réunit les visibles et les inconnues. Le filtre de nom s’applique
ensuite. La suppression est distincte du classement et de l’ignorance
d’un seul visage.

## Protocole Windows R5a bis

Utiliser une copie de catalogue. Exécuter également les tests natifs
dans une session Windows interactive, puis répéter avec `-- --background`.

```powershell
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Debug
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release
```

Vérifier que la sélection conserve le fond, que la confirmation humaine
passe au blanc et que le passage entre portraits, cadrages et photographies
préserve les badges. Fermer une comparaison pendant une lecture réseau.
### Scénario A — Reconnaissance ambiguë

1. Ouvrir un catalogue possédant des ambiguïtés.
2. Sélectionner un visage ambigu.
3. Consulter les personnes candidates.
4. Examiner les scores disponibles.
5. Examiner les visages de référence exacts.
6. Afficher les photographies complètes.
7. Associer manuellement le visage à la bonne personne.
8. Vérifier la résolution de l'ambiguïté.

### Scénario B — Consultation depuis une personne

1. Sélectionner une personne possédant des candidatures ambiguës.
2. Ouvrir la liste de ces candidatures.
3. Comparer les visages.
4. Confirmer les associations correctes.
5. Rejeter les candidatures incorrectes.
6. Vérifier les compteurs.

### Scénario C — Rejet durable

1. Sélectionner une ambiguïté.
2. Rejeter une personne candidate.
3. Vérifier la réouverture de la preuve historique, la mention du rejet et la possibilité de confirmer directement le second candidat. Fermer sans confirmer pour contrôler la file. Sur une copie distincte, confirmer puis vérifier la conservation au rejeu.
4. Relancer le regroupement.
5. Vérifier que la personne rejetée n'est pas attribuée automatiquement.
6. Corriger volontairement le rejet si nécessaire.

### Scénario D — Personne inconnue

1. Sélectionner une personne anonyme.
2. La déclarer inconnue.
3. Vérifier sa disparition de l'annuaire habituel.
4. Activer le filtre des personnes inconnues.
5. Vérifier que tous ses visages sont conservés.
6. Relancer le regroupement sur de nouvelles photographies.
7. Vérifier qu'elle peut être reconnue de nouveau.
8. La remettre à identifier.
9. Vérifier sa réapparition.

### Scénario E — Suppression

1. Sélectionner une personne.
2. Examiner le dialogue de confirmation.
3. Supprimer la personne.
4. Vérifier sa disparition de l'annuaire actif.
5. Vérifier que ses anciens visages restent disponibles.
6. Vérifier la conservation des photographies et des embeddings.
7. Vérifier que les sources absorbées ont disparu et qu’aucune annulation de suppression n’est proposée.
8. Relancer le regroupement et vérifier que les identifiants supprimés ne réapparaissent pas.

### Scénario F — Réassociation directe

1. Sélectionner un visage associé à la personne A.
2. Utiliser « Associer à une personne ».
3. Choisir la personne B.
4. Vérifier que le visage est retiré de A et associé à B.
5. Vérifier la validation humaine.
6. Vérifier qu'aucune dissociation préalable n'a été nécessaire.
7. Relancer le regroupement.
8. Vérifier que le visage ne revient pas automatiquement vers A.

### Scénario G — Sélection mixte

1. Sélectionner plusieurs visages associés à différentes personnes.
2. Ajouter un ou plusieurs visages sans association à la sélection lorsque la vue le permet.
3. Utiliser la même commande d'association.
4. Choisir une personne de destination.
5. Vérifier que l'ensemble des visages lui est associé.
6. Vérifier les rejets pertinents.
7. Vérifier les compteurs des anciennes personnes.

### Scénario H — Consultation hors ligne

1. Rendre le modèle SFace indisponible.
2. Rendre temporairement le NAS indisponible.
3. Consulter les personnes et les ambiguïtés.
4. Vérifier la disponibilité des portraits SQLite.
5. Réaliser une correction manuelle admissible.
6. Vérifier l'absence de dépendance à l'inférence ONNX.

## Mesures de consultation et d’édition

Exécution Linux x64 Release par `dotnet run --project ImageCatalog.Tests -c Release -- --identity-benchmark`.
Chaque catalogue synthétique contient deux personnes, dont une inconnue.
Le regroupement se limite à 52 photographies avec deux références et
50 candidatures ambiguës. Les 50 liens sont attribués en bloc puis la
personne est supprimée définitivement. Temps en millisecondes pour un passage
par taille, premier passage à froid. Le rafraîchissement relit l’annuaire
et vérifie que la personne n’a plus de liens. Ces mesures excluent le rendu
WPF, le NAS et l’inférence. Elles ne simulent pas 5 000 ambiguïtés simultanées.

| Occurrences | Page | Détail | Annuaire | Filtre | Compteurs | Attribution | Suppression | Actualisation |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 | 8,1 | 46,4 | 6,2 | 4,4 | 2,9 | 35,2 | 36,6 | 8,3 |
| 500 | 6,9 | 9,5 | 4,7 | 4,7 | 2,9 | 26,4 | 21,5 | 8,1 |
| 1000 | 7,1 | 10,5 | 5,4 | 4,8 | 3,2 | 28,8 | 22,4 | 9,1 |
| 2500 | 7,8 | 14,4 | 5,4 | 6,1 | 5,7 | 32,5 | 20,1 | 10,2 |
| 5000 | 8,3 | 11,2 | 4,8 | 4,7 | 9,3 | 21,8 | 20,7 | 13,5 |

## Actions contextuelles et examen après suppression

Le ruban suit la zone d’interaction et la sélection. Revenir dans l’annuaire
rend **Outils de personne** accessible malgré une ancienne sélection de visages.
Un clic droit, la touche Menu ou Maj+F10 donne accès aux actions de l’élément.

- Dans l’annuaire, la personne pointée est sélectionnée avant le menu.
  Celui-ci propose la fiche, les visages, les photographies, les noms, les
  candidatures, la fusion et son historique. Le classement proposé dépend
  de l’état. **Supprimer la personne**, en dernier, exige la prévisualisation
  et la confirmation définitive habituelles.
- Les trois modes de galerie, la liste des régions et les cadres vérifiés
  utilisent les commandes de visage. Cliquer dans la sélection conserve le
  groupe. Cliquer en dehors sur un autre visage le sélectionne seul.
  **Associer à une personne** accepte aussi les sélections mixtes.
  Les actions individuelles, dont le portrait et l’examen, exigent un seul visage.
- La liste et la grille photo ouvrent l’original, le dossier ou la fiche,
  avec accès aux visages et associations. Une présence sur toute la photo
  propose la consultation, le transfert ou le retrait du lien. Un lien facial
  cible l’occurrence correspondante. Aucune action ne supprime le fichier.
- Dans la comparaison, utiliser le menu de la candidature pour voir la
  personne, ses visages ou les références, confirmer, rejeter ou corriger
  un veto selon l’état. La correction est limitée à la destination active,
  y compris les rejets issus d’identités absorbées.

Une preuve historique peut être techniquement périmée, invalidée par la
perte indirecte d’une référence ou incomplète après suppression d’une
candidature. L’écart d’origine compare les candidats de l’époque. Les scores
restants ne sont pas recalculés. Après rejet de A puis suppression de A,
B reste examinable si l’examen était engagé et si le visage et B restent
admissibles. La décision appartient à l’utilisateur. Sans candidat actif non
rejeté, le visage libre quitte la file et reste disponible pour identification.

### Vérifications complémentaires sur bureau Windows

Exécuter les tests natifs au premier plan sans manipuler la souris pendant
l’injection de clics, en Debug puis Release.

```powershell
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Debug
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release
```

Sur une copie de travail, ouvrir le menu d’une autre identité, contrôler
le nom et les décomptes de la confirmation puis annuler. Répéter avec une
inconnue. Vérifier les trois présentations, le contour bleu, Ctrl+clic,
les zones vides et le clavier après défilement, changement de page et de
personne. Contrôler une photo à plusieurs cadres et une présence globale.
Tester le menu de candidature après un rejet et une suppression. Pendant
une campagne, vérifier qu’aucun ancien menu ne permet une modification.
Comparer le [rapport de campagne](reconnaissance-wpf.md#diagnostiquer-un-regroupement-sans-résultat)
et les compteurs de l’annuaire.

## Durée de validité d’un menu

La mise à jour des commandes, le focus et les compteurs seuls ne ferment
plus le menu. À l’ouverture et avant exécution, la fenêtre vérifie la
génération, le catalogue actif, la navigation, la disponibilité et les
identifiants sélectionnés sur la surface concernée. Le menu ne conserve
pas de conteneur recyclé comme cible. Une nouvelle ouverture, une lecture
qui remplace la projection, une sélection différente, une modification
notifiée, une campagne incompatible ou la fermeture de la fenêtre
invalident l’ancien contexte. Une deuxième demande dans l’annuaire peut
remplacer la première pendant la lecture. Seule la dernière peut aboutir.
La suppression utilise encore la prévisualisation et la confirmation de
la personne sélectionnée, puis la revalidation dans la transaction.

### Liens hors de la page des visages

La fiche charge les liens de la photographie et une page de 60 occurrences
courantes. Elle ne reprend pas les filtres de la galerie. Un ancien visage
ou un visage au-delà de cette page peut donc être absent de la liste des
régions alors que son lien existe toujours. Dans **Associations de la photo**,
le menu agit directement sur les liens sélectionnés, indépendamment des
régions sélectionnées ailleurs. Consulter une personne ou afficher une
occurrence exige un seul lien. La réaffectation et le retrait vérifient
chaque observation dans une transaction sans charger l’original.

**Afficher l’occurrence exacte** place le visage demandé en tête de la page,
y compris pour une ancienne détection. La commande est absente pour une
présence sur toute la photo. Une occurrence historique ne redevient pas
associable. Le menu de la liste des régions ou d’un cadre vérifié reste
celui des visages. Le visualiseur signale une occurrence disparue sans
sélectionner un autre visage à sa place.

### Essai interactif complémentaire

Sur une copie, enchaîner rapidement deux clics droits sur des personnes
distinctes. Contrôler la dernière identité dans le dialogue de suppression
et annuler. Utiliser Menu puis Maj+F10, parcourir les commandes avec les
flèches et fermer par Échap. Recommencer en changeant la page, le filtre,
la sélection ou le catalogue. Tester une sélection multiple de liens,
une réaffectation et un retrait sur la copie. Vérifier qu’aucune commande
obsolète ne peut modifier la nouvelle sélection.

Les essais automatisés natifs injectent le clic droit et les raccourcis
Menu et Maj+F10 uniquement sur un bureau interactif au premier plan.
Le mode `--background` conserve les contrôles WPF et les vérifications
programmatiques, sans injection d’entrée système. Il ne valide pas les
gestes natifs. Pour les deux modes, la compilation seule laisse les essais
Windows en attente.

## Examiner un lien ou un rapprochement

Le badge distingue confirmation humaine, fondateur, lien solide, fragile et
lien à réexaminer. La disponibilité effective comme référence dépend aussi
du fournisseur et de la fraîcheur vérifiés en campagne. Le portrait choisi
pour l’annuaire ne décide jamais de cette admissibilité. Le blanc reste
réservé aux liens humains. Le vert documente une décision solide. Le dégradé
fragile utilise le plus faible des scores bruts et d’ancrage enregistrés avec
les seuils de la décision. Le rouge signale le réexamen, le gris bleuté les
données insuffisantes. Le contour de sélection reste indépendant.

Dans une correction, le premier portrait est le visage à transférer et le
second l’ancrage proposé. La confirmation explicite applique la commande
d’association et rejette l’ancienne identité pour ce visage. Une fusion
passe par sa prévisualisation habituelle avec inversion possible. Fermer
ou passer à la suite n’enregistre aucun rejet entre personnes. Une édition
peut rendre la liste caduque. Relancer la recherche après validation.

### Après stabilisation R4c

Une invalidation technique conserve les rôles, scores et personnes de la
preuve. Elle signale immédiatement les descendants automatiques et rend
historiques les ambiguïtés dépendantes. Une confirmation humaine indépendante
coupe la chaîne. Un lien renforcé reste automatique et conserve son identifiant.
La fusion volontaire utilise la même prévisualisation dans les deux sens.
Un conflit humain apparaît séparément sans bouton de fusion. Vérifier les
rejets dans la fiche et corriger explicitement si nécessaire. Une fusion
manuelle indépendante reste accessible depuis la fiche.

Le motif de création avec comparaison incomplète est historique. La recherche
de rapprochements indique si des personnes sont encore indisponibles, si la
comparaison est désormais possible et si une proposition concerne la personne.
Le dernier indicateur peut recouper les deux premiers. Une confirmation humaine
du fondateur résout le signalement courant. Aucun classement inconnu implicite.

## Publication des noms

Une confirmation applicable sans contradiction peut être publiée par la [commande XMP](synchronisation-identites-xmp.md). Une personne inconnue, une candidature, un lien fragile ou à réexaminer ne le peuvent pas. Le choix des associations automatiques solides est explicite. Après reclassement, correction, fusion, annulation ou suppression, rejouer la commande sur toutes les photos concernées. Les sauvegardes antérieures peuvent encore contenir les anciens noms.

## Analyse référencée expérimentale R6b

La synchronisation peut publier les identifiants IPTC persistants avec `--public-person-ids`. Ils permettent de relier plusieurs photos. Le ruban Analyse et les commandes `--analyze-references` et `--resolve-people-references` utilisent le même traitement par photo sans SQLite. Le schéma v11 reste inchangé. Voir le [contrat, les protections et les limites](analyse-semantique-referencee.md).
