# Analyse sémantique référencée R6b
> Les premières mesures ci-dessous précèdent la consolidation documentaire. Le [parcours actuel](fusion-metadonnees-xmp.md) relit les en-têtes en analyse et ajoute un contexte filtré aux alias locaux.

## Utilisation

Travailler sur une copie autorisée. Dans Personnes, choisir **Identifiants IPTC persistants** lors de la synchronisation pour exporter les identités. Ces identifiants publics permettent de relier plusieurs photographies entre elles. Le registre privé et les sauvegardes peuvent contenir des noms en clair. Les alias réduisent l’exposition nominative sans anonymiser l’image, qui peut montrer des personnes identifiables ou du texte nominatif.

```sh
ImageCatalog.Cli --sync-people-xmp --catalog photos.imc --all-catalog --public-person-ids --dry-run
ImageCatalog.Cli --analyze-references photos --recursive --model qwen3.5:4b --dry-run
ImageCatalog.Cli --analyze-references photos --recursive --model qwen3.5:4b
ImageCatalog.Cli --check-analysis-freshness photos --recursive --filter CollectiveStale
ImageCatalog.Cli --resolve-people-references photos --recursive --dry-run
```

Retirer le drapeau de simulation pour appliquer chaque écriture. Les trois commandes référencées acceptent aussi un fichier et fonctionnent sans catalogue. Garder la même sélection et la même convention de nommage (`--naming append` pour photo.jpg.xmp). Pour repartir de zéro, ajouter `--force` à l’analyse. La simulation peut appeler Ollama et conserver un checkpoint. Pour reprendre après interruption, relancer sans forçage avec les mêmes paramètres et le même `--state`. Une génération forcée interrompue garde son interdiction d’importer les anciens résultats. Utiliser des chemins d’état distincts pour des campagnes indépendantes.

Dans WPF, le ruban Analyse distingue analyse, forçage, actualisation des noms et diagnostic filtrable. Il réutilise les préférences existantes de modèle, consigne, simulation et traitement du dossier. Le forçage ne change pas les préférences persistantes. Après publication, la comparaison au catalogue actif permet de réessayer une indexation manquée même si les octets sont déjà conformes. Une erreur de catalogue est comptée séparément. Une réindexation reste possible.

## Contrats vérifiés et choix

La référence technique IPTC Photo Metadata 2021.1 et la table XMP2.pl d’ExifTool 13.25 décrivent PersonInImageWDetails, PersonId et PersonName. Le champ PersonInImage de R6a reste présent. Un export explicite ajoute une ressource par PersonId SQLite distinct, y compris pour deux homonymes. Le lien dans les extensions MWG utilise le namespace privé icp de Publication. L’option historique --include-ids contrôle toujours les diagnostics internes. PublicV2 dans Publication inventorie URI, libellés et rattachements gérés. La comparaison structurelle conservatrice peut refuser un reformatage externe. Les anciens registres sans PublicV2 restent lus.

Exemple simplifié avant enrichissement, avec les préfixes du compagnon.

```xml
<mwg-rs:Extensions rdf:parseType="Resource"><ic:Occurrence>abc</ic:Occurrence></mwg-rs:Extensions>
```

Après enrichissement, la structure IPTC se trouve sur la description de la photo et le lien dans la région.

```xml
<Iptc4xmpExt:PersonInImageWDetails><rdf:Bag><rdf:li rdf:parseType="Resource">
  <Iptc4xmpExt:PersonId><rdf:Bag><rdf:li>urn:uuid:550e8400-e29b-41d4-a716-446655440000</rdf:li></rdf:Bag></Iptc4xmpExt:PersonId>
  <Iptc4xmpExt:PersonName><rdf:Alt><rdf:li xml:lang="x-default">Anne</rdf:li></rdf:Alt></Iptc4xmpExt:PersonName>
</rdf:li></rdf:Bag></Iptc4xmpExt:PersonInImageWDetails>
<mwg-rs:Extensions rdf:parseType="Resource">
  <ic:Occurrence>abc</ic:Occurrence>
  <icp:PersonRef>urn:uuid:550e8400-e29b-41d4-a716-446655440000</icp:PersonRef>
</mwg-rs:Extensions>
```

Sans PublicV2, le lecteur accepte un sac IPTC avec nom x-default et URI absolues distinctes. Il choisit la première URI par ordre ordinal et ne consulte jamais son adresse. Il ne localise pas ces personnes à partir des noms MWG. Les doublons et les annotations incomplètes bloquent l’analyse référencée. Si les deux sources coexistent, seule la projection gérée est utilisée.

## Aperçu et modèle

Le moteur unique applique AutoOrient à la première trame et ajuste le champ entier dans 512 × 512 sans marge. Pour les visages gérés, le cache contient déjà les rectangles orientés. Le lecteur vérifie leur projection MWG dans l’image stockée, la géométrie publiée, la taille et la date de la source. Il compare les dimensions orientées et l’orientation lors du décodage. La réduction conserve les coordonnées normalisées. Une occurrence utilise l’URI urn:imagecatalog:face suivie de la version UUID de l’inférence et de l’identifiant local. Une version absente empêche la localisation.

Exemple de la projection à alias envoyée au modèle, en plus de l’image et de la consigne.

```json
{"schemaVersion":2,"image":{"width":512,"height":256,"coordinates":"normalized-top-left"},"persons":[{"id":"IC_P1","faces":["IC_F1"]}],"faces":[{"id":"IC_F1","person":"IC_P1","region":{"x":0.1,"y":0.2,"w":0.2,"h":0.3}}]}
```

Les alias suivent l’ordre ordinal des URI. Limites de 128 personnes, 256 occurrences, 32 768 caractères JSON et 128 pointeurs par fragment. La limite du prompt en caractères est une estimation, sans décompte des jetons visuels. La consigne saisie par l’utilisateur est transmise telle quelle. Éviter d’y saisir des noms. Le client demande du JSON et vérifie localement les champs PhotoText, puis le XML. Trois essais de contenu au maximum, en complément des tentatives réseau. Les mots-clés ne peuvent contenir ni # ni chevron ouvrant. Il n’existe pas de détecteur général des noms inventés en texte libre.

Le profil limité TEI P5 persiste du texte et des balises vides à URI. Le lecteur interne accepte également les anciens fragments locaux tels que `<ptr type="face" target="#IC_F1"/>`. Le parseur séquentiel refuse les autres éléments, les attributs supplémentaires, les alias inconnus ou incompatibles, les DTD et les instructions de traitement. La forme durable est un seg dans http://www.tei-c.org/ns/1.0 avec cibles URI. Il ne s’agit pas d’un document TEI complet. Une référence syntaxiquement valide peut désigner la mauvaise personne. En cas de doute, la consigne demande une formulation impersonnelle. Aucun gain de qualité visuelle n’est établi.

## Série, reprise et fraîcheur

ReferenceRunner ordonne les chemins complets et ouvre la session exclusive. CatalogPipeline mutualise lectures bornées, travailleurs, annulation, réduction hiérarchique, révision, sauvegardes et finalisation. ReferenceCampaign, IReferenceModel et IReferenceStore isolent la projection, les prompts et la publication référencés. Un compagnon absent ou sans personnes donne deux listes vides. Une projection malformée bloque le travail dépendant. Corriger la cause et reprendre.

Les alias initiaux IC_P1 et IC_F1 sont locaux. Les URI triées permettent ensuite de réattribuer le même alias collectif à une identité dans toute la sélection, indépendamment du nom. IC_I3IC_F1 reste propre à IC_I3. Le préfixe est réservé même hors frontière de mot et en casse différente. Nikon F3, Formule F1, parking P2, Intel i7 et une adresse web ordinaire restent possibles. Le lecteur rejette les URI humaines connues dans le texte local, les URN et les UUID. Ces contrôles ne détectent pas tous les identifiants arbitraires ou reformulés.

Les réductions JSON séparent contexte, lieux, activités, objets, incertitudes et observations qualifiées. Chaque triplet image, personne et visage facultatif doit provenir du lot courant ou des faits du niveau précédent. Les faits produits au premier niveau sont indexés dans LocalFacts par image. Les niveaux supérieurs peuvent en omettre sans les faire disparaître de la révision locale. Le dernier résumé est expurgé des faits avant diffusion. Chaque révision reçoit uniquement sa projection, son observation initiale et le contexte commun enrichi des faits de cette photo. Une activité dans une autre image ne prouve aucune action locale. Le modèle peut néanmoins inventer une relation ou omettre une réserve. Le contrôle structurel ne prouve ni la véracité ni l’exhaustivité du texte.

Chaque lot admet au plus 128 faits et 16 000 caractères de synthèse. La réduction est bornée à 16 niveaux et le checkpoint conserve au plus 1 024 lots intermédiaires. Le contexte local recomposé est soumis à la même limite de synthèse et le prompt de révision à min(32 768, fenêtre − 2 048) caractères. Un dépassement interrompt le traitement sans troncature silencieuse. Le lecteur XMP limite le document à 512 K caractères. Le JSON d’état complet n’a pas de plafond global supplémentaire, sa taille dépend de la série.

Le checkpoint JSON atomique ajoute une extension facultative versionnée aux photos. Il conserve dimensions, dépendances, observation initiale, lots, synthèse et révision validés. Les anciens états classiques restent lisibles. Après finalisation, Analysis v2 conserve dans le XMP les fragments initiaux et révisés, la synthèse, les dimensions et les clés nécessaires au rejeu. La résolution des anciens modèles v1 reste possible. Les empreintes SHA-256 contrôlent la cohérence sans authentifier le producteur.

| Changement | Conséquence |
|---|---|
| Libellé seul | Résoudre localement les URI, sans réécriture grammaticale ni inférence |
| Source, orientation ou géométrie gérée, personne ou lien | Revoir la projection, recalculer les observations dépendantes et contrôler la série |
| Sélection ou découpage des lots | Réutiliser les observations compatibles, revoir synthèse et révisions |
| Modèle, URL, fenêtre, consigne ou profil d’aperçu | Nouvelle configuration. Forcer si un modèle a changé derrière le même tag |
| Titre ou description x-default modifié hors application | Conflit à examiner manuellement, y compris en mode forcé |

Le contrôle hors ligne distingue Current, Rename, Stale, Missing, ClassicOrExternal, Conflict, InvalidProjection et Error. Les filtres CollectiveStale et RevisionStale indiquent une invalidation constatée. SelectionChanged distingue les changements de sélection. Incomplete et Unknown permettent de rechercher les historiques incomplets ou indéterminés. Ils ne comparent pas une future consigne ou un modèle distant. Le timbre taille/date limite les lectures NAS. Une substitution à taille et date identiques peut passer inaperçue.

Le pipeline réobserve les dépendances avant publication et en fin de parcours. Un renommage compatible peut être résolu sur les données relues. Le writer partagé contrôle les octets avant remplacement atomique. Une course externe après le contrôle collectif peut laisser une série partiellement écrite. Reprendre après stabilisation des fichiers. La synchronisation d’une fusion, dissociation ou suppression qui modifie les liens retire les textes x-default gérés et le modèle devenu inapplicable. Vérifier la série puis relancer l’analyse.

Au premier enrichissement, le mode référencé conserve une base éditoriale distincte du texte publié. Les autres langues sont conservées et les mots-clés sont réunis par défaut. Après publication, une divergence externe de x-default reste bloquante. Voir le [guide des politiques et mesures actualisées](fusion-metadonnees-xmp.md).

## Consolidation du SHA 186ec80

La clé collective inclut le profil IC-aliases/5-leaf-facts/1. Les anciens lots de synthèse sont ainsi isolés sans invalider les fragments initiaux à URI. Le XMP Analysis v2 ajoute deux champs facultatifs, Facts et Membership, omis si absents pour conserver les anciennes empreintes. Le nouveau RevisionKey concatène les SHA-256 de l’observation sérialisée avec sa projection, des dépendances individuelles et du contexte local recomposé. Le changement d’un lot relance la synthèse, mais une révision dont les trois entrées restent identiques est réutilisable. Le rejeu après nettoyage requiert la concordance des entrées et de la synthèse des compagnons. Les fragments v1 restent résolubles hors ligne.

### Diagnostic de série

Membership résume les chemins complets ordonnés. Scope résume les chemins et les dépendances visuelles. Aucun des deux ne restitue une liste de membres. Les chemins ne sont pas publiés. Le contrôle hors ligne est relatif à la sélection observée.

| Situation | Interprétation |
|---|---|
| Même sélection, même portée et même synthèse | History Current, ScopeCompatible vrai sous réserve du modèle et de la consigne |
| Ajout, retrait, déplacement ou réunion de séries | SelectionChanged si l’empreinte d’appartenance diffère. Réexaminer la synthèse. L’historique inconnu ne rend pas les textes locaux faux |
| Appartenance vérifiée et portée modifiée | History Stale, traitements dépendants à revoir |
| Résultat absent ou publications discordantes pour les membres attendus | History Incomplete sur les membres vérifiables. Missing pour une photo sans analyse |
| Ancien registre sans preuve suffisante | History Unknown. Un hash seul ne retrouve pas les autres membres |
| Nom seul modifié | Rename, résolution locale sans nouvelle observation |

### Concurrence et reprise

Une campagne conserve le niveau de réflexion demandé à son démarrage, y compris pendant les corrections. Reprenez avec le même `--think` ou le même niveau WPF. Un changement de niveau sélectionne une autre génération de checkpoint. La valeur initiale `false` reste compatible avec les anciens états. Le choix `default` suit les réglages du serveur, susceptibles d’évoluer. Modifier seulement l’affichage ou `--show-thinking` préserve les résultats réutilisables. La résolution hors ligne ne nécessite aucun accès à Ollama.

Les captures immuables sont confrontées aux données relues après l’analyse, à la construction et à la validation de la synthèse, après révision, avant écriture et à la vérification finale. Les lots initiaux nouvellement calculés revérifient leurs propres entrées. Sur une campagne avec travail effectif, le moteur effectue au plus trois balayages supplémentaires pendant la publication, espacés de ⌈N/4⌉ photos. Il vérifie aussi la photo écrite après les rappels de réconciliation et publication. Le nombre de contrôles de fichiers est linéaire en N. Les lectures des originaux hors décodage utilisent les timbres.

Une modification structurelle détectée arrête la suite. Les contrôles périodiques laissent une fenêtre entre deux passages. Un retour exact de A vers B puis A peut être invisible et reste compatible si les données consommées étaient celles de A. Il n’existe aucune génération monotone externe ni garantie contre un remplacement indiscernable au timbre. Aucun verrou SQLite de longue durée ni restauration automatique des XMP.

Après interruption, conserver l’état JSON et reprendre sans forcer. Les Sidecar des photos enregistrées renseignent les publications connues. Une interruption entre remplacement et sauvegarde peut laisser le disque en avance. La reprise relit le disque. Partial signale des écritures de cette exécution avant interruption, Obsolete une divergence visuelle ou de provenance observée par la vérification, IndexPending un échec d’actualisation SQLite. Une annulation ou un conflit de lecture peut interrompre avant qualification complète. Completed signale la fin de la commande, Simulated distingue la simulation.

### Audit R1 à R8

| Point | Constat et correction | Tests et limites |
|---|---|---|
| R1 | Perte confirmée des faits au dernier niveau. Séparation des faits locaux et du contexte commun | Réduction multi-lots, fait incertain réutilisé localement et rejeu. Contenu libre non certifié |
| R2 | Acceptation prématurée confirmée. Contrôles avant sauvegarde et clés distinctes | Mutation pendant analyse, synthèse et révision. Limite ABA ci-dessus |
| R3 | Fenêtre de publication confirmée. Contrôles périodiques et après écriture | Mutation au premier et dernier rappel et pendant réconciliation. Aucun rollback global |
| R4 | Collisions confirmées. Préfixes réservés versionnés | Expressions usuelles, Unicode, alias étrangers, URI et XML. Pas de garantie générale d’anonymat |
| R5 | Absence de garantie infirmée. FaceRectangle immuable impose valeurs finies, dimensions positives et bornes strictes. La localisation gérée vérifie la détection et MWG | Bords, très petite région, bit au-delà du bord, JSON et huit orientations. Pas de correction implicite |
| R6 | Confusion confirmée entre portée et validité. Empreinte d’appartenance et état historique séparés | Sous-ensemble, membre manquant, renommage. Manifeste historique non reconstructible |
| R7 | Coût mesurable du JSON complet. Instrumentation du flux sans modifier la stratégie atomique | Mesures ci-dessous, aucune mesure physique NAS |
| R8 | Transport antérieur insuffisant. Lecture effective des lots, projections et données de révision | Corpus mixte, deux occurrences de la même identité, homonymes, visages en bordure, rejeu, contrôles négatifs. Le transport ne mesure pas la qualité visuelle |

## Audit initial du SHA 8d45a1f

Les essais de série utilisent ReferenceSeriesTests sauf mention contraire.

| Point | Constat et traitement | Vérification et limite |
|---|---|---|
| H1 | Boucle WPF distincte confirmée, remplacée par la stratégie du pipeline commun | Reprise après simulation et publication partielle. Adaptateur individuel conservé pour les anciens essais |
| H2 | Absence de projection bloquante confirmée, contexte vide accepté | Compagnon absent, série mixte. Les données invalides restent bloquantes |
| H3 | Force ignoré confirmé, nouvelle génération persistée | Quatre observations recalculées, rejeu conforme sans HTTP. Ne contourne pas les conflits |
| H4 | Absence de synthèse confirmée, alias collectifs et révision locale | Homonymes, lot et révision invalides, réduction sur 500 photos. Pertinence réelle à mesurer |
| H5 | Clés individuelles insuffisantes pour une série, ajout de portée et configuration | Changement de sélection et renommage. Limites du timbre et du tag mutable |
| H6 | Protection locale déjà présente, absence de barrière collective confirmée | Mutation pendant la synthèse et reprise. Aucune transaction multi-fichiers |
| H7 | Risque de remplacement classique confirmé à la lecture, refus explicite | Écriture classique bloquée. Pas de conversion automatique |
| H8 | Profil XML déjà restreint, contrôle du texte libre et des lots incomplet | ReferenceTests et rejets simulés. L’attribution visuelle reste invérifiable par syntaxe |
| H9 | Propriété des mots-clés non prouvée, ajout conservateur | Terme manuel conservé après forçage. Pas de nettoyage automatique |
| H10 | Rattrapage absent si publication déjà conforme, comparaison au catalogue | ReferenceResolutionTests, déconnexion et reprise. SQLite et XMP restent distincts |
| H11 | Commandes individuelles insuffisantes, sélection et filtres partagés | CLI réelle avec serveur simulé, WPF portable. Rapports agrégés et interface native à vérifier |
| H12 | Couverture collective absente, tests de série et huit orientations dans FaceCacheTests | Ni campagne NAS ni validation multimodale réelle |

## Protocole reproductible

```sh
dotnet run --project ImageCatalog.Tests -c Release -- --reference-fixture nouveau-dossier
exiftool -struct -PersonInImageWDetails -RegionInfo nouveau-dossier/fixture.xmp
for n in 1 10 100 500
do
  dotnet run --no-build --project ImageCatalog.Tests -c Release -- --benchmark-references "$n"
done
```

ExifTool 13.25 a relu deux homonymes Élodie aux URI distinctes, PersonRef, le titre « Élodie joue », la description et les mots-clés sur un compagnon synthétique après passage CLI. La vérification et la résolution fonctionnent serveur arrêté.

## Référence avant consolidation

Linux, .NET 10 Release, un processus par taille, JPEG blancs 800 × 400 sans identité, transport HTTP simulé, fichiers et checkpoints réels, sans SQLite. Un passage par taille. Durées en millisecondes arrondies. Les compteurs de phase peuvent se recouvrir, notamment les sauvegardes. Les colonnes de capture à HTTP concernent le premier passage.

| Photos | Total | Capture | Contextes | Synthèse | Publication | Sauvegardes | Nombre de sauvegardes | HTTP | Rejeu | Résolution |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 369 | 38 | 6 | 19 | 32 | 45 | 5 | 3 | 9 | 6 |
| 10 | 533 | 43 | 7 | 15 | 53 | 79 | 32 | 21 | 48 | 18 |
| 100 | 2587 | 33 | 14 | 25 | 488 | 720 | 305 | 204 | 478 | 249 |
| 500 | 12161 | 114 | 45 | 64 | 2523 | 4575 | 1513 | 1012 | 1117 | 780 |

Un compagnon créé par photo, aucun appel HTTP ni remplacement de compagnon au rejeu. Les lectures physiques des originaux et compagnons ne sont pas instrumentées séparément. Ces résultats ne prédisent ni le débit NAS ni le coût d’un modèle réel.

## Mesures après consolidation

Même protocole Linux Release. La série de 10 contient désormais trois compagnons gérés avec occurrences répétées et homonymes. Elle ne constitue donc pas une comparaison à données identiques. Les autres séries utilisent des JPEG sans projection. Les durées sont en millisecondes et correspondent à un seul passage par taille. HTTP indique les appels analyse / synthèse / révision, sans erreur simulée dans cette mesure.

| Photos | Analyse | Rejeu | Résolution | HTTP | XMP créés + modifiés | Octets XMP finaux | Décodages | Lectures XMP initiales / rejeu |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 330 | 15 | 4 | 1 / 1 / 1 | 1 + 0 | 2205 | 1 | 2 / 6 |
| 10 | 463 | 50 | 21 | 10 / 1 / 10 | 7 + 3 | 37056 | 10 | 68 / 60 |
| 100 | 2515 | 324 | 168 | 100 / 4 / 100 | 100 + 0 | 220500 | 100 | 350 / 600 |
| 500 | 12455 | 962 | 548 | 500 / 12 / 500 | 500 + 0 | 1102500 | 500 | 1750 / 3000 |

| Photos | Sauvegardes | Moyenne octets | Maximum octets | Cumul octets | Sérialisation | Écriture | Attente sémaphore | Total checkpoints |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 5 | 1388 | 2207 | 6941 | 28.98 | 5.98 | 0.09 | 39.79 |
| 10 | 32 | 11635 | 18373 | 372311 | 34.63 | 6.78 | 0.1 | 60.03 |
| 100 | 305 | 104519 | 166448 | 31878440 | 392.54 | 94.62 | 0.18 | 644.69 |
| 500 | 1513 | 521513 | 830048 | 789049024 | 2771.82 | 916.24 | 0.3 | 4607.0 |

| Photos | Capture | Contextes | Synthèse | Publication | Balayages supplémentaires | Contrôles individuels cumulés | Durée des contrôles |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 29.89 | 8.9 | 19.91 | 30.17 | 2 | 8 | 12.2 |
| 10 | 41.04 | 11.94 | 26.98 | 113.15 | 5 | 110 | 61.26 |
| 100 | 32.38 | 22.46 | 84.59 | 598.89 | 5 | 1100 | 341.22 |
| 500 | 96.11 | 202.7 | 299.0 | 2813.79 | 5 | 5500 | 1627.45 |

Le compteur de lectures des compagnons mesure les ouvertures .xmp du lecteur partagé, hors fichiers temporaires et opérations de métadonnées du système. Un décodage ouvre un original. Les timbres n’ajoutent aucun décodage. Au rejeu, aucun appel HTTP, décodage ou remplacement. Les balayages supplémentaires comptent les barrières ajoutées avant et après synthèse et pendant publication. Les contrôles cumulés incluent aussi les vérifications locales et les deux passages de vérification préexistants.

Le JSON complet est écrit en flux. Le volume sérialisé est égal au volume logique écrit pour ces sauvegardes réussies. Le temps de sérialisation estimé exclut le temps passé dans WriteAsync. Les ouvertures, fermetures et remplacements expliquent une partie de la différence avec le total. La mesure du sémaphore StateStore exclut la file du pipeline. Les compteurs s’arrêtent avant la finalisation de session. Les phases peuvent se recouvrir. Ces volumes ne mesurent pas les écritures physiques. Un journal ou une nouvelle persistance nécessiterait une étude indépendante.

Sur 500 photos, le premier passage prend 294 ms de plus (+2,4 %). Les vérifications supplémentaires et le calcul des clés locales contribuent au coût. Les 5 500 vérifications incluent 2 500 contrôles de barrières supplémentaires et restent proportionnelles à la série. La résolution et le rejeu sont plus rapides sur ce passage, sans preuve de gain statistique. Les checkpoints représentent environ 37 % de la durée simulée, avec 789 Mo logiques cumulés pour 830 Ko au maximum par sauvegarde. Le volume cumulé reste sensible à la croissance du JSON complet. La contrainte de linéarité des contrôles de compagnons ne s’étend pas au volume des sauvegardes. Aucun changement de persistance sur ces seules mesures.

## Contrôles locaux

Debug et Release sous Linux, 1 247 vérifications moteur et 520 WPF portables par configuration, zéro erreur ou avertissement de compilation. Compilation des tests Windows dans les deux configurations. Publications dépendantes du runtime pour CLI linux-x64, CLI win-x64 et WPF win-x64.

Après compilation Debug, exécuter `python3 tools/verify-reference-recovery.py`. Le serveur local introduit successivement une personne, un visage, une image et un rattachement invalides puis une occurrence étrangère, un alias brut et une URI dans la révision. Chaque erreur provoque trois essais et préserve le XMP. La correction reprend à la révision. Le rejeu ne transmet plus rien. Un autre essai CLI a vérifié la résolution d’un ancien v2 sans écriture et la distinction entre sélection modifiée et historique inconnu.

## Validations restantes

Sur un bureau Windows interactif, ouvrir PowerShell à la racine du dépôt.

```powershell
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Debug
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release
```

Simuler également une publication partielle en verrouillant le second compagnon, le libérer puis reprendre. Vérifier manuellement les filtres, le changement de dossier, l’annulation, un compagnon verrouillé et le rattrapage après déconnexion du catalogue.

Ollama indisponible sur l’hôte Linux. Sur une machine équipée, relever le digest de qwen3.5:4b via /api/tags et vérifier la capacité vision via /api/show. Employer quatre copies identiques d’une série annotée autorisée, avec homonymes, orientations, visages en bordure, actions ambiguës et scènes vides. Comparer les résultats initiaux classiques, les fragments initiaux de Series, les révisions avec seul contexte commun et les révisions avec faits locaux. Pour isoler l’apport des faits, rejouer la même requête de révision en laboratoire avec puis sans le tableau facts, en gardant les observations et le modèle identiques. Garder la même consigne et le même ordre. Enregistrer localement durées, octets échangés, tentatives et rejets JSON/XML par phase. Faire relever indépendamment les erreurs de personne, occurrence, action, nom inventé, hors-périmètre, scène vide et les abstentions. Comparer les corrections et erreurs introduites par synthèse et révision. Répéter sur des variantes expérimentales à 768 et 1 024 pixels avec des clés de profil distinctes. Aucun de ces essais visuels ni aucune comparaison de résolution n’a été réalisé ici.

## Consolidation des dépendances documentaires

Le profil individuel references/6-unified/1 et la réduction IC-aliases/5-leaf-facts/1-documentary/1 remplacent les profils de la campagne précédente. Les indices documentaires filtrés restent disponibles même si le modèle les omet dans la première observation. Les contrôles rapides ne relisent pas les profils originaux. Consulter les [modes de contrôle et résultats comparatifs](consolidation-r6b.md).

## Provenance et contexte transmis à Ollama

La récupération locale et l’utilisation documentaire sont indépendantes. La propriété facultative `Recovered` du namespace analysis/1.0 relie l’empreinte SHA-256 du nom RDF étendu et de la valeur normalisée à un masque de sources (EXIF 1, IPTC 2, XMP embarqué 4). La fusion logique et la publication utilisent la même règle. Un terme commun peut avoir plusieurs sources. Il suffit que l’une d’elles soit autorisée et que sa catégorie soit ouverte. Une propriété déjà présente dans le compagnon sans marque de récupération est traitée comme externe. Cette convention ne peut ni reconstruire une provenance ancienne absente, ni distinguer une ressaisie identique, ni garantir une protection contre l’altération du registre. Les empreintes ne chiffrent pas les données.

| Paramètre | Portée dans le contexte |
|---|---|
| Exif | Autorise la source EXIF et ouvre les champs de prise de vue sélectionnés, dont boîtier, date, optique et focale. |
| Iptc | Autorise la source IPTC et ouvre Headline. Une ville externe peut rester disponible. |
| Embedded | Autorise les contributions du XMP embarqué. |
| Location | Ouvre les lieux structurés sélectionnés, notamment ville, région et pays. Les coordonnées GPS brutes restent exclues. |
| UseTitle, UseDescription, UseKeywords | Ouvrent séparément ces catégories, y compris les valeurs externes. |
| FileName, FolderDepth | Ajoutent le nom sans extension et jusqu’à cinq répertoires parents. |

Désactiver Location ne retire pas un toponyme d’une légende, d’un dossier ou des pixels. Le filtrage des noms et identifiants connus reste actif. Les trois phases HTTP simulées vérifient les sources séparément, leur désactivation et les valeurs externes. Un changement du JSON communiqué peut invalider une observation. Le sceau de récupération ne certifie pas cette nouvelle observation.

Le diagnostic collectif reste prudent. Une dépendance modifiée peut rendre la synthèse et les révisions d’autres photos suspectes, même si leurs propres observations restent réutilisables. Aucun diagnostic plus précis n’est déduit d’un contexte partiel.

## Légendes et noms écrits en clair par le modèle

Le sujet de la légende est la scène visible. Un indice peut préciser le lieu ou une activité corroborée. Les consignes d’analyse, de synthèse et de révision excluent la date et l’heure de capture, le matériel, les réglages EXIF et le classement. Par exemple, « Élise marche sur un sentier de la Tournette » est préférable à une énumération de la date, de la focale et du boîtier. Ce sont des instructions au modèle. Aucune suppression aveugle des dates ou des marques dans un texte libre ou une légende manuelle.

### Crochets réservés aux références humaines

En mode alias, Ollama reçoit uniquement les alias de la projection. Le modèle écrit par exemple « Portrait de [IC_P1] devant un mur de pierre ». Une occurrence localisée peut être [IC_F1] en analyse ou [IC_I3IC_F1] en révision. La même convention sert à renvoyer les observations au modèle. Les champs structurés image, person et face des faits conservent leurs identifiants sans crochets. Le mode nominatif est facultatif, même sur un serveur local.

Le moteur reconnaît également une désignation exacte entre crochets dans la réponse. Pour une seule personne appelée Pierre et dont l’URI est urn:person:123, « Portrait de [Pierre] devant un mur de pierre » donne le fragment persistant suivant.

```xml
<seg xmlns="http://www.tei-c.org/ns/1.0">Portrait de <ptr type="person" target="urn:person:123"/> devant un mur de pierre</seg>
```

La légende publique affiche « Portrait de Pierre devant un mur de pierre ». Après renommage en Paul, seule la référence devient Paul. Un texte libre « Pierre et pierre » reste inchangé, même dans un ancien modèle. Un nom littéral resté dans un ancien texte libre ne suit pas le renommage.

Une collision entre un alias et le nom d’une autre identité interdit une attribution ambiguë. Pour une désignation, la comparaison est exacte, sans changement de casse, de graphie ni de longueur. Un prénom, surnom, nom composé ou incomplet convient s’il est fourni tel quel. Les crochets sont réservés au protocole. Pour un homonyme ou une désignation contenant des crochets, employer l’alias. Une désignation inconnue, complétée, ambiguë, un alias hors photo, un ancien pointeur XML proposé par Ollama ou des crochets mal formés entraînent un nouvel essai, dans la limite de trois réponses. Les mots-clés générés acceptent les références entre crochets. La consigne exclut les noms, sans rechercher le mot ordinaire « pierre ».

Le profil de série references/6-unified/1 intervient dans la configuration, les checkpoints et la clé collective via les références de chaque observation. Le profil individuel autonome passe à 5. Une nouvelle analyse peut donc recalculer les résultats de l’ancien protocole. Pour actualiser les seuls noms sans inférence, utiliser `--resolve-people-references`. La lecture hors ligne ne convertit aucun ancien texte libre. Les URI persistantes et le schéma SQLite restent inchangés.

### Identités établies et contrôle des omissions

Avec un catalogue actif, Analyser ou reprendre et Forcer la réanalyse vérifient les identités de chaque photo. Avant le premier appel Ollama, les références confirmées manquantes sont publiées dans le compagnon avec leurs identifiants IPTC et leurs régions MWG. Une simulation conserve les fichiers en l’état. Les conflits et les associations révoquées restent signalés.

En mode nominatif (`--send-reference-names`), chaque personne de la photo en analyse et en révision reçoit aussi un champ `name` exact, par exemple `Élise d’Or`. Le modèle doit écrire [Élise d’Or] sans compléter ni traduire. Le marqueur aliasRequired demande un alias unique en cas d’homonymie, de syntaxe réservée ou de crochets. Les identifications sont acquises. Les actions et les liens familiaux restent à justifier par la scène. Un personnage d’arrière-plan peut être omis.

Le contrôle de portrait est une heuristique géométrique. Avec une seule identité et une seule occurrence couvrant au moins 12 % de la surface, le titre ou la description doit contenir une référence. Ce critère peut manquer un portrait éloigné ou surcontraindre une scène. Les synthèses utilisent les alias des lots, sans ajouter les noms. Les faits locaux restent limités à leur photographie. La révision doit conserver chaque occurrence initiale et chaque personne citée, éventuellement précisée par son occurrence. Une perte déclenche une consigne corrective dans le budget de trois essais. Aucun nom n’est ajouté après coup.

Le mode de divulgation et la version du protocole participent à la fraîcheur avec les paramètres du modèle, la consigne, la source, les indices et la projection à alias. Les libellés nominatifs ne sont pas ajoutés aux clés. Une modification des indices eux-mêmes peut toutefois invalider le résultat. Le renommage seul reste résoluble localement. Une ancienne légende n’est pas régénérée à l’ouverture. Les politiques de fusion et la protection des éditions externes s’appliquent après résolution.

### Contrôle des nouvelles mentions nominatives

Le mode [effectif](confidentialite-ollama.md#choix-initial-et-migration) détermine si les noms ont été fournis. En mode nominatif, avant la conversion TEI, le client contrôle le titre, la description et les mots-clés produits à chaque étape individuelle. Les groupes entre crochets passent au parseur habituel. Les autres correspondances portent sur des désignations entières du contexte local, par longueur décroissante, avec limites Unicode. Le moteur ne devine ni prénom à partir d’un nom composé ni variante sans accent.

Une conversion automatique est réservée à un nom exact unique de plusieurs mots avec majuscules, en tête de phrase et suivi d’un verbe sujet pris en charge, par exemple « Pierre Marty contemple le lac ». Un prénom isolé, un homonyme, une casse incertaine ou un mot-clé nominatif entraîne une demande de correction dans le budget existant. Ainsi « Pierre et [Anne] » demande une reformulation. Dans « un mur de pierre », le mot en minuscules distinct du prénom Pierre reste littéral. Les graphies apostrophées ou composées qui ne satisfont pas la règle stricte doivent être indiquées entre crochets. Cette heuristique limitée au français peut refuser une mention valide ou laisser passer une variante absente des données. Elle ne modifie ni les métadonnées manuelles ni les anciens modèles.

Avant réduction, les pointeurs redeviennent des alias. L’allocation déterministe saute les numéros correspondant à une désignation réservée, sans distinction de casse. Le contexte local réserve ses propres noms. Le contexte collectif réserve ceux de toute la sélection avant d’allouer les IC_I et IC_P, puis les IC_I…IC_F. Les indices peuvent donc être discontinus. Les URI TEI restent stables. Un renommage vers une chaîne réservée peut modifier la projection temporaire.

La consigne de mentionner les sujets pertinents vaut à toute taille. Le filet de sécurité de 12 % ne détecte pas un portrait en pied ou environnemental dont le visage est petit. Les rectangles synthétiques de 60 %, 18 %, 8 % et 3 % de côté vérifient le déclenchement géométrique uniquement. Évaluer visuellement ces cas, un passant en arrière-plan et un groupe sur un corpus annoté avant de revoir ce seuil.

## Parcours unique

Les commandes WPF **Analyser ou reprendre** et **Forcer la réanalyse**, la CLI `--directory` et la forme compatible `--analyze-references` passent par ReferenceRunner. Une série peut mélanger des paysages, des visages non identifiés et des portraits nommés. Une projection vide est valide. La détection facultative ne suffit jamais à attribuer un nom. La synthèse travaille avec les alias de série et la révision ne peut conserver que des références locales autorisées.

### Catalogue et autorisation

Le contexte historique ConfirmedContext apportait une liste de noms sans désigner leurs occurrences. R6b utilise le compagnon comme source des identifiants persistants. Avec un catalogue indexé, CatalogIndexer contrôle la projection au début et lors des vérifications de fraîcheur. Pour les liens confirmés admissibles, il vérifie le nom et l’URI IPTC. Un lien localisé exige aussi l’URI de l’occurrence correspondant à la version de détection et son rectangle. Une annotation sur la photo entière ne crée aucune région.

Avec un catalogue actif, Analyser ou reprendre et Forcer la réanalyse vérifient les identités de chaque photo. Avant le premier appel Ollama, les références confirmées manquantes sont publiées dans le compagnon avec leurs identifiants IPTC et leurs régions MWG. Une simulation conserve les fichiers en l’état. Les conflits et les associations révoquées restent signalés.

### Reprise et compatibilité

La sélection des générations tient compte du profil de génération, du mode de divulgation et de la série. Un ancien checkpoint de texte libre incompatible reste sur disque. La nouvelle session réserve un fichier distinct si le chemin est déjà occupé. Elle ne déduit aucun pointeur de ce texte. Les modèles TEI valides restent résolubles sans Ollama. Les modifications manuelles sont soumises aux protections de fusion habituelles. Sur une reprise conforme, les étapes sémantiques réutilisent leurs résultats. Une détection explicitement forcée reste une opération distincte.

### Validation des réponses

Un seul mot-clé pertinent suffit pour une scène simple. La validation ne fixe aucun maximum de termes. Les limites de transport, du contexte et de génération demeurent. Un terme ordinaire en minuscules comme « pierre » peut coexister avec une personne nommée Pierre. Les mentions humaines explicites se placent entre crochets dans les termes générés. Les identifiants en clair et les balises XML restent interdits. Les erreurs de structure, de titre, de description, de mots-clés ou de références déclenchent au plus deux nouvelles tentatives avec un conseil ciblé. Le message correctif provient de règles locales. Le client ne réinjecte pas la réponse rejetée dans la consigne.

### Contrôle manuel sur Windows

Sur des copies annotées, choisir qwen3.5:4b et noter son digest. Comparer les deux commandes WPF avec et sans noms pour une randonnée sur la Tournette, des portraits rapprochés et en pied, un sujet secondaire et une série mixte. Dans la conversation, comparer le cadre orienté et les rectangles, la réponse initiale, les alias collectifs, la révision, le TEI et le rendu publié. Vérifier un cas de plus de huit termes dans le compagnon et la recherche du dernier terme. Renommer une personne puis actualiser hors ligne. Contrôler que la barre reste bleue jusqu’à l’application des métadonnées. Les transports simulés ne permettent pas d’évaluer la qualité des légendes.

Dans le titre comme dans la description, Ollama encadre les identités fournies de crochets. Un nom propre hors projection encadré par erreur est conservé comme texte ordinaire après retrait des crochets. Seules les références résolues suivent les renommages.

### Désignations partielles et cohérence des exports

Pour Olivier Marty, « [Olivier Marty] » et un alias local valide donnent un pointeur. « [Olivier] », « [Marty] » et « [Annecy] » deviennent du texte ordinaire si ces désignations sont absentes de la projection. Un prénom enregistré seul reste une désignation exacte. La résolution hors ligne ne modifie que les pointeurs. Une révision ayant perdu un pointeur initial reste soumise au contrôle de couverture, tout comme une omission manifeste sur un portrait.

La préparation et les points de vérification de la campagne contrôlent les exports du catalogue actif dans les deux sens. La publication contrôle également la projection SQLite juste avant de transmettre le texte au rédacteur. Une révocation connue entraîne une demande de synchronisation explicite. Une modification concurrente après le dernier contrôle peut encore précéder le remplacement atomique du compagnon. Les contrôles ultérieurs peuvent détecter cette divergence après une publication partielle.

Les mots-clés suivent la même convention que le titre et la description. Par exemple, « portrait de [IC_F1] » conserve une référence à l’occurrence et « [Annecy] » devient « Annecy » si ce nom est absent du contexte. La synthèse reçoit les alias de sa portée. Le compagnon XMP publie les termes lisibles. Un renommage hors ligne actualise les termes introduits par l’analyse dont la valeur est encore intacte.

Dans les faits de synthèse, les champs structurés image, personne et occurrence acceptent aussi un alias entouré de crochets. Le triplet complet doit correspondre à une observation du lot.

La synthèse accepte une chaîne ou une liste de chaînes pour les lieux, activités, objets et incertitudes. Les valeurs d’une liste sont réunies dans leur ordre avant les contrôles de portée et la sauvegarde. Une liste vide omet le champ facultatif.

Si Ollama signale la limite de génération pendant la synthèse, le journal conserve le dernier fragment reçu. Le moteur demande une synthèse plus courte au prochain essai, dans la limite existante de trois tentatives. Seule une réponse complète et validée peut alimenter le checkpoint.

Le paramètre WPF « Limite de réponse » et l’option CLI `--num-predict` règlent le nombre maximal de tokens générés par appel Ollama. La valeur initiale est 2048. Une valeur positive fixe le plafond et -1 demande à Ollama de générer sans plafond de sortie explicite. La fenêtre de contexte, les délais et les limites de réception du client restent applicables. La valeur est capturée au démarrage et participe à la clé de reprise.

La synthèse peut conserver un fait de scène rattaché à une photo sans personne ni visage. Dans le texte d’un fait identifié, les alias entre crochets doivent correspondre à sa personne ou à son occurrence. Une réserve citant des personnes du lot est écartée du contexte commun pour éviter sa diffusion aux autres photos.

## Références manuelles R7

Les pointeurs introduits par [l’éditeur](edition-manuelle-metadonnees.md) utilisent la cible IPTC de la personne. Le modèle reçoit sous son alias les éventuels rectangles orientés `manualRegions` avec `kind=manual-person`. Les rectangles anonymes ne créent aucun sujet. Les règles de divulgation restent celles de la campagne. Seules les occurrences réelles alimentent les heuristiques faciales. La projection vérifie la présence confirmée du lien photo pour les zones publiées par le catalogue. Le contrôle visuel inclut les changements de zones.

L’écriture manuelle ne génère ni observation ni synthèse. Le registre Edits protège chaque champ corrigé, même effacé. Le recalcul forcé conserve ces protections tant que la politique du champ ne demande pas explicitement son remplacement. Après un changement de nom, synchroniser les identités avec les identifiants publics puis résoudre hors ligne. Les noms littéraux restent inchangés.

## Consolidation facultative

| Action | Analyse visuelle | Synthèse de série | Révision par photo |
|---|---|---|---|
| Analyser ou reprendre, réglages initiaux | Si nécessaire | Si nécessaire | Si nécessaire |
| Analyser, consolidation désactivée | Si nécessaire | Aucune | Aucune |
| Consolider uniquement | Aucune | Oui | Oui |
| Consolider uniquement avec synthèse collective décochée | Aucune | Aucune | Oui, contexte local |

Le bouton **Consolider uniquement** relance les étapes textuelles sur les observations initiales du dossier. Les images ne sont pas envoyées. La lecture locale des métadonnées et les contrôles d’intégrité restent actifs. L’application vérifie toute la sélection avant les demandes au modèle. Une photo sans observation exploitable, une projection obsolète ou des paramètres visuels incompatibles nécessitent une nouvelle analyse ou le rétablissement des paramètres initiaux. Une simple description externe ne constitue pas une observation. Une simulation seule ne publie aucun compagnon.

Les options CLI `--no-consolidation` et `--consolidate-only` sont exclusives. La seconde exclut également la réanalyse forcée et la détection. `--no-collective` permet toujours la révision locale. `--consolidation-model` et `--consolidation-think` fonctionnent aussi en campagne complète. Le niveau accepte les mêmes valeurs que `--think`. Le modèle textuel peut être dépourvu de vision. Le serveur, les limites de génération et la politique de divulgation restent communs.

Le compagnon conserve l’observation initiale et marque une série en attente par InitialOnly. Les synthèses et révisions tiennent compte du modèle textuel et du niveau demandé. Un changement de ces seuls réglages laisse réutilisables les observations visuelles. En cas d’interruption, relancer le même mode avec les mêmes paramètres et la même sélection pour reprendre son état.

En mode automatique, modifier le prompt de révision ne relance que les révisions. Modifier le prompt de synthèse recalcule le contexte collectif et seules les révisions affectées. Modifier le prompt visuel impose une nouvelle observation. Les anciennes observations enregistrées avec une empreinte globale de prompts personnalisés peuvent nécessiter une première réanalyse. **Consolider uniquement** continue de relancer explicitement les étapes textuelles sélectionnées, sauf en cas de reprise.

Si le modèle textuel ne propose pas le niveau hérité ou ne décrit pas ses capacités, les paramètres affichent un avertissement. La CLI signale un héritage non vérifié entre modèles. Choisissez un niveau proposé ou le réglage par défaut du modèle pour laisser le serveur décider. Aucun niveau n’est automatiquement remplacé.

### Vérification Windows

1. Dans le moteur de description, actualiser la liste Ollama. Choisir un modèle visuel, puis un autre modèle pour la consolidation. Vérifier les niveaux disponibles pour ce dernier. Désactiver la consolidation automatique, enregistrer et rouvrir les paramètres.
2. Sur un dossier d’essai, analyser et contrôler les réponses initiales dans les XMP. La conversation doit contenir seulement les appels avec image. Fermer puis relancer l’application.
3. Lancer **Analyse → Consolider uniquement**. Vérifier le modèle, le niveau et l’absence d’images dans les requêtes de synthèse et de révision. Vérifier que les corrections manuelles restent protégées.
4. Ajouter une photo jamais analysée et répéter la commande. Vérifier le refus avant toute inférence. Retirer cette photo, changer le niveau de consolidation et contrôler que les étapes textuelles seules sont recalculées en mode automatique.

## Depuis la recherche

L’inspection explicite appelle InspectSeriesAsync, la clé de configuration de CampaignIdentity et le contrôle de projection du catalogue. La comparaison de configuration porte sur l’observation visuelle. Elle ne valide pas les paramètres du réducteur ou de la révision. ReferenceCampaign reste responsable du réemploi des observations et des révisions pour le périmètre effectif. Un changement de sélection seul ne prouve aucune obsolescence. La commande de résolution suit le chemin hors ligne existant. Voir les [périmètres](recherche-photographique.md#sélection-et-traitements).
