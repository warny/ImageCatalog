# Modèle du catalogue SQLite

Les migrations [001](../ImageCatalog.Index/Migrations/001.sql) à
[004](../ImageCatalog.Index/Migrations/004.sql) restent les définitions
historiques. La [migration 005](../ImageCatalog.Index/Migrations/005.sql)
définit les tables à clés UUID. Les migrations [006](../ImageCatalog.Index/Migrations/006.sql)
et [007](../ImageCatalog.Index/Migrations/007.sql) portent le schéma à la
version 7. La [migration 008](../ImageCatalog.Index/Migrations/008.sql) ajoute
le registre technique et les états de traitement au schéma v8. Les identifiants UUID occupent 16 octets en ordre
réseau RFC 9562. Les chemins
relatifs suivent la casse native de l’OS. Les ticks de l’original et du XMP sont
stockés indépendamment. Les dates de prise de vue EXIF n’acquièrent pas de fuseau.

L’extension officielle est `.imc`, avec un contenu SQLite. Les fichiers
`.sqlite`, `.sqlite3` et `.db` restent compatibles sous leur nom existant.
L’extension est reconnue sans distinction de casse. L’ouverture vérifie
l’identifiant d’application, la version et les structures SQLite.
SQLite gère les fichiers auxiliaires `.imc-wal` et `.imc-shm` selon ses
conventions habituelles.
```mermaid
erDiagram
    CatalogInfo {
        UUID_BLOB CatalogId PK
        integer Singleton UK
        integer SchemaVersion
        integer CatalogPrefix
    }
    StorageRoot {
        UUID_BLOB StorageRootId PK
        text RootPath
        text PathKey UK
    }
    Photograph {
        integer PhotographRowId PK
        UUID_BLOB PhotographId UK
        UUID_BLOB StorageRootId FK
        UUID_BLOB CurrentDetectionId FK
        text RelativePath
        integer Availability
        integer Revision
        integer TechnicalState
        integer CurrentDetectionDependsOnXmp
        blob CurrentDetectionXmpHash
        integer ContentVersion
        integer ContentVerificationPending
    }
    ReplacedDetection {
        UUID_BLOB PhotographId PK,FK
        blob VersionKey PK
    }
    Detection {
        UUID_BLOB DetectionId PK
        UUID_BLOB PhotographId FK
        blob VersionKey
        UUID_BLOB InferenceVersion
        text DetectorIdentity
    }
    FaceOccurrence {
        UUID_BLOB FaceOccurrenceId PK
        UUID_BLOB DetectionId FK
        UUID_BLOB PhotographId FK
        text XmpOccurrenceId
    }
    FacePortrait {
        UUID_BLOB FaceOccurrenceId PK,FK
        blob Image
        text ExtractorVersion
    }
    RecognitionProvider {
        UUID_BLOB RecognitionProviderId PK
        text Provider
        text ImplementationVersion
        text Model
        text ModelSha256
        integer ModelBytes
        integer ContractVersion
        text TechnicalIdentity UK
    }
    RecognitionProcessing {
        UUID_BLOB RecognitionProviderId PK,FK
        UUID_BLOB FaceOccurrenceId PK,FK
        UUID_BLOB RecognitionProcessingVersionId
        integer PhotographRevision
        integer State
        integer Diagnostic
        integer UpdatedUtc
    }
    Person {
        UUID_BLOB PersonId PK
        UUID_BLOB RepresentativeFaceOccurrenceId FK
    }
    PersonName {
        UUID_BLOB PersonNameId PK
        UUID_BLOB PersonId FK
        text DisplayName
        integer IsPrimary
    }
    PersonAssociation {
        UUID_BLOB PersonAssociationId PK
        UUID_BLOB PersonId FK
        UUID_BLOB PhotographId FK
        UUID_BLOB FaceOccurrenceId FK
        integer ConfirmedContentVersion
    }
    PersonMerge {
        UUID_BLOB SourcePersonId PK,FK
        UUID_BLOB TargetPersonId FK
    }
    PersonOperation {
        UUID_BLOB OperationId PK
        UUID_BLOB SourcePersonId FK
        UUID_BLOB TargetPersonId FK
        text BeforeJson
        blob AfterHash
    }
    Keyword {
        UUID_BLOB KeywordId PK
        text NormalizedName UK
    }
    PhotographKeyword {
        UUID_BLOB PhotographId PK,FK
        UUID_BLOB KeywordId PK,FK
        text OriginalName
    }
    PhotographSearch {
        integer rowid PK
        text Title
        text Description
        text Keywords
        text Persons
    }
    Person ||--o| PersonMerge : "absorbée"
    Person ||--o{ PersonMerge : "destination"
    Person ||--o{ PersonOperation : "source"
    Person ||--o{ PersonOperation : "destination"
    StorageRoot ||--o{ Photograph : contient
    Photograph ||--o{ Detection : versionne
    Detection o|--o| Photograph : "résultat courant"
    Detection ||--o{ FaceOccurrence : contient
    FaceOccurrence ||--o| FacePortrait : représente
    RecognitionProvider ||--o{ RecognitionProcessing : versionne
    FaceOccurrence ||--o{ RecognitionProcessing : reçoit
    FaceOccurrence o|--o| Person : "portrait représentatif"
    Person ||--o{ PersonName : nomme
    Person ||--o{ PersonAssociation : confirme
    Photograph ||--o{ PersonAssociation : reçoit
    FaceOccurrence o|--o| PersonAssociation : précise
    Photograph ||--o{ PhotographKeyword : ordonne
    Keyword ||--o{ PhotographKeyword : référence
    Photograph ||--|| PhotographSearch : dérive
```

`PhotographRowId` est une clé primaire entière auto-incrémentée. Elle fournit
directement le `rowid` attendu par FTS5. `PhotographId` reste la clé permanente
unique utilisée par les relations métier et exportable lors d’un déplacement.
Les références composites imposent la cohérence de la photo avec sa détection
courante et avec les occurrences des associations. Les index uniques partiels
limitent le nom principal, l’association à une occurrence unique et l’association
sans occurrence d’une même personne à une photo. Les associations historiques
protègent leurs occurrences contre la suppression. Les dépendances techniques,
comme les portraits d’une occurrence supprimable, utilisent `CASCADE`.

FTS5 reste dérivé. Les mises à jour éditoriales et relationnelles rafraîchissent
les lignes concernées dans la transaction qui écrit les données métier. La
reconstruction recrée les lignes FTS5 depuis les relations et les graphies
originales, indépendamment des originaux et des portraits.


La révision locale protège la publication des observations préparées hors
transaction. Le statut technique distingue le défaut de lecture d’une valeur
EXIF effectivement absente. La dépendance XMP décrit le résultat courant,
indépendamment de la provenance d’origine stockée dans `Detection`.
La migration déduit l’état initial de dépendance de la provenance de la
détection courante et laisse les anciennes lignes techniques à revalider.

La migration 003 enregistre les clés des détections déjà historiques dans
`ReplacedDetection`. Ces clés restent présentes après le nettoyage des détections
et empêchent leur réactivation automatique depuis un ancien XMP. Un import
explicite peut sélectionner une version historique. Une détection dépendante
héritée de v2 acquiert son empreinte liée au XMP lors de sa prochaine validation.

Le SHA-256 du compagnon indexé sert aussi à valider le cache SQL courant pour
cette version du fichier. Métadonnées et géométrie sont dérivées des mêmes
octets bornés. Une vérification des attributs précède la publication SQLite.
Un rafraîchissement explicite permet de contrôler un remplacement externe qui
aurait conservé à la fois la longueur et la date du fichier.

Le contexte nominatif lit dans une même transaction l’identité, la révision
et les associations confirmées. La vérification de l’original a lieu après la
lecture SQL. Les clés des noms restent fondées sur leur contenu sémantique.
Depuis l’unification R6b, la CLI et WPF utilisent la projection IPTC/MWG
pour les prompts. Le contrôle de concordance avec le catalogue signale les
confirmations non synchronisées. Aucune liste de noms issue de cette
requête historique n’est ajoutée séparément au prompt.


La migration 004 ajoute une version du contenu et un indicateur de vérification
en attente à la photographie. `ConfirmedContentVersion` est renseigné par
confirmation explicite pour une association sans occurrence. Les anciennes
associations restent consultables avec cette valeur à NULL, car le catalogue
ne possède pas de preuve du contenu auquel elles s’appliquaient. Les
associations à des occurrences continuent de suivre la détection courante.

La vue `ApplicablePersonAssociation` fournit la règle commune du contexte
Ollama, du champ `Persons` de FTS5 et des filtres par personne. La migration
recalcule ce champ à partir des associations applicables. Les requêtes de
consultation peuvent lire les associations historiques et leur statut.

Les déplacements comparent le SHA-256 lorsque la continuité doit être prouvée.
Une destination en attente avec une empreinte de référence conserve la version
mais suspend son applicabilité jusqu’à une réindexation vérifiée. La migration
conserve aussi les vérifications de destination déjà en attente en v3. Le chemin
rapide garde l’empreinte taille/date et peut manquer un remplacement préservant
ces deux attributs. Les vérifications des fichiers et la publication SQLite
restent distinctes.

L’ouverture valide les structures requises par la version déclarée et compare
`CatalogInfo.SchemaVersion` à `user_version`. La transaction de migration
revérifie la structure avant et après transformation et contrôle son intégrité
avant validation. Une base invalide reste sur disque pour diagnostic.


## Types, migration et index du schéma v5

SQLite attribue l’affinité BLOB au type déclaré `UUID_BLOB` en raison du
nom. Les outils SQLite standards peuvent lire et écrire ce type. La
différence avec `BLOB` est documentaire dans la déclaration et explicite
dans les contraintes. Les UUID exigent la classe stockée `blob` et
16 octets, avec NULL pour les références facultatives. Les types personnalisés
ne sont pas admis dans les tables STRICT. Toutes les tables relationnelles
du catalogue v5 portent des UUID et compensent la suppression de STRICT par
des `CHECK(typeof(...))` sur les classes stockées. Les contrôles suivent
les conversions d’affinité SQLite. Un texte numérique convertible peut
donc être stocké en entier. La table virtuelle FTS5 garde son organisation.
La longueur des empreintes et les bornes, valeurs autorisées et références
composites reprennent les contraintes métier.

Les nouveaux identifiants internes sont générés en UUIDv7. Les valeurs
historiques ou fournies par un autre catalogue sont acceptées et gardent
leurs octets, quelle que soit leur version. La migration 005 reproduit les
UUIDv7 des anciennes clés entières de racine, détection et mot-clé à
partir du catalogue d’origine et de la clé ancienne. Le timestamp des
identifiants migrés reflète la création du catalogue. Les UUIDv7 ne
garantissent aucun ordre strict dans une même milliseconde. Les vues
historiques des détections emploient `CreatedUtc`, avec l’UUID comme
départage stable. Les paramètres et les jointures restent binaires.

La migration reconstruit les relations en une seule transaction. Le contrôle
des clés étrangères précède la reconstruction et est rejoué avant le commit.
Les données, déclencheurs et vues du catalogue sont rétablis avec les
mêmes règles d’applicabilité. FTS5 garde ses lignes et la correspondance
avec `PhotographRowId`, y compris la borne haute du compteur AUTOINCREMENT.
Le validateur compare le DDL des structures attendues à celui de chaque
version et contrôle leur disposition avec `table_list`. Les contraintes,
index explicites et références sont inclus dans la comparaison. Les fichiers
en échec restent disponibles dans leur version initiale.

Les index existants couvrent notamment les clés uniques de version par photo,
la détection et l’ordre des occurrences, les mots-clés et les associations.
Les nouveaux index ciblent trois vérifications qui parcourraient autrement la
table enfant. `IX_Photograph_CurrentDetection` sert au nettoyage des versions,
`IX_Person_Representative` à la protection des portraits représentatifs et
`IX_FaceOccurrence_Photograph` à la consultation des occurrences d’une photo.
Les premiers restent partiels pour exclure les références NULL.

Les plans vérifiés cherchent les photos par leur index unique, les détections
par clé primaire, les occurrences ordonnées par l’index composite de détection
et les associations de photo par leur index relationnel. FTS5 utilise son
index virtuel. Aucun appel de production n’utilise `last_insert_rowid()`
pour les tables converties. La pagination et les relations FTS5 restent sur
la table classique `Photograph`. La table classique `FacePortrait` conserve
la possibilité d’accès incrémental aux BLOB. Les consultations ordinaires
ne chargent pas ces BLOB.

## Mesures de structure

Reproduction avec [benchmark-catalog-layout.py](../tools/benchmark-catalog-layout.py).
Trois passages locaux Linux, SQLite Python 3.53.1, pages de 4 096 octets,
WAL, `synchronous=FULL`, cache SQLite de 8 Mio et transactions identiques.
Les variantes utilisent les mêmes UUID, les mêmes données et les mêmes
index fonctionnels. Jusqu’à 500 photos portent une détection courante,
une détection historique, trois occurrences avec portraits et trois
personnes avec chacune deux noms. La première série commence après
réouverture de la connexion. Les séries suivantes peuvent bénéficier de
pages déjà consultées et le cache du système reste actif.
Les temps ci-dessous sont des médianes en millisecondes.

| Disposition | 100 photos, Kio | 500, Kio | 5 000, Kio | 50 000, Kio | Insertion, 5 000 | Import des détections, 5 000 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| A · BLOB STRICT classique | 620 | 2 252 | 3 972 | 21 720 | 48,52 | 65,19 |
| B · UUID_BLOB classique | 632 | 2 264 | 3 984 | 21 732 | 56,30 | 69,37 |
| C · UUID_BLOB, toutes les candidates | 588 | 2 276 | 3 952 | 21 180 | 53,64 | 70,37 |
| D · UUID_BLOB, disposition retenue | 592 | 2 164 | 3 840 | 21 068 | 54,15 | 71,09 |

| Disposition à 5 000 photos | Pages / libres | Tables / index, Kio | Mise à jour | Clé primaire, froid / chaud | Clé étrangère | Jointure | FTS5 | Personnes | Occurrences | Nettoyage | Lecture des empreintes | Copie de structure |
| --- | --- | --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| A | 993 / 0 | 1 972 / 2 000 | 2,54 | 0,66 / 0,59 | 0,66 | 0,78 | 3,05 | 1,29 | 1,04 | 4,25 | 2,83 | 49,94 |
| B | 996 / 0 | 1 984 / 2 000 | 2,62 | 0,66 / 0,60 | 0,63 | 0,76 | 3,13 | 1,29 | 1,05 | 4,86 | 2,87 | 51,30 |
| C | 988 / 0 | 2 048 / 1 904 | 2,48 | 0,66 / 0,60 | 0,72 | 0,72 | 3,05 | 1,38 | 1,22 | 5,25 | 3,63 | 55,58 |
| D | 960 / 0 | 2 012 / 1 828 | 2,38 | 0,66 / 0,60 | 0,64 | 0,82 | 3,23 | 1,28 | 1,03 | 4,95 | 3,13 | 47,93 |

Les lectures portent sur 200 répétitions par opération. Les octets de
tables et d’index proviennent de `dbstat`. Le pic résident cumulé du
processus de mesure est d’environ 47 Mio à 5 000 photos. Ce compteur
n’isole pas la mémoire d’une variante. Les copies de structure incluent la
création des tables, le chargement, l’indexation et le contrôle de clés.
Une mesure distincte avec le CLI natif, incluant le démarrage du processus,
donne environ 282, 372, 421 et 1 237 ms pour migrer respectivement 100,
500, 5 000 et 50 000 photos depuis v4. SQLite peut réutiliser les pages
libérées par la migration. Celle-ci ne compacte pas le fichier.

La configuration D utilise `WITHOUT ROWID` pour `Detection`, `Person`,
`PhotographKeyword` et `ReplacedDetection`. À 5 000 photos, les tables
`Person` et `ReplacedDetection` économisent environ 44 et 32 Kio en
incluant leur ancienne clé primaire, et `Detection` gagne environ 12 Kio.
La table de jonction des mots-clés réduit le total malgré un index
secondaire plus large. Les occurrences, noms et associations restent
classiques. Dans C, l’index de recherche des associations par photo
augmente de 44 à 68 Kio, la lecture des occurrences ralentit et le
nettoyage augmente de 4,86 à 5,25 ms au volume de 5 000 photos. Le gain
de quelques pages sur les racines et les mots-clés isolés ne justifie
pas leur conversion. `Photograph`, `FacePortrait` et `CatalogInfo`
restent classiques.

Ces mesures isolent la structure SQLite et concernent le stockage local.
Voir aussi [types et affinité](https://www.sqlite.org/datatype3.html),
[tables STRICT](https://www.sqlite.org/stricttables.html),
[WITHOUT ROWID](https://www.sqlite.org/withoutrowid.html),
[format SQLite](https://www.sqlite.org/fileformat2.html) et
[dbstat](https://www.sqlite.org/dbstat.html).


## Consultation passive des régions

Le catalogue déjà validé résout le chemin complet selon l’ordre des racines
existantes. La fiche de la photo, la détection courante et ses occurrences sont
lues dans la même transaction SQLite en lecture seule. La disponibilité,
l’empreinte de l’original et l’identité du détecteur bornent la recherche.
La consultation lit uniquement la géométrie et les éléments de provenance.
Une détection vide valide interrompt la recherche.

Une détection liée au XMP exige un compagnon unique, son empreinte taille/date
et le SHA-256 qui lie les octets à la version courante. Si le catalogue ne
fournit aucun résultat, le lecteur XMP applique les règles habituelles et
écarte les versions marquées dans `ReplacedDetection`. Quand le catalogue est
inaccessible, un XMP indépendant valide reste affichable. La connexion à un
autre catalogue et les notifications ciblées invalident les résultats
affichés sans sonder toute la base. Le contrôle de l’original par taille/date
peut manquer une modification hors surveillance qui conserve ces attributs.


## Préfixe et sauvegarde en v6

Le préfixe couvre les bits 66 à 89 des UUIDv7 générés par une instance du
catalogue. Pour une base historique, ses 24 bits sont les trois premiers
octets du SHA-256 du domaine ASCII `ImageCatalog/catalog-prefix/v1` suivi
d’un octet nul et de `CatalogId` en ordre réseau. Cette dérivation conserve
les mêmes préfixes lors de migrations indépendantes d’une même base.
Les UUID existants conservent leurs octets, même sans ce préfixe.

La migration sauvegarde la version source avec l’API native SQLite alors
qu’une transaction d’écriture bloque les modifications concurrentes.
Le fichier voisin `*.avant-v*-*.sqlite` garde son ancien schéma. L’échec
de la sauvegarde empêche la migration, et une erreur SQL entraîne son
rollback.


## Redirections et journal des personnes

La migration 007 conserve les identités absorbées dans `Person`. La relation
`PersonMerge` les redirige vers leur destination active. Une fusion ultérieure
aplatit les références vers la destination nouvellement absorbée.
`PersonOperation` retient l’état antérieur des identités, noms, associations
et redirections, ainsi que l’empreinte de l’état résultant. Cette empreinte
inclut l’applicabilité des confirmations. Une annulation exacte est autorisée
tant que cet état correspond. L’historique conserve les valeurs des notes
et dates avant tout choix et les confirmations redondantes.

### Revue des visages et modifications depuis WPF

La file d’identification et son compteur portent sur les occurrences de la
détection courante dont la continuité est établie, sans association et sans
statut ignoré. Une consultation générale peut afficher explicitement les
occurrences en attente de vérification. La file d’identification parcourt les
photographies dans l’ordre des lignes et utilise l’index de détection existant.
Les associations sont recherchées par l’index unique de l’occurrence.

Les modifications WPF transmettent la référence observée de la sélection.
Elle porte selon l’action sur l’état de l’occurrence, le nom sélectionné, le
portrait explicite ou la version du contenu affichée. Les méthodes historiques
utilisables sans observation contrôlent leurs préconditions dans la transaction
sur l’état alors disponible. Après annulation d’une fusion, les observateurs
reçoivent les identités rétablies, les redirections sources et les photos et
occurrences liées. La notification intervient après le commit.

Le benchmark `--people-workspace-benchmark --large-only` crée un catalogue
local de 50 000 photographies, 150 000 occurrences et 5 000 personnes. Le
peuplement de ce scénario est relationnel et ne nécessite ni originaux ni
XMP. Le test mesure ensuite les consultations et transactions publiques du
catalogue et affiche le plan de la file de revue représentative.

### Instantanés de l’espace Personnes

Chaque page combine le répertoire et la seule projection active dans une
transaction de lecture courte. Les associations de la fiche photo joignent
le nom principal dans cette même transaction. Les compteurs globaux disposent
d’une consultation indépendante et les données de portrait ne font pas partie
de cet instantané. Le benchmark Personnes mesure séparément les pages groupées
et le calcul des compteurs.

### Registre technique et états de traitement

La clé métier du registre est l’identité technique R1, calculée depuis les
jetons bornés du fournisseur, de l’implémentation et du modèle, l’empreinte
hexadécimale minuscule et la version de contrat. La taille exacte est conservée
séparément et doit correspondre lors d’une réinscription. Les deux tables
utilisent `WITHOUT ROWID`. La clé composite fournisseur/occurrence permet
la lecture et la purge par fournisseur. L’index inverse sur l’occurrence
accélère la suppression de ses dépendances techniques.

La révision de photographie est volontairement conservatrice. Un changement
de révision peut invalider un état même si les pixels n’ont pas changé.
La lecture d’état, l’écriture et la purge vérifient le fournisseur dans la
même transaction. Un UUID inconnu lève `KeyNotFoundException`. La recherche
d’un descripteur par identité technique retourne simplement `null`.

L’écriture vérifie l’observation avant l’idempotence. `Unchanged` signifie
qu’un état équivalent est déjà présent pour cette observation, même si le
jeton fourni est ancien. Une mutation exige le jeton courant. Le jeton nul
désigne l’absence d’une ligne actuelle, sans suivi des absences successives.
Les requêtes ne possèdent pas d’identifiant persistant. Les états obsolètes
restent consultables lorsqu’une observation courante désigne la même occurrence.
Un traitement historique ne protège pas de lui-même une occurrence contre
le nettoyage métier. Une suppression technique n’a aucun chemin de cascade
vers une entité métier.

La dépendance Index → FaceRecognition réutilise le descripteur validé. SFace
et ONNX demeurent extérieurs à cette persistance. Une table de résultats
spécialisés est reportée jusqu’à la définition du format et de ses garanties.

#### Mesures R2b sous Linux x64

Mesures locales sur des catalogues synthétiques avec une occurrence courante
par photographie, sans ouvrir d’image. Chaque scénario inscrit un fournisseur,
écrit 100 états distincts, les lit et rejoue les 100 écritures. Temps en ms.

| Photos | Création v8 | Sauvegarde SQLite brute | Ouverture avec migration et sauvegarde validée | Inscription | 100 écritures | 100 lectures | 100 rejeux |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 | 242 | 17 | 70 | 10 | 823 | 153 | 223 |
| 500 | 17 | 5 | 40 | 5 | 1 195 | 204 | 293 |
| 5 000 | 19 | 71 | 341 | 13 | 957 | 195 | 250 |
| 50 000 | 15 | 57 | 2 120 | 6 | 651 | 220 | 450 |

La sauvegarde brute a été mesurée séparément. La migration complète inclut
sa propre sauvegarde préalable ainsi que les validations. Après checkpoint,
le schéma ajoute 16 Kio et la charge échantillonnée ajoute 8 Kio dans chaque
scénario. On compte 101 commits pour l’inscription et les écritures, puis zéro
commit supplémentaire pour les rejeux, qui gardent chacun une transaction
de vérification. La première mesure inclut le démarrage du processus de test
et la machine partageait sa charge avec des publications. Ces chiffres
ne décrivent aucun traitement de reconnaissance.

Les écritures et les rejeux utilisent une connexion et une transaction par
appel. Une future intégration incrémentale R3 pourra regrouper les écritures,
avec vérification individuelle de l’observation et de la version et contrôle
de l’annulation avant commit. La stabilisation F6 conserve l’API unitaire
en attendant un appelant qui justifie ce regroupement.

### Préparation de R3b

**G1 — Invalidation.** La révision relationnelle `Photograph.Revision`
protège l’observation concurrente. Elle peut évoluer pour un nouveau titre,
une description, des mots-clés, des informations de disponibilité ou
l’enregistrement d’une empreinte, sans changement de pixels. La
`ContentVersion` suit la continuité de l’original, y compris les déplacements
vérifiés, sous réserve de la fiabilité des stamps et de la vérification en
attente. Une modification du XMP qui remplace la détection courante peut
invalider la géométrie sans changer les pixels. Pour R3b, distinguer la
fraîcheur d’un résultat (version de contenu, détection et occurrence
courantes, identité du fournisseur) de la publication d’un travail en cours.
Maintenir à la publication la révision observée, la vérification de
continuité et le jeton d’état, même si une sélection plus précise permet
ultérieurement de réutiliser un résultat après une modification éditoriale.

**G2 — Purge concurrente.** Un travail ayant observé un jeton supprimé échoue
au contrôle actuel si son écriture change l’état. Le cas d’un travail qui a
observé l’absence est ambigu, car l’absence demeure représentée par un jeton
nul après la purge. Si « purger » doit empêcher toute publication issue de
travaux démarrés avant la purge, une génération de traitement durable par
fournisseur, observée à la sélection et comparée à la publication dans la
transaction, couvrirait aussi plusieurs processus et le cas absent. Une
exclusion autour de toute l’opération ne suffit que si tous les producteurs
et toutes les purges partagent le même verrou. Éviter les tombstones par
occurrence tant que la génération couvre le besoin. La sémantique actuelle
de R2b reste en vigueur.

**G3 — Accès groupés.** Sélectionner par photographie ou par page bornée
avec un ordre stable et un curseur, en joignant `Photograph`, la détection
courante, ses occurrences et l’état du fournisseur en jointure externe.
Renvoyer observation, statut, diagnostic et jeton. Exclure les continuités
en attente et distinguer l’absence de l’état obsolète. Matérialiser puis
fermer la transaction avant toute lecture NAS ou opération native. Une
publication par lot borné peut mutualiser la connexion et la transaction
tout en contrôlant chaque observation et chaque jeton, en renvoyant le
résultat individuel des conflits et en annulant le lot sur erreur SQLite
ou annulation avant commit. Préserver l’idempotence et mesurer les plans
d’exécution avant d’introduire un index. R3a conserve le schéma v8.

## Reconnaissance incrémentale R3b

### Audit et schéma v9

Le v8 stockait uniquement des états techniques, des jetons et des diagnostics.
La sauvegarde automatique précède la [migration additive 009](../ImageCatalog.Index/Migrations/009.sql).
Seules les lignes dont la révision v8 est encore courante, rattachées à la
détection applicable et sans continuité en attente, reçoivent une version de
contenu et une orientation validées. Les autres gardent leurs états et leurs
jetons avec des dépendances NULL. La migration ne lit aucun original.
Les catalogues v8 ne contiennent aucun vecteur à migrer.

La représentation v9 est un BLOB de float32 en ordre little-endian, lié au
fournisseur et à l’occurrence. Le premier contrat calculant des vecteurs
SFace est identifié par l’implémentation 2. Un ancien état Completed sans
représentation reste consultable et doit être calculé pour la reconnaissance.

L’API unitaire capture les générations des fournisseurs dans la même
observation, puis vérifie la génération avant toute écriture ou réponse
idempotente. L’API groupée capture uniquement celle du fournisseur demandé.
Les deux protègent la révision, le contenu, l’orientation et la détection.
Le jeton d’une occurrence protège les remplacements. La purge des détections
peut cascader vers les états techniques lorsqu’une occurrence est éligible.
Les protections métier existantes continuent de s’appliquer.

### Fraîcheur, purge et transactions

Une modification éditoriale change la révision et bloque une ancienne
publication. Les nouveaux lecteurs réutilisent les vecteurs compatibles
sans modifier leur jeton. L’orientation effective est une dépendance
technique. Un changement d’orientation observé pendant l’indexation retire
la détection courante afin de recalculer la géométrie. Un déplacement vérifié
préserve les résultats liés à une détection restée applicable. Une continuité
en attente suspend le traitement. Un fournisseur ou contrat différent crée
un espace de résultats indépendant.

`PruneRecognitionProcessing` est une maintenance bornée à 1 000 lignes
par appel et ne valide aucune écriture à vide.
`InvalidateRecognitionProcessing` supprime un lot et incrémente
atomiquement la génération du fournisseur, même à vide. Le compteur ne
peut revenir à zéro après un dépassement ou un rollback. Il empêche
aussi un ancien travail ayant observé un jeton nul de publier, y compris
depuis un autre processus. Les états non supprimés restent frais.
L’enregistrement d’un même descripteur conserve l’identité et le compteur.
Aucune opération publique ne supprime l’inscription du fournisseur.

Le moteur matérialise les observations et ferme la transaction avant tout
accès au fichier. Le décodage borné traite une photo à la fois et oriente une
seule fois les pixels. La préparation aligne cinq points sur la mire de
référence OpenCV et produit un tenseur RGB planaire. Les occurrences sans
points complets sont signalées comme non préparables. La publication
revérifie les préconditions communes dans une transaction. Un conflit de
jeton local écarte uniquement l’occurrence concernée. L’annulation observée
avant commit ou une erreur SQLite annule toutes les écritures de cette
photo. Un commit déjà validé reste durable.

Le moteur compare la taille et la date de modification de l’original au
stamp indexé avant l’ouverture et avant la publication. Cette vérification
détecte les modifications visibles, sous réserve de la précision et des
caches du système de fichiers. Un remplacement préservant exactement la
taille et la date, ou intervenant après le dernier contrôle, peut rester
invisible jusqu’à une observation ultérieure. Aucun hash redondant de
chaque fichier n’est ajouté. Un catalogue périmé doit être réindexé pour
que ses détections et dépendances reflètent les modifications externes.

### Préparer le regroupement et la validation humaine

L’identité métier et ses noms sont indépendants des résultats techniques.
Le catalogue sait déjà créer un UUID Person sans ligne PersonName. Une
personne pourra rester anonyme et disposer de plusieurs
représentations, sélectionnées selon leur utilité comme références. La
purge et le recalcul des vecteurs ne réaffectent aucune personne et
n’effacent ni nom ni correction humaine. Une nouvelle détection peut
rendre une association historique inapplicable à l’image courante, selon
les règles de continuité existantes.

Pour une reprise du regroupement, un futur consommateur peut comparer les
UUID de fournisseur, d’occurrence et de version publiés avec son propre
état durable, et revalider la fraîcheur sur la détection courante. Une
suppression ne laisse pas de jeton individuel. La génération explicite
signale une invalidation, tandis que la maintenance ordinaire et les
cascades exigent une réconciliation des identifiants pour détecter les
disparitions. Le choix du curseur, de l’index et de la stratégie de
réconciliation reste ouvert. Une API bornée de lecture des valeurs sera
nécessaire lorsque le rapprochement consommera ces données. Une représentation n’est comparable qu’à
l’intérieur d’un contrat technique compatible.

La future décision d’association devra porter sa propre provenance, son
score de fiabilité et son état de validation humaine. Le score de similarité
brut et la qualité du vecteur resteront distincts du score de décision.
Les décisions confirmées ou rejetées manuellement devront être durablement
protégées, indépendamment du modèle. La qualité d’une référence devra être
évaluée séparément, même lorsque son association a été confirmée.

Deux seuils seront nécessaires, l’un pour l’admission et l’autre pour la
vérification. Une seule association automatique fragile et non validée
devra suffire à signaler une personne. La moyenne peut masquer ce cas.
Les références fragiles ne doivent pas propager de nouvelles associations.
La réévaluation technique devra distinguer une proposition automatique à
recalculer d’une décision humaine à préserver. PersonAssociation exige
actuellement une date de confirmation. Le schéma ne porte
ni refus humain durable par paire ni provenance automatique avec fiabilité.
Ces champs et leur indexation seront à concevoir avec les mécanismes de
validation. R3b ne modifie pas les associations.

### Mesures SQLite R3b

Une exécution synthétique Release sur Linux, en millisecondes. La colonne
Lecture mesure le cumul des lectures par photo, et Publication le cumul
des transactions de publication. Le rejeu frais ne calcule aucun vecteur.
La reprise supprime d’abord un seul état et ne reconstruit que cet état.

| Catalogue | Photos lues | Visages par photo | Sélection | Lecture | Publication | Rejeu frais | Reprise | Commits initiaux |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 photo | 1 | 1 | 5,1 | 6,5 | 30,0 | 2,9 | 21,2 | 1 |
| 1 photo | 1 | 5 | 5,0 | 3,8 | 41,2 | 2,0 | 11,3 | 1 |
| 1 photo | 1 | 20 | 2,6 | 2,0 | 5,3 | 2,7 | 11,1 | 1 |
| 500 photos | 500 | 1 | 2,8 | 1 439,1 | 4 239,3 | 715,1 | 977,2 | 500 |
| 50 000 photos | 100 | 1 | 2,5 | 361,4 | 1 554,3 | 690,9 | 484,5 | 100 |

Ces mesures ponctuelles incluent le coût de la machine partagée et ne
permettent pas de comparer directement les latences avec la PR #20.
Le coût fixe d’une transaction reste sensible pour les photos à un visage.
Le delta de mémoire résidente observé était d’environ 46 Mo pour le scénario
500 photos et 6,4 Mo pour l’échantillon du grand catalogue. Ces deltas sont
globaux au processus. Le banc SQLite ne lit aucun original et n’exécute
aucune inférence. Les tests fonctionnels vérifient séparément les nombres
de lectures et d’inférences sur un raster synthétique.

```bash
dotnet run --project ImageCatalog.Tests -c Release -- --incremental-recognition-benchmark
```

### Contrat de publication stabilisé

La migration 009 enregistre la dimension de représentation dans le
descripteur du fournisseur. Les fournisseurs v8 importés sans dimension
restent compatibles avec les états historiques. Un fournisseur qui publie un
vecteur doit déclarer sa dimension et conserver cette déclaration pour une
identité technique donnée. SFace stocke 128 float32 bruts en ordre
little-endian. La publication impose la dimension exacte, des valeurs finies
et au moins une composante non nulle. Un futur calcul de similarité pourra
normaliser à la lecture. La migration 009 finale est destinée aux catalogues
v8 et aux nouvelles créations. Un catalogue d’essai créé avec le schéma v9
antérieur de cette PR doit repartir de sa sauvegarde v8 ou être recréé.

Après les contrôles communs de photo et de génération, les deux API
appliquent les mêmes règles. Un rejeu strict, y compris un vecteur identique
octet pour octet, retourne `Unchanged`. Si une représentation fraîche
existe déjà et que la demande diffère, `AlreadyFresh` conserve le vecteur,
le jeton et le diagnostic. Ce cas inclut l’enregistrement d’un échec ou d’un
état sans vecteur via l’API historique. En l’absence de représentation fraîche,
une écriture non idempotente nécessite le jeton courant. Le remplacement
volontaire d’une représentation fraîche passe par une invalidation explicite.

Le plafond d’importation et de publication est de 512 occurrences par
photographie. Si des données incohérentes produisent davantage de lignes
applicables, la lecture est bornée à 513 et la photographie est signalée
avant décodage. Le reste du catalogue continue.

La réutilisation se fonde sur un index à jour. Pour préserver le parcours
NAS, une photographie entièrement fraîche n’entraîne aucune interrogation
du fichier. Le rapport compte ces cas dans `UnverifiedFreshPhotos`. Les
photos traitées avec deux contrôles concordants du stamp entrent dans
`VerifiedOriginals`. `ReusedWithVerifiedStamp` compte les occurrences
réutilisées sur ces seules photos. Une réindexation est nécessaire après
modification externe. Pour une validation avec le modèle officiel, lancer le
parcours CLI sur un catalogue de test et vérifier les compteurs Calculated,
Persisted puis Reused au second passage. La comparaison numérique avec
OpenCV et les essais natifs Windows restent des validations distinctes.

L’ajout ou la modification de la dimension exige une nouvelle identité
technique. Faire évoluer la version de contrat ou d’implémentation lorsque
les représentations cessent d’être compatibles. La dimension reste un
attribut immuable du descripteur enregistré. Elle ne modifie pas le format
de la chaîne d’identité. Les inscriptions v8 sans dimension restent
consultables. SFace conserve l’identité d’implémentation 2 de R3b.

### Validation locale R3b sous Windows

Utiliser un dossier autorisé contenant des photos avec détections et cinq
points, incluant des images non carrées et des orientations EXIF différentes.
Les chemins du modèle et du corpus ci-dessous désignent des fichiers
locaux. Exécuter depuis la racine du dépôt. Choisir un dossier de travail
neuf hors dépôt. L’installation Python doit pouvoir accéder à un index de
paquets. Pour les tests WPF, utiliser un bureau Windows interactif et garder
la fenêtre de test au premier plan. La compilation WPF requiert l’accès au
SDK Windows local.

```powershell
$ErrorActionPreference = 'Stop'
function Invoke-R3bNative {
    $command, $arguments = $args
    & $command @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Échec de $command (code $LASTEXITCODE)."
    }
}

$model = 'D:\AIModels\sface\face_recognition_sface_2021dec.onnx'
$photos = 'D:\ValidationR3b\photos'
$work = Join-Path $env:TEMP ('ImageCatalog-R3b-' + [guid]::NewGuid())
New-Item -ItemType Directory -Path $work | Out-Null
$catalog = Join-Path $work 'r3b.imc'
$repeat = Join-Path $work 'r3b-repeat.imc'

$hash = Get-FileHash -Algorithm SHA256 $model
$hash
if ($hash.Hash -ne '0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79') {
    throw 'Empreinte SHA-256 du modèle SFace inattendue.'
}
Invoke-R3bNative dotnet run --project ImageCatalog.Cli -c Release '--' --catalog $catalog --create-catalog
Invoke-R3bNative dotnet run --project ImageCatalog.Cli -c Release '--' --catalog $catalog --directory $photos --index-only --detect-faces --recursive
Invoke-R3bNative dotnet run --project ImageCatalog.Cli -c Release '--' --catalog $catalog --backup-catalog $repeat
Invoke-R3bNative dotnet run --project ImageCatalog.Cli -c Release '--' --catalog $catalog --recognize-faces $model
Invoke-R3bNative dotnet run --project ImageCatalog.Cli -c Release '--' --catalog $catalog --recognize-faces $model
Invoke-R3bNative dotnet run --project ImageCatalog.Cli -c Release '--' --catalog $repeat --recognize-faces $model

Invoke-R3bNative py -3.12 -m venv (Join-Path $work 'venv')
$python = Join-Path $work 'venv\Scripts\python.exe'
Invoke-R3bNative $python -m pip install 'onnxruntime==1.23.2' 'opencv-python==4.12.0.88'
Invoke-R3bNative $python tools/verify-sface-opencv.py --model $model --catalog $catalog --repeat-catalog $repeat --limit 30

Invoke-R3bNative dotnet run --project ImageCatalog.Wpf.WindowsTests -c Debug
Invoke-R3bNative dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release
Invoke-R3bNative dotnet run --project ImageCatalog.Wpf -c Release
```

- **V1a.** Vérifier l’empreinte
  `0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79`.
  Attendre un fournisseur Ready, `Calculated = Persisted > 0` au premier
  passage et `Calculated = Persisted = 0` au second, avec réutilisation
  des représentations persistées. Les deux catalogues issus du même index
  doivent produire des vecteurs reproductibles. Le script contrôle par
  lecture SQLite 128 float32 finies et une norme non nulle.
- **V1b.** Le script transmet les cinq points dans l’ordre stocké
  (œil droit, œil gauche, nez, bouche droite, bouche gauche), dénormalise
  séparément chaque axe et utilise l’image orientée. OpenCV produit
  l’alignement de référence et le tenseur RGB planaire 112 × 112 sur
  `[0,255]`. Le rapport compare ONNX Runtime à OpenCV avec ce même
  alignement, puis le vecteur CLI persisté au résultat de référence. Une
  différence sur le même tenseur indique un écart de moteur ou de format
  d’entrée. Un écart supplémentaire sur le parcours complet invite à
  examiner décodage, orientation, transformation et interpolation. Pour
  le même tenseur, des écarts relatifs de l’ordre de 0,1 % ou une distance
  cosinus de l’ordre de 10⁻⁵ sont des repères de diagnostic, cohérents avec
  l’accumulation d’arrondis float32. Inspecter les écarts supérieurs, sans
  imposer l’égalité binaire. Pour le parcours complet, examiner la
  distribution et les cas atypiques avant de fixer une tolérance.
- **V1c.** Relancer le script avec `--labels` pointant sur un CSV local
  `relative_path,sort_order,label`, pour un catalogue de test à racine
  unique. Utiliser des labels anonymes et plusieurs vues de chaque personne.
  Le rapport donne les distributions des cosinus intra- et inter-labels,
  sans afficher les labels, chemins, photographies ou vecteurs. Examiner
  la séparation et les cas ambigus. Ce contrôle ne définit aucun seuil
  de reconnaissance et ne calibre aucune fiabilité d’association.
- **V2.** Attendre le code 0 des deux suites WPF natives. Dans WPF, ouvrir
  le catalogue du test avec embeddings et une copie de travail d’un
  catalogue v8 avec associations manuelles. Vérifier la migration v9 de
  la copie, les associations manuelles, la galerie et les régions faciales.
  Exécuter une détection sur une photo de test et vérifier l’affichage
  des régions. Travailler sur une copie distincte des données de production.

La validation ne requiert aucun téléversement de corpus ni de vecteur.
Le script est un outil local de mesure, sans écriture dans SQLite.

Pour exécuter l’intégration WPF en arrière-plan, ajouter `-- --background`
aux deux commandes `ImageCatalog.Wpf.WindowsTests`. Le mode couvre les
événements routés, les contrôles et les données de l’infobulle. La validation
des entrées système de V2 s’exécute avec les commandes d’origine au premier
plan.

#### Résultats Windows du 10 décembre 2026

Le propriétaire a exécuté le protocole au commit
`6315c7589722d00b58d486a73769147e35e121f2`. Le SHA-256 du modèle officiel
est conforme. Le catalogue SQLite v9 a été créé et quatre photos ont livré
douze visages. Le premier passage a calculé et persisté douze embeddings
sans erreur. Le rejeu a réutilisé les douze embeddings sans calcul, sans
publication et sans contrôle des originaux. Le calcul indépendant sur la
sauvegarde a calculé et persisté douze embeddings.

| Comparaison OpenCV 4.12.0 / ONNX Runtime 1.23.2 | Mesure |
|---|---:|
| Même tenseur, distance cosinus maximale | 7,143174940438257 × 10⁻¹³ |
| Même tenseur, erreur relative L2 maximale | 1,2201926269014393 × 10⁻⁶ |
| Parcours complet, distance cosinus maximale | 0,00031560452377821235 |
| Parcours complet, distance cosinus médiane | 0,00009704716805386537 |
| Parcours complet, erreur relative L2 maximale | 0,025429526622414305 |
| Parcours complet, écart absolu maximal | 0,05671226978302002 |

L’erreur relative L2 et l’écart absolu sont nuls pour les répétitions ONNX
Runtime et pour les calculs ImageCatalog sur les deux catalogues. V1a et V1b
sont validées sur ce corpus. Les mesures caractérisent la concordance
numérique entre implémentations sur les mêmes visages. Un taux de réussite
de reconnaissance nécessiterait un corpus annoté et un protocole distinct.
V1c est reportée à R4a.

Le script utilise le niveau ONNX Runtime Error pour sa session CPU. Ajouter
`--warnings` pour activer le niveau Warning. Les erreurs restent visibles.

## Recherche exacte R4a

### Lecture et durée de vie

Le schéma v9 fournit déjà la clé primaire
`RecognitionProcessing(RecognitionProviderId, FaceOccurrenceId)`. Une
requête paramétrée joint ce fournisseur, les occurrences et les photos,
sans requête individuelle. Le prédicat commun de validité vérifie la
détection courante, l’absence d’ignorance, la disponibilité et la
continuité. La lecture exige un état Completed, un BLOB et des versions
de contenu et d’orientation concordantes. La révision de publication et
la génération de purge restent indépendantes de la fraîcheur.

L’identité, la génération et les lignes sont lues dans une transaction
SQLite en lecture. Le type et la taille sont contrôlés dans SQL avant de
transférer les octets. Les BLOB copiés sont décodés explicitement en
float32 little-endian après fermeture de la connexion. Les dimensions
incorrectes, valeurs non finies et normes nulles sont comptées dans
`InvalidRepresentations`. Les lignes absentes et obsolètes sont écartées
sans figurer dans ce compteur. Les projections ordinaires ne lisent
toujours pas les vecteurs.

L’instantané est lié à un catalogue, une inscription, une identité
technique et une génération. Chaque occurrence conserve photo, détection,
version du contenu, orientation et jeton de traitement. Les recherches
successives réutilisent l’instantané sans accès SQLite ou NAS.

Un `SimilarityCandidate` isolé ne suffit pas pour publier une
association. R4b devra conserver les dépendances de la cible et de
chaque candidat utilisé, le catalogue, le fournisseur, la génération
et les jetons de traitement associés à la décision. La publication
devra revérifier ces éléments dans sa transaction, y compris les
suppressions ordinaires, la génération d’invalidation, le contenu et
les modifications des associations humaines.

### Scoring et commande locale

Le moteur conserve les vecteurs bruts en float32 et précalcule leurs normes
en double. Les produits sont convertis en double avant multiplication.
Le cosinus est borné à [-1, 1]. Des contrats techniques distincts sont
incomparables, même à dimension égale. La recherche exhaustive utilise une
file de priorité de K candidats. L’ordre est décroissant par score, puis
croissant par UUID .NET. La cible elle-même est exclue. Les autres
occurrences de la même photo restent éligibles.

Pour trouver une identité et un UUID avec une connexion SQLite en lecture
seule, utiliser les requêtes suivantes. Les BLOB des UUID sont en ordre
réseau. Guid accepte aussi les 32 caractères hexadécimaux sans séparateur.

```sql
SELECT TechnicalIdentity, RepresentationDimensions
FROM RecognitionProvider WHERE RepresentationDimensions IS NOT NULL;
SELECT p.FileName, o.SortOrder, hex(o.FaceOccurrenceId) AS Occurrence
FROM Photograph p JOIN FaceOccurrence o USING(PhotographId)
WHERE p.CurrentDetectionId=o.DetectionId AND o.IsIgnored=0
ORDER BY p.PhotographRowId,o.SortOrder;
```

`--similar-occurrence UUID --similarity-provider IDENTITÉ --catalog photos.imc`
renvoie le score brut et les références sans vecteur. `--similarity-top`
vaut 10 par défaut. `--similarity-minimum` accepte un score entre -1 et 1.
`Search` renvoie une liste vide pour une cible absente ou sans voisin
admissible. `FindOccurrence` distingue les deux cas. En CLI, une cible
absente produit `Target: null` et le code 2, tandis qu’une cible présente
sans voisin produit le code 0. R4b devra traiter l’absence de vecteur
comme une indisponibilité, avant toute décision de création de personne.

La commande valide
le schéma et l’identité à l’ouverture. Elle contrôle les représentations
éligibles pendant la lecture sans lancer de contrôle intégral SQLite.
Aucun modèle ou original n’est nécessaire.

### V1c sur corpus annoté

Pour évaluer les représentations déjà persistées, utiliser le mode
autonome sur un catalogue v9. Python et NumPy suffisent. Le script
n’importe OpenCV et ONNX Runtime qu’en mode de comparaison complète.
Le fichier du modèle et les photographies d’origine sont inutiles pour
le mode autonome.

Le CSV UTF-8 conserve le format `relative_path,sort_order,label`.
Utiliser un catalogue de test avec une seule racine, les chemins relatifs
stockés dans SQLite et des labels anonymes. Prévoir plusieurs vues de
chaque personne et plusieurs personnes. Le script contrôle la racine
unique, refuse les clés ambiguës même si l’autre occurrence se trouve
hors de la fenêtre d’échantillonnage et rejette les lignes CSV dupliquées.
Le compteur hors échantillon est la différence entre les ensembles de
clés fournies et trouvées.

```powershell
$catalog = 'D:\ValidationR4a\photos.imc'
$labels = 'D:\ValidationR4a\labels.csv'
py -3.12 -m pip install numpy
py -3.12 tools/verify-sface-opencv.py --annotations-only --catalog $catalog --labels $labels --limit 100 --threshold 0.3 --threshold 0.5 --threshold 0.7
```

Le rapport fournit le nombre d’occurrences et de labels, le nombre de
paires dans chaque catégorie, leurs minimums, p10, médianes, p90 et
maximums, le recouvrement et les erreurs par seuil exploratoire. Les
catégories sans paire sont explicites. Le seuil n’exprime aucune
probabilité et ne fixe pas de décision de reconnaissance. Conserver
les photos, annotations et vecteurs hors dépôt. Le mode autonome a été
testé sur un catalogue synthétique. Le corpus annoté réel reste à évaluer.

Le mode de comparaison complète reste accessible en retirant
`--annotations-only` et en fournissant `--model`, avec OpenCV et ONNX
Runtime installés. Il vérifie l’empreinte officielle avant inférence.

### Suite R4b

`Person` peut déjà exister sans `PersonName`. Les écritures existantes
de confirmation et d’édition restent les chemins manuels. La vue
`ApplicablePersonAssociation` porte leur applicabilité actuelle, et les
tables de fusion et d’opérations conservent l’historique des corrections.
R4b devra distinguer une proposition automatique d’une confirmation, et
conserver durablement les rejets et corrections humains. Une
réévaluation devra citer les versions techniques qu’elle a utilisées,
respecter les fusions et scissions, distinguer la qualité de référence
de la fiabilité d’une association, et éviter la propagation des
associations fragiles. R4a n’écrit aucune association et ne fixe pas de
seuil d’admission ou d’alerte.

### Mesures et précision

Banc Release sur Debian 13 x64, .NET 10.0.15, Xeon Platinum 8573C avec
deux processeurs visibles. Vecteurs synthétiques de 128 composantes.
Chaque scénario mesure un premier passage puis neuf passages chauds.
Les temps ci-dessous sont en millisecondes. Les allocations sont cumulées
pour le chargement d’un instantané et diffèrent de sa mémoire résidente.

| Occurrences | Lecture médiane | Décodage médian | Préparation médiane | Top 10 médian / p90 | Top 10 moyen sur 20 appels, médiane | Classement complet médian | Allocation par chargement |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 | 1,40 | 0,44 | 0,59 | 0,07 / 0,10 | 0,08 | 0,11 | 0,17 Mo |
| 500 | 3,49 | 2,36 | 2,65 | 0,33 / 0,71 | 0,35 | 0,66 | 0,76 Mo |
| 1 000 | 6,82 | 0,34 | 0,92 | 0,38 / 0,52 | 0,41 | 0,65 | 1,50 Mo |
| 2 500 | 11,58 | 0,77 | 2,36 | 0,74 / 0,97 | 0,75 | 1,61 | 3,82 Mo |
| 5 000 | 18,44 | 1,45 | 3,30 | 1,54 / 1,91 | 1,43 | 3,47 | 7,64 Mo |

À 5 000 occurrences, le premier passage a mesuré 1,94 ms d’ouverture,
19,97 ms de lecture, 1,47 ms de décodage et 4,82 ms de préparation. Le
p90 de lecture était de 68,02 ms. Ce premier passage suit la création du
catalogue de test et utilise le cache système disponible. Le plan SQLite
utilise la clé primaire de RecognitionProcessing et les index existants
d’occurrence et de détection courante. Aucun index supplémentaire n’est
nécessaire pour ce plan.

Sur 1 000 paires synthétiques, l’écart maximal entre le cosinus brut avec
norme double et une normalisation arrondie en float32 avec produit double
a été de 6,38 × 10⁻⁸. Le moteur conserve le vecteur brut et une norme
pour éviter cet arrondi supplémentaire. Sur 507 paires à 128 dimensions,
l’écart absolu maximal est de 3,05 × 10⁻¹⁶ par rapport à une référence
décimale après mise à l’échelle et de 3,58 × 10⁻⁸ par rapport à la
normalisation float32. Le classement top-K des scores proches et des
égalités a aussi été vérifié avec la référence décimale.

Ces mesures n’incluent aucune
inférence. Le temps par requête croît avec le nombre d’occurrences, et
le classement garde au plus K entrées candidates.

```bash
dotnet run --project ImageCatalog.Tests -c Release -- --face-similarity-benchmark
```

## Regroupement incrémental R4b

### Audit et migration v10

La relation PersonAssociation porte l’unicité effective par occurrence.
La migration conserve ses colonnes dans le même ordre et toutes les valeurs
historiques. Elle ajoute l’origine automatique 2 et autorise la date de
confirmation absente pour cette origine. Une confirmation humaine renseigne
la date sans effacer l’origine automatique. Les métadonnées automatiques
sont dans AutomaticAssociationDecision, avec politique, preuve technique,
date et score éventuellement absent. L’indice de fiabilité reste NULL.
Le fondateur possède un vecteur validé, sans score d’auto-similarité.

La migration sauvegarde le catalogue avant de recréer la table, ses contraintes,
ses index et les déclencheurs de portrait. Le format positionnel, les
empreintes et les valeurs des journaux v9 sont préservés. Les décisions
automatiques sont immuables et leur enregistrement survit à la suppression
ou à la restauration d’un lien effectif. Un journal de fusion peut donc
restaurer son association et retrouver son évaluation par identifiant.
La fusion explicite déplace les liens et conserve les rejets historiques.
Un rejet visant une personne absorbée s’applique à sa destination active
tant que la redirection existe. Une correction humaine reste prioritaire.

Les anciens lecteurs de noms confirmés, le texte FTS dérivé des noms et
le contrat de lecture des annotations confirmées filtrent sur ConfirmedUtc.
Le filtre relationnel et les projections Personnes et du visualiseur
montrent les liens effectifs, avec leur statut automatique. Ces liens
ne déterminent pas de nom pour Ollama ou les XMP avant confirmation.
La présence applicable au contenu et la robustesse de la décision
automatique sont deux informations distinctes. Les alertes comptent les
liens fragiles et techniquement à revoir.

### Politique et reprise

La CLI et WPF chargent le même JSON et prennent une copie immuable de la
politique pour toute la campagne. Les valeurs 0,35, 0,40 et 0,02 sont
respectivement les seuils exploratoires d’admission, de référence fiable
et de marge. Les deux premiers appartiennent à [-1, 1], le dernier à
[0, 2]. Le seuil fiable doit être au moins égal à celui d’admission.
Une égalité au seuil est admise. Une égalité entre personnes reste
ambiguë, même avec une marge de zéro. Une marge exactement égale au
minimum positif est admise. Le fournisseur doit être inscrit et déclarer
ses dimensions. Les décisions gardent le fournisseur, les paramètres
et la version 3 de l’algorithme depuis R4c.

Le parcours ordonne les photos puis les visages par UUID. Un visage sans
candidat admissible peut créer une personne anonyme et son lien fondateur dans
la même transaction. Le paramètre JSON `AllowNewPeopleWithoutReferences`
détermine si l’absence d’ancrages chez d’autres personnes bloque cette création.

- Avec `false` (par défaut), un report est possible si une personne avec au
  moins une occurrence courante non ignorée n’a aucun ancrage admissible.
  Une photo temporairement indisponible, une purge en attente de recalcul,
  un autre fournisseur ou des preuves obsolètes peuvent produire ce cas.
  Un rejet humain de la paire exclut cette destination.
- Avec `true`, un visage sans candidature admissible peut fonder une
  nouvelle personne même dans ce cas. Cela permet de poursuivre si des
  références restent indisponibles, au prix d’un risque de doublon.
  Une ambiguïté entre des candidats comparables reste sans attribution.

Le rapport distingue `PeopleWithoutCurrentOccurrences` (uniquement des
occurrences historiques ou ignorées), `PeopleWithoutValidEmbeddings`
(occurrence courante, mais aucun vecteur exploitable dans l’instantané
du fournisseur choisi) et `PeopleWithoutAdmissibleAnchors` (vecteur
exploitable sans ancrage admissible, par exemple pour cause de preuve
obsolète ou de contradiction humaine). Leur somme donne
`PeopleWithoutReferences`. Les profils qui n’ont jamais eu de lien facial
sont hors de ces compteurs. Les personnes uniquement historiques restent
dans le catalogue et ne bloquent pas les nouvelles créations dans les deux
modes. Les personnes manuelles et automatiques suivent les mêmes règles
de disponibilité. Le nom et le statut de confirmation ne garantissent pas
la disponibilité d’un vecteur.

Le score d’une personne est le maximum des cosinus de ses références
admissibles. La campagne classe les personnes distinctes après exclusion
des paires rejetées et calcule la marge sur les deux premières, même si
la deuxième reste sous le seuil d’admission. Ainsi, avec 0,351 et 0,349,
la marge de 0,002 est insuffisante pour une politique exigeant 0,02.
La meilleure candidature doit elle-même atteindre le seuil d’admission
et satisfaire la garde d’ancrage. Une égalité entre personnes reste
ambiguë et un écart exactement égal au minimum positif est admis. Une
marge insuffisante ou un ancrage incompatible produit une ambiguïté,
sans création d’identité.

Un ancrage est un fondateur dont le propriétaire et le contrat facial
sont compatibles, ou une confirmation humaine courante disposant d’un
vecteur frais et sans contradiction issue d’une fusion. En présence de
plusieurs ancrages, le meilleur cosinus humain prime. L’UUID ne départage que les égalités. Un lien
automatique solide doit avoir atteint le seuil fiable sur son meilleur
score et sur l’ancrage. Sa preuve dépend à la fois des références du
gagnant et des références concurrentes utilisées pour la marge. Une
visite itérative mémoïsée, bornée par le graphe des preuves accessibles,
écarte les cycles et propage l’obsolescence des dépendances. Les liens
fragiles restent consultables et ne servent jamais de références.

La version 3 conserve les liens et accepte les preuves compatibles de version 2. Les
comparaisons réalisées sous d’autres seuils ou une version non prise en charge restent à
réexaminer et sortent des références admissibles. Le choix du mode de
création est enregistré dans la politique v2 et n’invalide pas les
comparaisons antérieures régies par les mêmes seuils. Après purge, un
fondateur peut être utilisé dès le recalcul pour le même fournisseur,
la même occurrence, la même détection, la même version du contenu et la
même orientation, sans réécriture de sa preuve. Les liens issus d’une
comparaison conservent leur preuve d’origine et doivent être réexaminés
si les dépendances techniques ont changé. Une nouvelle détection crée
de nouveaux identifiants. Les confirmations et les rejets historiques
ne sont pas transférés automatiquement. La redistribution globale et
les fusions automatiques restent dans R4c.

L’annuaire affiche le dernier état enregistré et contrôle localement
la fraîcheur technique directe. Il ne valide pas en arrière-plan le
graphe ni les seuils d’une politique. WPF et CLI présentent le même
bilan de campagne pour l’évaluation sous la politique choisie. Les
ambiguïtés historiques restent consultables. Un rattachement retire
l’ancienne ambiguïté de la file active, même après dissociation.
Une purge, une invalidation, une nouvelle détection ou un changement
direct des références rend la preuve obsolète. La campagne réévalue
les visages sans association et conserve les évaluations identiques
sans écriture. Le catalogue conserve la dernière preuve d’ambiguïté
par occurrence. Le libellé de report indique le résultat du dernier
regroupement, même si un ancrage redevient disponible entre deux
campagnes. La disponibilité est réévaluée au regroupement suivant.

La galerie distingue la confiance du détecteur, le cosinus brut d’une
comparaison et l’état de validation humaine. Les fondateurs n’ont pas
de cosinus. La fiabilité de l’association reste à NULL tant qu’aucune
méthode n’est validée.

### Concurrence et opérations humaines

La campagne matérialise les représentations et l’état relationnel dans
le même instantané de lecture et ferme SQLite avant de comparer.
Les déclencheurs de l’époque GroupingEpoch couvrent les changements de
photos, occurrences, représentations, propriétaires, fusions, rejets et
décisions. Chaque écriture par photo vérifie l’époque et la génération
du fournisseur sous verrou SQLite. Cette protection globale détecte
aussi l’apparition d’une nouvelle référence concurrente, y compris si
elle n’était pas dans le résultat de recherche. Un changement de
catalogue interrompt la campagne avec un bilan de conflit. Les photos
déjà validées sont conservées. Aucune réattribution implicite n’a lieu.

La dissociation et la réaffectation manuelles mémorisent un rejet
pour l’ancienne paire visage/personne. Une réaffectation est confirmée
humainement. Une nouvelle confirmation explicite sur une même identité
lève les veto directs et redirigés de cette destination. Une fusion qui rapproche des décisions opposées
enregistre leur rencontre avec l’identifiant du lien et la date de
confirmation concernée. Les rencontres suivent les redirections lors de
fusions successives. Tant que le conflit subsiste, le lien humain est
conservé et son visage est exclu des références. Une nouvelle attribution
explicite peut résoudre le conflit et demeure prioritaire lors d’une
fusion ultérieure, sauf rencontre avec un autre rejet. L’annulation
retire les rencontres issues de la fusion annulée. Les anciens journaux
sans rencontre explicite restent lisibles. Leurs marqueurs existants et
les dates des redirections servent de repli.

Le journal versionné des nouvelles fusions et scissions inclut les
rejets pertinents ainsi que les preuves automatiques concernées par
les liens. Les fusions déplacent les liens et redirigent les identités.
Les rejets et preuves ne changent pas de propriétaire historique et
restent à leur emplacement. L’annulation vérifie leur empreinte avant
de restaurer les liens et redirections. Les anciens journaux conservent
leur forme et leur empreinte d’origine.

Pour exclure une occurrence du traitement, dissocier le lien puis
utiliser **Ignorer les visages**. La réactivation passe par **Rétablir les
visages**. Le regroupement conserve les identités et les noms lors d’une
purge ou d’un changement de fournisseur.

### Validation par partition sur le corpus local

Le propriétaire a fourni les agrégats V1c de 12 occurrences sur quatre
photos, huit personnes, quatre paires intra-personne et 62 inter-personnes.
Le minimum intra-personne était d’environ 0,375132, le maximum inter-personnes
d’environ 0,349451. Cette série ne calibre aucune probabilité.

Sous PowerShell, depuis le dépôt, utiliser une destination inédite. La
restauration fait une copie SQLite cohérente, ouvre et migre uniquement
la copie. Adapter les chemins et vérifier que l’identité SFace correspond
au fournisseur enregistré. Le CSV comporte les colonnes
`relative_path,sort_order,label`. Les annotations servent uniquement à
la comparaison.

```powershell
$source = 'E:\Validation\sface-avant-regroupement.imc'
$catalog = 'E:\Validation\sface-r4b.imc'
$policy = 'E:\Validation\r4b-policy.json'
$labels = 'E:\Validation\annotations.csv'
$provider = 'opencv-sface/face_recognition_sface_2021dec.onnx@0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79/implementation=1/contract=1'
@{
    ProviderIdentity = $provider
    AdmissionThreshold = 0.35
    ReliableReferenceThreshold = 0.40
    MinimumCandidateMargin = 0.02
    AllowNewPeopleWithoutReferences = $false
} | ConvertTo-Json | Set-Content -Encoding utf8 $policy

dotnet run --project ImageCatalog.Cli -c Release -- --catalog $catalog --restore-catalog $source
if ($LASTEXITCODE -ne 0) { throw 'Échec de la copie ou de la migration' }
$groupingJson = dotnet run --project ImageCatalog.Cli -c Release --no-build -- --catalog $catalog --group-people $policy
if ($LASTEXITCODE -ne 0) { throw 'Échec du regroupement' }
$partitionJson = py -3.12 tools/verify-person-grouping.py --catalog $catalog --labels $labels
if ($LASTEXITCODE -ne 0) { throw 'Échec de la comparaison' }
$grouping = ($groupingJson -join "`n") | ConvertFrom-Json
$partition = ($partitionJson -join "`n") | ConvertFrom-Json
$grouping
$partition
$replay = dotnet run --project ImageCatalog.Cli -c Release --no-build -- --catalog $catalog --group-people $policy
if ($LASTEXITCODE -ne 0 -or ($replay | ConvertFrom-Json).Transactions -ne 0) { throw 'Le rejeu a échoué ou a écrit' }
```

Attendre huit groupes, quatre associations par comparaison, quatre paires
correctement réunies et 62 séparations correctes. Le rapport doit compter
zéro fusion incorrecte, zéro séparation incorrecte, zéro occurrence sans
personne et une association fragile. En cas d’écart, examiner les scores
et les décisions, y compris la paire faible et les ambiguïtés éventuelles,
avec les seuils de la politique testée. Le second passage doit signaler zéro transaction utile. Le
comparateur ne renvoie que des agrégats et compare l’égalité des
appartenances, indépendamment des UUID générés. Pour examiner l’ordre,
préparer un autre catalogue de test avec les mêmes occurrences et une
séquence d’indexation différente, puis comparer ses partitions. Le
catalogue annoté réel n’a pas été exécuté dans cet environnement.

### Mesures synthétiques

Le benchmark utilise un catalogue local Linux x64 en Release, avec une
occurrence par photo et un groupe dense. Il traite d’abord toutes les
occurrences sauf cinq, ajoute les cinq restantes, puis rejoue la campagne
complète. Les mesures de stabilisation isolent, lors du rejeu, la phase
de validation du graphe et de préparation des références. Le total du
rejeu inclut également les lectures SQLite et le décodage des preuves.

| Occurrences | Rejeu complet (ms) | Validation et préparation des références (ms) | Transactions au rejeu |
| ---: | ---: | ---: | ---: |
| 100 | 9,9 | 0,52 | 0 |
| 500 | 26,9 | 1,67 | 0 |
| 1 000 | 73,7 | 4,21 | 0 |
| 2 500 | 150,5 | 2,14 | 0 |
| 5 000 | 168,3 | 8,60 | 0 |

Chaque ajout de cinq occurrences a réalisé cinq transactions. La
publication SQLite domine toujours la phase initiale pour ce scénario
à une occurrence par photo.

```powershell
dotnet run --project ImageCatalog.Tests -c Release -- --person-grouping-benchmark
```

### Périmètres WPF

WPF capture les identifiants des photographies et les chemins des racines
enregistrées avant le traitement. Le mode dossier utilise les délimitations
de répertoires et le chemin de la racine, en conservant la distinction entre
une racine UNC et un alias par lettre de lecteur. L’indexeur ajoute à la
sélection les identifiants réellement indexés lors de la campagne. Sur le
catalogue entier, aucune découverte de fichier n’est déclenchée. Le moteur
de regroupement limite les décisions à la sélection et calcule toujours
ses références à partir du catalogue entier. Les commandes CLI conservent
leur périmètre d’origine. [Guide WPF](reconnaissance-wpf.md)

## Cycle de vie et ambiguïtés v11

### Audit de la base R5a

Base examinée `183ab0f9161d57226ed81f5783f8f6b38ff81950`.
L’index unique partiel de PersonAssociation garantit un seul lien par
occurrence. Un autre protège le lien à une photo entière par personne.
Les déclencheurs imposent de retirer le portrait représentatif avant de
déplacer son lien. PersonMerge redirige les identités absorbées. Le journal
de CatalogPersonJournal capture les colonnes de Person dans leur ordre
physique et calcule une empreinte sur le JSON, avec des champs optionnels
depuis v10. Ajouter une colonne à Person aurait modifié ces empreintes.
La migration additive ne change ni ces colonnes ni les anciens instantanés.

CatalogRecognitionPhoto et CatalogSimilarity rattachent une représentation
au fournisseur, à la version de traitement, au contenu et à l’orientation.
CatalogGrouping vérifie les références, les ancrages, les rejets redirigés
et l’époque d’écriture. Les liens fragiles ne deviennent pas des références.
GroupingAmbiguity contient déjà les identifiants des comparaisons et la
marge. GroupingRejection conserve les veto humains indépendamment du modèle.
ApplicablePersonAssociation, les confirmations et les noms principaux
déterminent le contexte nominatif. FTS5 est dérivé des liens applicables.
WritePeople notifie uniquement après validation de la transaction.

### Migration 011 et compatibilité

La table indépendante `PersonLifecycle` ne contient que les inconnues, avec
`PersonId` comme clé UUID_BLOB et `ChangedUtc` pour dater le classement.
Son absence de ligne signifie que la personne est visible si elle n’est pas
absorbée. Le nom, le statut ignoré d’un visage et ce classement sont
indépendants. Les personnes inconnues gardent leurs associations, participent
à la reconnaissance et peuvent être réactivées. La fusion vérifie explicitement
les deux classements observés et conserve celui de la destination. L’annulation
compatible retrouve le classement de la source. Une modification ultérieure
de la destination invalide l’empreinte de fusion.

La migration laisse intacts Person et les instantanés v9/v10. La première
v11 expérimentale avec colonne State est refusée avant toute écriture.
Conserver ce fichier. Ouvrir une copie de la sauvegarde v10 avec le nouveau
binaire pour migrer. Cette copie ne contient pas les éditions ultérieures de
la v11 expérimentale. Le binaire précédent permet de les consulter sur une
copie séparée. Il n’existe pas de conversion automatique entre ces deux v11.

### Suppression physique définitive

La prévisualisation compte les liens, les photographies distinctes, les
confirmations humaines et les sources absorbées. La transaction revalide
l’identité du catalogue, le profil, le classement, les relations et
l’ensemble récursif des sources avant toute écriture. Une source absorbée
portant encore un lien actif signale une incohérence et bloque la suppression.
La suppression de C après A → B → C retire les trois personnes.

| Dépendance | Traitement dans la transaction |
|---|---|
| PersonOperation et PersonMerge | Les clés étrangères RESTRICT imposent le retrait préalable des opérations et redirections de la famille. Les instantanés sont lus avec leurs types historiques. Les UUID binaires de personnes, noms, associations, redirections, veto et propriétaires de preuves, les références JSON internes et les identifiants hexadécimaux des conflits sont contrôlés. Les opérations dépendantes, même annulées, sont retirées. Les opérations indépendantes conservent leurs empreintes. |
| PersonAssociation | Le représentant est effacé avant les liens pour respecter les déclencheurs. Tous les liens de la famille disparaissent, y compris les présences globales et historiques. La clé vers Person est restrictive. |
| PersonName et PersonLifecycle | Suppression en cascade avec Person, qui porte aussi les notes et les dates personnelles. |
| GroupingRejection | Retrait des seules paires de la famille, y compris celles des sources absorbées. |
| AutomaticAssociationDecision | Retrait des décisions des liens supprimés et de celles dont la clé OriginalPersonId vise la famille. Une réaffectation humaine à une autre personne reste confirmée. |
| GroupingAmbiguity et références JSON | Retrait des références aux personnes supprimées, conservation des scores restants et classement historique de la preuve concernée. Aucune promotion de l’autre candidat. |
| Recherche et concurrence | Reconstruction FTS5 des photographies touchées. Le contexte nominatif est dérivé des confirmations applicables restantes. Les déclencheurs et l’incrément explicite de GroupingEpoch interdisent la publication d’un lot antérieur. Les notifications suivent le commit. |

La perte d’un candidat ayant contribué à la marge peut aussi rendre fragile
la justification d’une autre association. Le moteur parcourt les dépendances
inverses, interrompt la propagation aux confirmations humaines et marque
les preuves touchées `Invalidated`. Les liens automatiques conservés passent
à « À réexaminer » et ne fournissent plus de références. Les scores conservés
restent historiques. Aucun score n’est reconstruit.

Une erreur ou une annulation avant validation annule toutes les écritures.
Les photos, détections, occurrences, portraits SQLite, embeddings, originaux
et XMP restent intacts. Les visages libérés admissibles peuvent former de
nouvelles identités. L’application ne propose ni corbeille ni annulation de
suppression. La suppression des lignes ne constitue pas un effacement
sécurisé des pages SQLite, du WAL ou des sauvegardes externes.

### Décisions humaines et ambiguïtés

Le premier rejet conserve la preuve et sa date, retire sa fraîcheur automatique
et ouvre un examen manuel. Le dialogue relit les candidatures avant de proposer
la suivante. La file **Visages ambigus** rassemble les évaluations courantes
et les examens manuels ayant encore une candidature admissible. La validation
relit la version de preuve, les personnes, les rejets et la cible dans la
transaction. Après rejet de toutes les candidatures, le visage libre quitte
cette file et reste disponible pour une attribution ou un futur regroupement.
Le retrait d’un veto n’effectue aucune attribution. Une nouvelle évaluation
peut remplacer la précédente. Les rejets restent indépendants du modèle.

**Associer à une personne** valide en bloc une sélection mixte, transfère
les liens existants avec rejet des anciennes paires, confirme les liens
automatiques conservés et crée les liens absents. Une décision positive
explicite lève pour cette occurrence les veto directs et ceux des sources
redirigées vers la destination. Les fusions aplatissent les redirections.
Cette correction conserve les rejets indépendants et rend incompatible une
annulation de fusion qui contredirait la décision. Même sans changement
du lien, retirer un veto est une écriture notifiée. Elle ne modifie ni
l’horodatage du lien ni le texte FTS. Répéter sans changement n’écrit rien.

Le compteur de candidatures porte sur la dernière preuve conservée par
occurrence, y compris après attribution. Les références exactes et le
portrait courant sont distincts. Les preuves anciennes sans cosinus restent
lisibles sans réécriture. La lecture utilise le dernier état technique
catalogué. La campagne contrôle la validité récursive et la politique
courante. Voir le [protocole Windows](validation-identites.md#protocole-windows-r5a-bis).

### Provenance et examen manuel après suppression

Lorsqu’un lien automatique a ensuite été attribué humainement à une autre
personne, supprimer son propriétaire d’origine peut retirer la ligne
`AutomaticAssociationDecision` désignant cette origine. L’identifiant du
lien humain, la confirmation et les veto indépendants restent intacts.
Le portrait reste blanc et le lien peut fournir une référence humaine
si sa représentation est exploitable. Aucune copie de la provenance
supprimée n’est ajoutée.

`Invalidated` signale la perte d’une dépendance. Pour une ambiguïté,
`Retired` exclut la fraîcheur automatique et `CandidatesRemoved` indique
que des références de candidats ont été retirées directement. Ce dernier
marqueur facultatif ne contient aucun identifiant. Une ancienne preuve
déjà élaguée sans ce marqueur ne permet pas toujours de distinguer la
cause précise. Les valeurs d’origine restent historiques. Le nettoyage
préserve `ManualReview` si l’examen avait commencé. La file et la
transaction de confirmation exigent toujours une cible libre admissible
et une candidature active non rejetée. La suppression ne valide aucun
candidat. Une correction de veto depuis une candidature vérifie aussi
la destination effective de la redirection au moment de l’écriture.
Aucune migration supplémentaire et aucune conversion de la v11
expérimentale ne sont effectuées.

### Rejeu des anciennes comparaisons

Une ambiguïté v10 reste consultable après migration. L’écriture compare
la décision complète et sa forme historique exacte dépourvue des champs
optionnels de présentation. Un rejeu identique conserve la date et les
paramètres historiques. Il n’enrichit pas les rangs, scores, rôles ou motifs
absents. Le dialogue indique les scores indisponibles. L’échelle des couleurs
n’entraîne aucune écriture. Aucun score n’est reconstitué depuis un vecteur
plus récent.

Le candidat, l’ancrage, la référence, les versions techniques, la génération,
la marge, la politique et le fournisseur restent discriminants. Les marqueurs
d’invalidation, de retrait et d’examen manuel empêchent de confondre une
ancienne preuve avec une nouvelle décision automatique valide. Le test
CheckLegacyCampaign contrôle ces écarts indépendamment puis vérifie
l’absence de publication au rejeu suivant.

## Contrat R4c des preuves et des transactions

Aucune migration. `Policy.Version=3` et `Evidence.Format=1` identifient les
nouvelles décisions. Chaque entrée de `References` porte une occurrence
versionnée, la personne, le rang, le cosinus et les rôles `Best`,
`SelectedAnchor`, `Anchor`, `HumanAnchor`. La même occurrence peut jouer
les deux rôles en une seule entrée. Au plus quatre références suffisent
pour les deux premières personnes. Un fondateur n’a pas de comparaison
justifiant son rattachement. `IncompleteCreation` conserve le motif d’une
création autorisée en présence d’une autre identité sans ancrage et non
exclue par un rejet. Il ne modifie pas `PersonLifecycle`.

Les politiques v2 avec les mêmes seuils et fournisseur restent acceptées,
y compris la sérialisation sans option de création. Le lecteur JSON strict
des paramètres reste inchangé. Le format historique absent reste absent
à la sérialisation. Les preuves d’ambiguïté v2 équivalentes, y compris
la forme v10 sans détails d’affichage, ne sont pas enrichies au rejeu.
Les projections vérifient les dépendances directes. La campagne contrôle
également les dépendances indirectes et les cycles. La suppression physique
continue d’élaguer les identités dans `References`. Aucun nouveau champ
persisté ne duplique leurs identifiants.

Une seule preuve active par association. Le réexamen enregistre le type
précédent et le score d’ancrage antérieur lorsqu’il réécrit une comparaison
solide. Une dégradation marque le JSON existant invalide sans perdre ses
scores. Les décisions humaines restent hors réécriture. Les instantanés
des journaux restent intacts. L’annulation compare les mêmes identifiants de décisions et d’occurrences
dans l’ordre journalisé. Pour le calcul d’empreinte uniquement, elle utilise
les lignes techniques de l’instantané initial, puisque la fusion ne les
modifie pas. Les autres dépendances restent exactes, notamment les rejets,
les liens humains, les noms et la continuité. Une modification relationnelle
incompatible interdit l’annulation. Les preuves actualisées depuis la fusion
restent sur disque avec leurs derniers scores et sont invalidées avec leur
descendance au retour des propriétaires précédents. Aucun historique exhaustif
de chaque version de score n’est nécessaire à cette garantie. Les calculs ont
lieu après fermeture de la transaction de lecture. La publication revérifie
catalogue, génération et époque dans chaque transaction photographique.
Les déclencheurs v10 sur les décisions font avancer cette époque.
Les notifications suivent la validation. Voir [les règles détaillées](multi-ancrages.md).

La fonction locale `ValidDecision` est enregistrée sur chaque connexion
ImageCatalog. Elle vérifie les rôles v3, les scores finis, les rangs, la
marge, la politique, le catalogue, le fournisseur et la version de cible.
Elle ne change pas le schéma SQLite. La projection contrôle aussi les
dépendances techniques directes. La validation de campagne parcourt en
plus le graphe complet. Une preuve invalide ne doit pas servir de référence.
Le recalcul des cosinus depuis les vecteurs ne fait pas partie de la lecture
de galerie. Les évolutions de classement inconnu incrémentent l’époque.
Le réexamen change le fournisseur et le propriétaire de la preuve active
uniquement après nouvelle comparaison indépendante réussie. Les preuves
historiques contenues dans les journaux restent soumises au nettoyage
lors d’une suppression physique.

### Filtrage des différences de preuves lors d’une annulation

Les onze champs de chaque ligne `AutomaticAssociationDecision` sont comparés
par valeur, octets inclus. L’ordre, le nombre de preuves, les liens, les
décisions humaines, les rejets et les autres dépendances restent couverts
par le journal et l’empreinte relationnelle. Seuls deux changements techniques
peuvent être normalisés avant calcul de cette empreinte.

1. Invalidation exacte par `json_set` du seul marqueur `Invalidated`. Les
   dix autres colonnes doivent être identiques.
2. Remplacement cohérent par une décision solide de format 1 produite après
   l’ancienne évaluation. `PersonAssociationId`, `OccurrenceId` et
   `Confidence` restent identiques. `OriginalPersonId` doit correspondre à la
   destination actuelle, avec un lien automatique non confirmé. La cible
   conserve photo et détection. La preuve rappelle le type et le score
   d’ancrage précédents ainsi que le motif de création. Le fournisseur et sa
   génération, la version de traitement, la politique, le type et le score
   doivent correspondre à la nouvelle preuve validée. Un changement isolé
   de date, de politique ou de score ne suffit pas.

Les différences non classables bloquent l’annulation, y compris si plusieurs
réévaluations ne permettent plus de relier la preuve au journal. Une preuve
modifiée conservée est invalidée après retour aux propriétaires antérieurs,
avec propagation. Il n’y a ni restauration silencieuse d’un score ancien
ni modification du format des journaux v9 à v11.

## Projection vers les compagnons

La [synchronisation R6a](synchronisation-identites-xmp.md) conserve le schéma v11. Chaque photographie est relue avec ApplicablePersonAssociation, le nom principal, PersonLifecycle, les redirections et le contrôle de conflit humain. La validation des liens solides réutilise le graphe de reconnaissance à époque constante. Les notifications locales après transaction ne donnent aucune garantie de livraison. Le rejeu du périmètre inclut les photographies sans propriétaire et nettoie les noms gérés même après suppression physique. Aucun import de personne depuis les XMP.

La stabilisation R6a ne crée aucune table. L’absence connue dans Photograph est distinguée de la disparition après capture. Une racine déplacée, un contenu en attente de vérification ou un changement du catalogue interrompent la publication concernée. Le SHA-256 disponible reste vérifié hors transaction pour une écriture préparée. La provenance et l’empreinte de géométrie résident dans le compagnon.

## Analyse référencée R6b

Le schéma v11 reste inchangé. La CLI référencée travaille directement avec les compagnons. WPF compare le timbre et l’empreinte au catalogue actif pour rattraper une indexation manquée même sur un rejeu sans écriture. Une erreur SQLite après publication laisse le compagnon sur disque. Relancer la résolution ou réindexer le dossier. Voir le [guide et les mesures](analyse-semantique-referencee.md).

### Vérification des associations exportées pendant R6b

Le registre privé de synchronisation contient une empreinte du catalogue propriétaire, les valeurs gérées, les régions et, selon les options choisies, les liens d’association et la projection publique persistante. Le lecteur valide les structures IPTC et MWG contre ce registre. Un URI IPTC extérieur au registre ne suffit pas à imputer une association au catalogue. Le contrôle inverse ne porte que sur les assertions dont le propriétaire correspond au catalogue connecté.

Les associations applicables sont lues en une projection par photo. Pour un lien privé, la personne, le nom, l’association et l’occurrence doivent concorder. Si seuls les identifiants publics ont été exportés, le contrôle se limite aux personnes et occurrences attestées. Ce format ne permet pas de distinguer deux associations successives ayant exactement la même projection. Un export sans identifiants persistants ne constitue pas un contexte nominatif durable.

La projection applique les règles du contenu courant et exclut les propriétaires absorbés, inconnus, les visages ignorés et les conflits. Un lien automatique doit encore appartenir aux références solides selon sa politique enregistrée et les dépendances du regroupement. La vérification réutilise le calcul d’export et son époque SQLite. Les preuves sont partagées entre les occurrences ayant la même politique. Ce calcul peut lire des représentations SQLite. Il n’ouvre pas les images et ne lance pas de reconnaissance.

## Édition de photographie R7

Le [brouillon d’édition](edition-manuelle-metadonnees.md) ne conserve aucune transaction ouverte pendant la saisie. Les identifiants réservés ne deviennent des personnes que si une présence est encore demandée à la validation. Le schéma v11 conserve son unicité du lien confirmé personne/photo sans occurrence, avec ConfirmedContentVersion. Plusieurs régions MWG peuvent partager ce lien. La distinction entre présence indépendante et présence exclusivement liée à des zones est conservée dans le compagnon. Les identifications de visages réels passent par les associations d’occurrences existantes. Aucune migration ni donnée synthétique de reconnaissance.

Après vérification de la projection et publication XMP sous transaction d’identités, SynchronizeAsync actualise le texte et les mots-clés de la seule photographie. L’empreinte indexée doit correspondre aux octets publiés. Un échec après validation SQL permet de rejouer cette dernière étape. Une interruption avant cette validation demande de rapprocher le compagnon, sa sauvegarde et les associations.

## Migration 012

Le schéma courant est la v12. Le script [012.sql](../ImageCatalog.Index/Migrations/012.sql) ajoute deux tables strictes sans rowid. L’ouverture normale suit la procédure existante de sauvegarde SQLite sous `.avant-v11-<uuid>.sqlite` pour une base v11, validation du schéma puis migration en transaction. Une simulation exige un catalogue déjà migré. Conserver la sauvegarde pour revenir au binaire v11 sur une copie. Les UUID, les journaux de personnes, les détections, les liens et les compagnons ne sont pas convertis.

| Table | Fonction |
| --- | --- |
| SearchAlbum | AlbumId sur 16 octets, nom et clé unique normalisée, version de format, révision optimiste et définition JSON. Aucune ligne de résultat stockée. Une fusion se résout à la lecture par PersonMerge. |
| PhotographFacts | Clé étrangère PhotographId avec suppression en cascade. Embedded conserve la projection EXIF utile pour une modification du seul compagnon. Fields contient les valeurs consolidées et les scalaires numériques. HasAnalysis, Edited et Anonymous sont des indicateurs de présence. |

La migration n’ouvre aucun original. L’absence de ligne de projection exprime un état non vérifié. Au prochain passage d’indexation, le lecteur enrichit les photos concernées à partir de l’en-tête et du compagnon déjà ouverts. Un compagnon ambigu ou non fiable remet les indicateurs à l’état non vérifié. Seuls les champs EXIF de l’original restent alors recherchables. Un déplacement explicite invalide la projection jusqu’à réindexation. La seule recherche ne renseigne jamais ces tables. La sauvegarde en ligne et la restauration incluent les deux tables.

Le lecteur partage le tokenizer littéral et les tables FTS de la CLI. Les prénoms et alias proviennent des associations confirmées actives. Les changements de cycle de vie actualisent les entrées concernées, y compris à la migration pour les inconnus déjà présents. Le filtrage structuré par personne emploie la vue des associations applicables, y compris automatiques, avec option de restriction humaine.

Les index existants couvrent date, disponibilité, associations par personne, clés de mot-clé et liens photographiques. Les champs JSON occasionnels et la sélection par sous-chaîne peuvent requérir un parcours. Les [mesures et plans SQLite](recherche-photographique.md#mesures-locales) servent de référence avant d’ajouter des index spécialisés.

### Contrôles explicites en v12

RecordInspection enrichit le JSON Fields avec Local, Series, Documentary, RevisionState, Configuration et Projection. Ces valeurs concernent le dernier contrôle demandé. Elles ne contiennent ni consigne ni nom de personne. Une projection remplacée par l’indexeur ne conserve pas ces conclusions. Une ancienne ligne sans ces propriétés reste consultable. La révision de la photo et la racine sont contrôlées avant écriture. Les résultats d’un contrôle interrompu peuvent être partiels. Aucun changement de 012.sql ni nouvel index.
