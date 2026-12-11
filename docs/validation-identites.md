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
