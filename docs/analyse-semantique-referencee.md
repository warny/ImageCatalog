# Analyse sémantique référencée R6b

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

Le parcours classique produit un carré recadré. Le nouveau parcours applique AutoOrient à la première trame et ajuste le champ entier dans 512 × 512 sans marge. Pour les visages gérés, le cache contient déjà les rectangles orientés. Le lecteur vérifie leur projection MWG dans l’image stockée, la géométrie publiée, la taille et la date de la source. Il compare les dimensions orientées et l’orientation lors du décodage. La réduction conserve les coordonnées normalisées. Une occurrence utilise l’URI urn:imagecatalog:face suivie de la version UUID de l’inférence et de l’identifiant local. Une version absente empêche la localisation.

Exemple du seul contexte humain envoyé au modèle, en plus de l’image et de la consigne.

```json
{"schemaVersion":1,"image":{"width":512,"height":256,"coordinates":"normalized-top-left"},"persons":[{"id":"P1","faces":["F1"]}],"faces":[{"id":"F1","person":"P1","region":{"x":0.1,"y":0.2,"w":0.2,"h":0.3}}]}
```

Les alias suivent l’ordre ordinal des URI. Limites de 128 personnes, 256 occurrences, 32 768 caractères JSON et 128 pointeurs par fragment. La limite du prompt en caractères est une estimation, sans décompte des jetons visuels. La consigne saisie par l’utilisateur est transmise telle quelle. Éviter d’y saisir des noms. Le client demande du JSON et vérifie localement les champs PhotoText, puis le XML. Trois essais de contenu au maximum, en complément des tentatives réseau. Les mots-clés ne peuvent contenir ni # ni chevron ouvrant. Il n’existe pas de détecteur général des noms inventés en texte libre.

Le profil limité TEI P5 accepte du texte et des balises vides telles que `<ptr type="face" target="#F1"/>`. Le parseur séquentiel refuse les autres éléments, les attributs supplémentaires, les alias inconnus ou incompatibles, les DTD et les instructions de traitement. La forme durable est un seg dans http://www.tei-c.org/ns/1.0 avec cibles URI. Il ne s’agit pas d’un document TEI complet. Une référence syntaxiquement valide peut désigner la mauvaise personne. En cas de doute, la consigne demande une formulation impersonnelle. Aucun gain de qualité visuelle n’est établi.

## Série, reprise et fraîcheur

ReferenceRunner ordonne les chemins complets et ouvre la session exclusive. CatalogPipeline mutualise lectures bornées, travailleurs, annulation, réduction hiérarchique, révision, sauvegardes et finalisation. ReferenceCampaign, IReferenceModel et IReferenceStore isolent la projection, les prompts et la publication référencés. Un compagnon absent ou sans personnes donne deux listes vides. Une projection malformée bloque le travail dépendant. Corriger la cause et reprendre.

Les P1 et F1 de deux observations initiales sont locaux. Les URI persistantes permettent de réattribuer P1 à la même identité dans toute la sélection, indépendamment du nom. Une occurrence comme I3F1 reste propre à I3. Les réductions JSON séparent contexte, lieux, activités, objets, incertitudes et observations individuelles. Chaque triplet image, personne et visage facultatif doit provenir du lot courant ou de ses observations intermédiaires. Le contexte commun final écarte les observations individuelles. La révision reçoit ce contexte et la seule projection de l’image concernée. Le texte libre reste susceptible d’erreurs sémantiques.

Le checkpoint JSON atomique ajoute une extension facultative versionnée aux photos. Il conserve dimensions, dépendances, observation initiale, lots, synthèse et révision validés. Les anciens états classiques restent lisibles. Après finalisation, Analysis v2 conserve dans le XMP les fragments initiaux et révisés, la synthèse, les dimensions et les clés nécessaires au rejeu. La résolution des anciens modèles v1 reste possible. Les empreintes SHA-256 contrôlent la cohérence sans authentifier le producteur.

| Changement | Conséquence |
|---|---|
| Libellé seul | Résoudre localement les URI, sans réécriture grammaticale ni inférence |
| Source, orientation ou géométrie gérée, personne ou lien | Revoir la projection, recalculer les observations dépendantes et contrôler la série |
| Sélection ou découpage des lots | Réutiliser les observations compatibles, revoir synthèse et révisions |
| Modèle, URL, fenêtre, consigne ou profil d’aperçu | Nouvelle configuration. Forcer si un modèle a changé derrière le même tag |
| Titre ou description x-default modifié hors application | Conflit à examiner manuellement, y compris en mode forcé |

Le contrôle hors ligne distingue Current, Rename, Stale, Missing, ClassicOrExternal, Conflict, InvalidProjection et Error. Les filtres CollectiveStale et RevisionStale contrôlent notamment le périmètre et les discordances de série. Ils ne comparent pas une future consigne ou un modèle distant. Le timbre taille/date limite les lectures NAS. Une substitution à taille et date identiques peut passer inaperçue.

Le pipeline réobserve les dépendances avant publication et en fin de parcours. Un renommage compatible peut être résolu sur les données relues. Le writer partagé contrôle les octets avant remplacement atomique. Une course externe après le contrôle collectif peut laisser une série partiellement écrite. Reprendre après stabilisation des fichiers. La synchronisation d’une fusion, dissociation ou suppression qui modifie les liens retire les textes x-default gérés et le modèle devenu inapplicable. Vérifier la série puis relancer l’analyse.

Le mode classique refuse un compagnon portant Analysis. Le mode référencé refuse de s’approprier des textes x-default externes. Préserver une copie avant toute transition éditoriale manuelle. Les autres langues sont conservées. Les mots-clés sont ajoutés sans revendiquer ni retirer les termes existants. Un ancien terme généré peut subsister et un terme enlevé manuellement peut revenir lors d’un changement de liste générée.

## Audit du SHA 8d45a1f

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

## Mesures locales

Linux, .NET 10 Release, un processus par taille, JPEG blancs 800 × 400 sans identité, transport HTTP simulé, fichiers et checkpoints réels, sans SQLite. Un passage par taille. Durées en millisecondes arrondies. Les compteurs de phase peuvent se recouvrir, notamment les sauvegardes. Les colonnes de capture à HTTP concernent le premier passage.

| Photos | Total | Capture | Contextes | Synthèse | Publication | Sauvegardes | Nombre de sauvegardes | HTTP | Rejeu | Résolution |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 369 | 38 | 6 | 19 | 32 | 45 | 5 | 3 | 9 | 6 |
| 10 | 533 | 43 | 7 | 15 | 53 | 79 | 32 | 21 | 48 | 18 |
| 100 | 2587 | 33 | 14 | 25 | 488 | 720 | 305 | 204 | 478 | 249 |
| 500 | 12161 | 114 | 45 | 64 | 2523 | 4575 | 1513 | 1012 | 1117 | 780 |

Un compagnon créé par photo, aucun appel HTTP ni remplacement de compagnon au rejeu. Les lectures physiques des originaux et compagnons ne sont pas instrumentées séparément. Ces résultats ne prédisent ni le débit NAS ni le coût d’un modèle réel.

## Validations restantes

Sous Windows interactif, lancer `dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release` puis répéter en Debug. Vérifier manuellement les filtres, le changement de dossier, l’annulation, un compagnon verrouillé et le rattrapage après déconnexion du catalogue.

Ollama indisponible sur l’hôte Linux. Sur une machine équipée, relever le digest de qwen3.5:4b via /api/tags et vérifier la capacité vision via /api/show. Employer trois copies identiques d’une série annotée autorisée, avec homonymes, orientations, visages en bordure, actions ambiguës et scènes vides. Comparer les résultats initiaux classiques, les fragments initiaux de Series et les révisions finales référencées. Garder la même consigne et le même ordre. Enregistrer localement durées, octets échangés, tentatives et rejets JSON/XML par phase. Faire relever indépendamment les erreurs de personne, occurrence, action, nom inventé, hors-périmètre, scène vide et les abstentions. Comparer les corrections et erreurs introduites par synthèse et révision. Répéter sur des variantes expérimentales à 768 et 1 024 pixels avec des clés de profil distinctes. Aucun de ces essais visuels ni aucune comparaison de résolution n’a été réalisé ici.
