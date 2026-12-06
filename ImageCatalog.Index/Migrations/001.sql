CREATE TABLE CatalogInfo (
    CatalogId BLOB PRIMARY KEY NOT NULL CHECK(length(CatalogId)=16),
    Singleton INTEGER NOT NULL UNIQUE CHECK(Singleton=1),
    Name TEXT NOT NULL CHECK(length(trim(Name))>0),
    SchemaVersion INTEGER NOT NULL CHECK(SchemaVersion>0),
    CreatedUtc INTEGER NOT NULL,
    ModifiedUtc INTEGER NOT NULL
) STRICT;
CREATE TABLE StorageRoot (
    StorageRootId INTEGER PRIMARY KEY,
    Name TEXT NOT NULL,
    RootPath TEXT NOT NULL,
    PathKey TEXT NOT NULL UNIQUE,
    LastAvailableUtc INTEGER
) STRICT;
CREATE TABLE Photograph (
    PhotographRowId INTEGER PRIMARY KEY AUTOINCREMENT,
    PhotographId BLOB NOT NULL UNIQUE CHECK(length(PhotographId)=16),
    StorageRootId INTEGER NOT NULL REFERENCES StorageRoot ON DELETE RESTRICT,
    RelativePath TEXT NOT NULL,
    PathKey TEXT NOT NULL,
    FileName TEXT NOT NULL,
    FileLength INTEGER NOT NULL CHECK(FileLength>=0),
    LastWriteUtc INTEGER NOT NULL,
    ContentHash BLOB CHECK(length(ContentHash)=32),
    Width INTEGER CHECK(Width>0),
    Height INTEGER CHECK(Height>0),
    Orientation INTEGER CHECK(Orientation BETWEEN 1 AND 8),
    CaptureDate TEXT,
    Title TEXT,
    Description TEXT,
    DefaultTitle TEXT,
    DefaultDescription TEXT,
    TitleLanguage TEXT,
    DescriptionLanguage TEXT,
    XmpRelativePath TEXT,
    XmpFileLength INTEGER CHECK(XmpFileLength>=0),
    XmpLastWriteUtc INTEGER,
    XmpContentHash BLOB CHECK(length(XmpContentHash)=32),
    MetadataState INTEGER NOT NULL CHECK(MetadataState BETWEEN 0 AND 5),
    MetadataIndexedUtc INTEGER,
    Availability INTEGER NOT NULL CHECK(Availability BETWEEN 0 AND 2),
    IndexedUtc INTEGER NOT NULL,
    CurrentDetectionId INTEGER,
    UNIQUE(StorageRootId, PathKey),
    FOREIGN KEY(CurrentDetectionId, PhotographId) REFERENCES Detection(DetectionId, PhotographId) ON DELETE RESTRICT
) STRICT;
CREATE INDEX IX_Photograph_Availability ON Photograph(Availability, PhotographRowId);
CREATE INDEX IX_Photograph_CaptureDate ON Photograph(CaptureDate);
CREATE INDEX IX_Photograph_ContentHash ON Photograph(ContentHash) WHERE ContentHash IS NOT NULL;
CREATE TABLE Detection (
    DetectionId INTEGER PRIMARY KEY,
    PhotographId BLOB NOT NULL REFERENCES Photograph(PhotographId) ON DELETE RESTRICT,
    VersionKey BLOB NOT NULL CHECK(length(VersionKey)=32),
    InferenceVersion BLOB CHECK(length(InferenceVersion)=16),
    DetectorIdentity TEXT NOT NULL,
    SourceLength INTEGER NOT NULL CHECK(SourceLength>=0),
    SourceLastWriteUtc INTEGER NOT NULL,
    Width INTEGER NOT NULL CHECK(Width>0),
    Height INTEGER NOT NULL CHECK(Height>0),
    CreatedUtc INTEGER NOT NULL,
    Origin INTEGER NOT NULL CHECK(Origin IN (0,1)),
    OccurrenceCount INTEGER NOT NULL CHECK(OccurrenceCount BETWEEN 0 AND 512),
    UNIQUE(PhotographId, VersionKey),
    UNIQUE(DetectionId, PhotographId)
) STRICT;
CREATE TABLE FaceOccurrence (
    FaceOccurrenceId BLOB PRIMARY KEY NOT NULL CHECK(length(FaceOccurrenceId)=16),
    DetectionId INTEGER NOT NULL,
    PhotographId BLOB NOT NULL,
    XmpOccurrenceId TEXT CHECK(length(XmpOccurrenceId) BETWEEN 1 AND 128),
    SortOrder INTEGER NOT NULL CHECK(SortOrder>=0),
    X REAL NOT NULL CHECK(X>=0),
    Y REAL NOT NULL CHECK(Y>=0),
    Width REAL NOT NULL CHECK(Width>0 AND Width<=1.00000006-X),
    Height REAL NOT NULL CHECK(Height>0 AND Height<=1.00000006-Y),
    Confidence REAL NOT NULL CHECK(Confidence BETWEEN 0 AND 1),
    RightEyeX REAL CHECK(RightEyeX BETWEEN 0 AND 1),
    RightEyeY REAL CHECK(RightEyeY BETWEEN 0 AND 1),
    LeftEyeX REAL CHECK(LeftEyeX BETWEEN 0 AND 1),
    LeftEyeY REAL CHECK(LeftEyeY BETWEEN 0 AND 1),
    NoseX REAL CHECK(NoseX BETWEEN 0 AND 1),
    NoseY REAL CHECK(NoseY BETWEEN 0 AND 1),
    RightMouthX REAL CHECK(RightMouthX BETWEEN 0 AND 1),
    RightMouthY REAL CHECK(RightMouthY BETWEEN 0 AND 1),
    LeftMouthX REAL CHECK(LeftMouthX BETWEEN 0 AND 1),
    LeftMouthY REAL CHECK(LeftMouthY BETWEEN 0 AND 1),
    IsIgnored INTEGER NOT NULL DEFAULT 0 CHECK(IsIgnored IN (0,1)),
    CHECK ((RightEyeX IS NULL)+(RightEyeY IS NULL)+(LeftEyeX IS NULL)+(LeftEyeY IS NULL)+
           (NoseX IS NULL)+(NoseY IS NULL)+(RightMouthX IS NULL)+(RightMouthY IS NULL)+
           (LeftMouthX IS NULL)+(LeftMouthY IS NULL) IN (0,10)),
    FOREIGN KEY(DetectionId, PhotographId) REFERENCES Detection(DetectionId, PhotographId) ON DELETE CASCADE,
    UNIQUE(DetectionId, XmpOccurrenceId),
    UNIQUE(DetectionId, SortOrder),
    UNIQUE(FaceOccurrenceId, PhotographId)
) STRICT;
CREATE TABLE FacePortrait (
    FaceOccurrenceId BLOB PRIMARY KEY NOT NULL REFERENCES FaceOccurrence ON DELETE CASCADE,
    Image BLOB NOT NULL CHECK(length(Image) BETWEEN 1 AND 1048576),
    Width INTEGER NOT NULL CHECK(Width BETWEEN 1 AND 256),
    Height INTEGER NOT NULL CHECK(Height BETWEEN 1 AND 256),
    Format TEXT NOT NULL CHECK(Format='PNG'),
    CreatedUtc INTEGER NOT NULL,
    ExtractorVersion TEXT NOT NULL
) STRICT;
CREATE TABLE Person (
    PersonId BLOB PRIMARY KEY NOT NULL CHECK(length(PersonId)=16),
    BirthDate TEXT,
    RepresentativeFaceOccurrenceId BLOB REFERENCES FaceOccurrence ON DELETE RESTRICT,
    Notes TEXT,
    CreatedUtc INTEGER NOT NULL,
    ModifiedUtc INTEGER NOT NULL
) STRICT;
CREATE TABLE PersonName (
    PersonNameId BLOB PRIMARY KEY NOT NULL CHECK(length(PersonNameId)=16),
    PersonId BLOB NOT NULL REFERENCES Person ON DELETE CASCADE,
    FirstName TEXT,
    LastName TEXT,
    DisplayName TEXT NOT NULL CHECK(length(trim(DisplayName))>0),
    NormalizedName TEXT NOT NULL,
    IsPrimary INTEGER NOT NULL CHECK(IsPrimary IN (0,1)),
    NameType INTEGER NOT NULL CHECK(NameType BETWEEN 0 AND 4),
    CreatedUtc INTEGER NOT NULL,
    ValidFrom TEXT,
    ValidTo TEXT,
    CHECK(ValidFrom IS NULL OR ValidTo IS NULL OR ValidFrom<=ValidTo)
) STRICT;
CREATE UNIQUE INDEX UX_PersonName_Primary ON PersonName(PersonId) WHERE IsPrimary=1;
CREATE INDEX IX_PersonName_Person ON PersonName(PersonId);
CREATE INDEX IX_PersonName_Normalized ON PersonName(NormalizedName);
CREATE TABLE PersonAssociation (
    PersonAssociationId BLOB PRIMARY KEY NOT NULL CHECK(length(PersonAssociationId)=16),
    PersonId BLOB NOT NULL REFERENCES Person ON DELETE RESTRICT,
    PhotographId BLOB NOT NULL REFERENCES Photograph(PhotographId) ON DELETE RESTRICT,
    FaceOccurrenceId BLOB,
    Origin INTEGER NOT NULL CHECK(Origin IN (0,1)),
    ConfirmedUtc INTEGER NOT NULL,
    CreatedUtc INTEGER NOT NULL,
    ModifiedUtc INTEGER NOT NULL,
    FOREIGN KEY(FaceOccurrenceId, PhotographId) REFERENCES FaceOccurrence(FaceOccurrenceId, PhotographId) ON DELETE RESTRICT
) STRICT;
CREATE UNIQUE INDEX UX_PersonAssociation_Face ON PersonAssociation(FaceOccurrenceId) WHERE FaceOccurrenceId IS NOT NULL;
CREATE UNIQUE INDEX UX_PersonAssociation_Photograph ON PersonAssociation(PersonId, PhotographId) WHERE FaceOccurrenceId IS NULL;
CREATE INDEX IX_PersonAssociation_Person ON PersonAssociation(PersonId);
CREATE INDEX IX_PersonAssociation_Photograph ON PersonAssociation(PhotographId);
CREATE TRIGGER Person_Representative BEFORE UPDATE OF RepresentativeFaceOccurrenceId ON Person
WHEN NEW.RepresentativeFaceOccurrenceId IS NOT NULL AND NOT EXISTS (
    SELECT 1 FROM PersonAssociation WHERE PersonId=NEW.PersonId AND FaceOccurrenceId=NEW.RepresentativeFaceOccurrenceId)
BEGIN SELECT RAISE(ABORT,'representative occurrence must belong to person'); END;
CREATE TRIGGER Person_RepresentativeInsert BEFORE INSERT ON Person
WHEN NEW.RepresentativeFaceOccurrenceId IS NOT NULL
BEGIN SELECT RAISE(ABORT,'representative occurrence requires an existing confirmed association'); END;
CREATE TRIGGER PersonAssociation_RepresentativeDelete BEFORE DELETE ON PersonAssociation
WHEN EXISTS(SELECT 1 FROM Person WHERE PersonId=OLD.PersonId AND RepresentativeFaceOccurrenceId=OLD.FaceOccurrenceId)
BEGIN SELECT RAISE(ABORT,'clear representative occurrence before dissociating'); END;
CREATE TRIGGER PersonAssociation_RepresentativeUpdate BEFORE UPDATE OF PersonId, FaceOccurrenceId ON PersonAssociation
WHEN (NEW.PersonId<>OLD.PersonId OR NEW.FaceOccurrenceId IS NOT OLD.FaceOccurrenceId)
AND EXISTS(SELECT 1 FROM Person WHERE PersonId=OLD.PersonId AND RepresentativeFaceOccurrenceId=OLD.FaceOccurrenceId)
BEGIN SELECT RAISE(ABORT,'clear representative occurrence before moving association'); END;
CREATE TABLE Keyword (
    KeywordId INTEGER PRIMARY KEY,
    Name TEXT NOT NULL,
    NormalizedName TEXT NOT NULL UNIQUE,
    CreatedUtc INTEGER NOT NULL
) STRICT;
CREATE TABLE PhotographKeyword (
    PhotographId BLOB NOT NULL REFERENCES Photograph(PhotographId) ON DELETE CASCADE,
    KeywordId INTEGER NOT NULL REFERENCES Keyword ON DELETE RESTRICT,
    OriginalName TEXT NOT NULL,
    SortOrder INTEGER NOT NULL CHECK(SortOrder>=0),
    PRIMARY KEY(PhotographId, KeywordId),
    UNIQUE(PhotographId, SortOrder)
) STRICT;
CREATE INDEX IX_PhotographKeyword_Keyword ON PhotographKeyword(KeywordId);
CREATE VIRTUAL TABLE PhotographSearch USING fts5(FileName, Title, Description, Keywords, Persons,
    tokenize='unicode61 remove_diacritics 2');
CREATE TRIGGER Photograph_SearchDelete AFTER DELETE ON Photograph
BEGIN DELETE FROM PhotographSearch WHERE rowid=OLD.PhotographRowId; END;
