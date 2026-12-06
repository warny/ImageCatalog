# Modèle du catalogue SQLite

Le [script initial](../ImageCatalog.Index/Migrations/001.sql) et la
[migration 002](../ImageCatalog.Index/Migrations/002.sql), puis la
[migration 003](../ImageCatalog.Index/Migrations/003.sql) et la
[migration 004](../ImageCatalog.Index/Migrations/004.sql) définissent le schéma v4. Les identifiants métier (`BLOB` de 16 octets) sont encodés en ordre réseau
RFC 9562. Les identifiants techniques entiers sont propres à la base. Les chemins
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
        blob CatalogId PK
        integer Singleton UK
        integer SchemaVersion
    }
    StorageRoot {
        integer StorageRootId PK
        text RootPath
        text PathKey UK
    }
    Photograph {
        integer PhotographRowId PK
        blob PhotographId UK
        integer StorageRootId FK
        integer CurrentDetectionId FK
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
        blob PhotographId PK,FK
        blob VersionKey PK
    }
    Detection {
        integer DetectionId PK
        blob PhotographId FK
        blob VersionKey
        text DetectorIdentity
    }
    FaceOccurrence {
        blob FaceOccurrenceId PK
        integer DetectionId FK
        blob PhotographId FK
        text XmpOccurrenceId
    }
    FacePortrait {
        blob FaceOccurrenceId PK,FK
        blob Image
        text ExtractorVersion
    }
    Person {
        blob PersonId PK
        blob RepresentativeFaceOccurrenceId FK
    }
    PersonName {
        blob PersonNameId PK
        blob PersonId FK
        text DisplayName
        integer IsPrimary
    }
    PersonAssociation {
        blob PersonAssociationId PK
        blob PersonId FK
        blob PhotographId FK
        blob FaceOccurrenceId FK
        integer ConfirmedContentVersion
    }
    Keyword {
        integer KeywordId PK
        text NormalizedName UK
    }
    PhotographKeyword {
        blob PhotographId PK,FK
        integer KeywordId PK,FK
        text OriginalName
    }
    PhotographSearch {
        integer rowid PK
        text Title
        text Description
        text Keywords
        text Persons
    }
    StorageRoot ||--o{ Photograph : contient
    Photograph ||--o{ Detection : versionne
    Detection o|--o| Photograph : "résultat courant"
    Detection ||--o{ FaceOccurrence : contient
    FaceOccurrence ||--o| FacePortrait : représente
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
