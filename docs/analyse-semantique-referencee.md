# Analyse référencée expérimentale par photographie

## Utilisation

Le traitement porte sur les compagnons existants. Travailler sur une copie pour les essais. L’option de synchronisation publie un identifiant stable qui permet de relier des photographies entre elles. Le registre de provenance est privé au sens du format, sans chiffrement. Les sauvegardes peuvent conserver des noms retirés par la suite.

```sh
ImageCatalog.Cli --sync-people-xmp --catalog photos.imc --all-catalog --public-person-ids --dry-run
ImageCatalog.Cli --analyze-references photo.jpg --model qwen3.5:4b --dry-run
ImageCatalog.Cli --resolve-people-references photo.jpg --dry-run
```

Retirer chaque fois `--dry-run` pour enregistrer. L’analyse simulée peut appeler Ollama. Choisir `--naming append` pour un compagnon tel que photo.jpg.xmp. La résolution fonctionne hors ligne. Les deux commandes acceptent une seule photographie, sans ouvrir de catalogue.

Dans Personnes, activer **Identifiants IPTC persistants** avant la synchronisation XMP. Les publications déjà enrichies continuent d’être entretenues lors des synchronisations suivantes. Le ruban **Analyse** propose **Analyser avec références** et **Actualiser les noms** pour le dossier courant. Le réglage de simulation s’applique aux deux commandes. Chaque photo dispose de sa propre table d’alias. Les photos sans données exploitables sont signalées. L’analyse classique et ses checkpoints restent disponibles séparément.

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

## Publication et reprise

Analysis v1 contient les fragments persistants, les mots-clés et trois SHA-256. Visual couvre le timbre de source, les dimensions et l’orientation de détection disponibles, les URI triées et les rectangles avec leurs liens. Configuration couvre modèle, instruction et profil. Published couvre les textes publics et le template. La résolution insère les noms comme texte brut sans inférer le genre ni réécrire les accords. Le writer partagé vérifie les octets observés avant inférence puis ses contrôles habituels avant remplacement. Les changements externes de titre ou description x-default et les provenances incompatibles bloquent la publication. La protection par empreinte ne constitue pas une signature. Un remplacement de même taille et date peut échapper au timbre.

Un renommage géré actualise les champs dans la transaction de fichier de synchronisation. Une modification de l’ensemble des personnes ou des liens, y compris fusion, réaffectation ou suppression, retire les deux traductions gérées et le template et demande une réanalyse. Aucun rapprochement par nom. Les autres langues et les mots-clés restent présents. Si une dépendance ne peut plus être vérifiée, une intervention peut être nécessaire. Une analyse obsolète est refusée en résolution seule. Le rejeu de la commande d’analyse exploite les compagnons publiés et peut recalculer une analyse obsolète. Aucun checkpoint intermédiaire du nouveau mode avant publication. Le pipeline collectif, la synthèse, la révision et les checkpoints JSON classiques ne traitent pas encore ces fragments. Éviter d’alterner les deux modes sur les mêmes photos.

## Reproduction

```sh
dotnet run --project ImageCatalog.Tests -- --reference-fixture nouveau-dossier
exiftool -struct -PersonInImageWDetails -RegionInfo nouveau-dossier/fixture.xmp
```

La commande crée une image synthétique sans personne réelle et utilise un transport simulé. Pour l’évaluation multimodale, utiliser un corpus autorisé annoté, vérifier les huit orientations, les bords, les homonymes, les scènes sans personne et les actions ambiguës. Compter séparément erreurs syntaxiques, mauvaises localisations et attributions visuelles incorrectes. Comparer les résolutions et le coût avant toute généralisation.

## Contrôles effectués sous Linux

ExifTool 13.25 a relu sur le compagnon synthétique les deux entrées Élodie, leurs deux URI distinctes, le lien PersonRef de la région et le titre « Élodie joue ». Sur cette exécution de développement, le compagnon occupait 4 994 octets. Cent résolutions consécutives du même fichier local ont pris 725,8 ms au total sans réécriture, avec un seul appel HTTP simulé pour l’analyse initiale. Ces chiffres ne mesurent ni un NAS ni un modèle réel. Le scénario de renommage dans ReferenceTests ne déclenche aucun appel supplémentaire. Les trois tentatives simulées visant un visage inexistant sont refusées avant publication.

Dans WPF, lorsqu’un catalogue actif couvre déjà le dossier, une écriture déclenche la synchronisation de la photo concernée. Les lectures conformes et simulations n’émettent aucune notification d’écriture. La publication sur disque précède la mise à jour SQLite. Une erreur de cette dernière peut donc nécessiter une réindexation. La CLI de résolution ne se connecte pas au catalogue.

Pour les séries, la généralisation des références en formulations impersonnelles limiterait la propagation entre photos mais perdrait la distinction entre plusieurs rôles. Des alias globaux imposeraient un contrôle supplémentaire du périmètre de chaque photo. Une synthèse structurée réservant les identités aux observations locales séparerait ces responsabilités. Ce choix et son intégration aux checkpoints restent à valider. Les essais sur Windows, les variantes annotées, les mesures à 768 et 1 024 pixels et l’évaluation multimodale ne sont pas couverts par ce contrôle.
