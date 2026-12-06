CREATE TABLE CatalogInfo (
    CatalogId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(CatalogId) = 'blob' AND length(CatalogId) = 16),
    Singleton INTEGER NOT NULL UNIQUE CHECK(Singleton=1) CHECK(typeof(Singleton) = 'integer'),
    Name TEXT NOT NULL CHECK(length(trim(Name))>0) CHECK(typeof(Name) = 'text'),
    SchemaVersion INTEGER NOT NULL CHECK(SchemaVersion>0) CHECK(typeof(SchemaVersion) = 'integer'),
    CreatedUtc INTEGER NOT NULL CHECK(typeof(CreatedUtc) = 'integer'),
    ModifiedUtc INTEGER NOT NULL CHECK(typeof(ModifiedUtc) = 'integer')
);

CREATE TABLE StorageRoot (
    StorageRootId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(StorageRootId) = 'blob' AND length(StorageRootId) = 16),
    Name TEXT NOT NULL CHECK(typeof(Name) = 'text'),
    RootPath TEXT NOT NULL CHECK(typeof(RootPath) = 'text'),
    PathKey TEXT NOT NULL UNIQUE CHECK(typeof(PathKey) = 'text'),
    LastAvailableUtc INTEGER CHECK(LastAvailableUtc IS NULL OR (typeof(LastAvailableUtc) = 'integer'))
);

CREATE TABLE Photograph (
    PhotographRowId INTEGER PRIMARY KEY AUTOINCREMENT,
    PhotographId UUID_BLOB NOT NULL UNIQUE CHECK(typeof(PhotographId) = 'blob' AND length(PhotographId) = 16),
    StorageRootId UUID_BLOB NOT NULL REFERENCES StorageRoot ON DELETE RESTRICT CHECK(typeof(StorageRootId) = 'blob' AND length(StorageRootId) = 16),
    RelativePath TEXT NOT NULL CHECK(typeof(RelativePath) = 'text'),
    PathKey TEXT NOT NULL CHECK(typeof(PathKey) = 'text'),
    FileName TEXT NOT NULL CHECK(typeof(FileName) = 'text'),
    FileLength INTEGER NOT NULL CHECK(FileLength>=0) CHECK(typeof(FileLength) = 'integer'),
    LastWriteUtc INTEGER NOT NULL CHECK(typeof(LastWriteUtc) = 'integer'),
    ContentHash BLOB CHECK(length(ContentHash)=32) CHECK(ContentHash IS NULL OR (typeof(ContentHash) = 'blob')),
    Width INTEGER CHECK(Width>0) CHECK(Width IS NULL OR (typeof(Width) = 'integer')),
    Height INTEGER CHECK(Height>0) CHECK(Height IS NULL OR (typeof(Height) = 'integer')),
    Orientation INTEGER CHECK(Orientation BETWEEN 1 AND 8) CHECK(Orientation IS NULL OR (typeof(Orientation) = 'integer')),
    CaptureDate TEXT CHECK(CaptureDate IS NULL OR (typeof(CaptureDate) = 'text')),
    Title TEXT CHECK(Title IS NULL OR (typeof(Title) = 'text')),
    Description TEXT CHECK(Description IS NULL OR (typeof(Description) = 'text')),
    DefaultTitle TEXT CHECK(DefaultTitle IS NULL OR (typeof(DefaultTitle) = 'text')),
    DefaultDescription TEXT CHECK(DefaultDescription IS NULL OR (typeof(DefaultDescription) = 'text')),
    TitleLanguage TEXT CHECK(TitleLanguage IS NULL OR (typeof(TitleLanguage) = 'text')),
    DescriptionLanguage TEXT CHECK(DescriptionLanguage IS NULL OR (typeof(DescriptionLanguage) = 'text')),
    XmpRelativePath TEXT CHECK(XmpRelativePath IS NULL OR (typeof(XmpRelativePath) = 'text')),
    XmpFileLength INTEGER CHECK(XmpFileLength>=0) CHECK(XmpFileLength IS NULL OR (typeof(XmpFileLength) = 'integer')),
    XmpLastWriteUtc INTEGER CHECK(XmpLastWriteUtc IS NULL OR (typeof(XmpLastWriteUtc) = 'integer')),
    XmpContentHash BLOB CHECK(length(XmpContentHash)=32) CHECK(XmpContentHash IS NULL OR (typeof(XmpContentHash) = 'blob')),
    MetadataState INTEGER NOT NULL CHECK(MetadataState BETWEEN 0 AND 5) CHECK(typeof(MetadataState) = 'integer'),
    MetadataIndexedUtc INTEGER CHECK(MetadataIndexedUtc IS NULL OR (typeof(MetadataIndexedUtc) = 'integer')),
    Availability INTEGER NOT NULL CHECK(Availability BETWEEN 0 AND 2) CHECK(typeof(Availability) = 'integer'),
    IndexedUtc INTEGER NOT NULL CHECK(typeof(IndexedUtc) = 'integer'),
    CurrentDetectionId UUID_BLOB CHECK(CurrentDetectionId IS NULL OR (typeof(CurrentDetectionId) = 'blob' AND length(CurrentDetectionId) = 16)),
    Revision INTEGER NOT NULL DEFAULT 0 CHECK(Revision>=0) CHECK(typeof(Revision) = 'integer'),
    TechnicalState INTEGER NOT NULL DEFAULT 0 CHECK(TechnicalState BETWEEN 0 AND 2) CHECK(typeof(TechnicalState) = 'integer'),
    CurrentDetectionDependsOnXmp INTEGER NOT NULL DEFAULT 0 CHECK(CurrentDetectionDependsOnXmp IN (0,1)) CHECK(typeof(CurrentDetectionDependsOnXmp) = 'integer'),
    CurrentDetectionXmpHash BLOB CHECK(length(CurrentDetectionXmpHash)=32) CHECK(CurrentDetectionXmpHash IS NULL OR (typeof(CurrentDetectionXmpHash) = 'blob')),
    ContentVersion INTEGER NOT NULL DEFAULT 1 CHECK(ContentVersion>0) CHECK(typeof(ContentVersion) = 'integer'),
    ContentVerificationPending INTEGER NOT NULL DEFAULT 0 CHECK(ContentVerificationPending IN (0,1)) CHECK(typeof(ContentVerificationPending) = 'integer'),
    UNIQUE(StorageRootId, PathKey),
    FOREIGN KEY(CurrentDetectionId, PhotographId) REFERENCES Detection(DetectionId, PhotographId) ON DELETE RESTRICT
);

CREATE TABLE Detection (
    DetectionId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(DetectionId) = 'blob' AND length(DetectionId) = 16),
    PhotographId UUID_BLOB NOT NULL REFERENCES Photograph(PhotographId) ON DELETE RESTRICT CHECK(typeof(PhotographId) = 'blob' AND length(PhotographId) = 16),
    VersionKey BLOB NOT NULL CHECK(length(VersionKey)=32) CHECK(typeof(VersionKey) = 'blob'),
    InferenceVersion UUID_BLOB CHECK(InferenceVersion IS NULL OR (typeof(InferenceVersion) = 'blob' AND length(InferenceVersion) = 16)),
    DetectorIdentity TEXT NOT NULL CHECK(typeof(DetectorIdentity) = 'text'),
    SourceLength INTEGER NOT NULL CHECK(SourceLength>=0) CHECK(typeof(SourceLength) = 'integer'),
    SourceLastWriteUtc INTEGER NOT NULL CHECK(typeof(SourceLastWriteUtc) = 'integer'),
    Width INTEGER NOT NULL CHECK(Width>0) CHECK(typeof(Width) = 'integer'),
    Height INTEGER NOT NULL CHECK(Height>0) CHECK(typeof(Height) = 'integer'),
    CreatedUtc INTEGER NOT NULL CHECK(typeof(CreatedUtc) = 'integer'),
    Origin INTEGER NOT NULL CHECK(Origin IN (0,1)) CHECK(typeof(Origin) = 'integer'),
    OccurrenceCount INTEGER NOT NULL CHECK(OccurrenceCount BETWEEN 0 AND 512) CHECK(typeof(OccurrenceCount) = 'integer'),
    UNIQUE(PhotographId, VersionKey),
    UNIQUE(DetectionId, PhotographId)
) WITHOUT ROWID;

CREATE TABLE FaceOccurrence (
    FaceOccurrenceId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(FaceOccurrenceId) = 'blob' AND length(FaceOccurrenceId) = 16),
    DetectionId UUID_BLOB NOT NULL CHECK(typeof(DetectionId) = 'blob' AND length(DetectionId) = 16),
    PhotographId UUID_BLOB NOT NULL CHECK(typeof(PhotographId) = 'blob' AND length(PhotographId) = 16),
    XmpOccurrenceId TEXT CHECK(length(XmpOccurrenceId) BETWEEN 1 AND 128) CHECK(XmpOccurrenceId IS NULL OR (typeof(XmpOccurrenceId) = 'text')),
    SortOrder INTEGER NOT NULL CHECK(SortOrder>=0) CHECK(typeof(SortOrder) = 'integer'),
    X REAL NOT NULL CHECK(X>=0) CHECK(typeof(X) = 'real'),
    Y REAL NOT NULL CHECK(Y>=0) CHECK(typeof(Y) = 'real'),
    Width REAL NOT NULL CHECK(Width>0 AND Width<=1.00000006-X) CHECK(typeof(Width) = 'real'),
    Height REAL NOT NULL CHECK(Height>0 AND Height<=1.00000006-Y) CHECK(typeof(Height) = 'real'),
    Confidence REAL NOT NULL CHECK(Confidence BETWEEN 0 AND 1) CHECK(typeof(Confidence) = 'real'),
    RightEyeX REAL CHECK(RightEyeX BETWEEN 0 AND 1) CHECK(RightEyeX IS NULL OR (typeof(RightEyeX) = 'real')),
    RightEyeY REAL CHECK(RightEyeY BETWEEN 0 AND 1) CHECK(RightEyeY IS NULL OR (typeof(RightEyeY) = 'real')),
    LeftEyeX REAL CHECK(LeftEyeX BETWEEN 0 AND 1) CHECK(LeftEyeX IS NULL OR (typeof(LeftEyeX) = 'real')),
    LeftEyeY REAL CHECK(LeftEyeY BETWEEN 0 AND 1) CHECK(LeftEyeY IS NULL OR (typeof(LeftEyeY) = 'real')),
    NoseX REAL CHECK(NoseX BETWEEN 0 AND 1) CHECK(NoseX IS NULL OR (typeof(NoseX) = 'real')),
    NoseY REAL CHECK(NoseY BETWEEN 0 AND 1) CHECK(NoseY IS NULL OR (typeof(NoseY) = 'real')),
    RightMouthX REAL CHECK(RightMouthX BETWEEN 0 AND 1) CHECK(RightMouthX IS NULL OR (typeof(RightMouthX) = 'real')),
    RightMouthY REAL CHECK(RightMouthY BETWEEN 0 AND 1) CHECK(RightMouthY IS NULL OR (typeof(RightMouthY) = 'real')),
    LeftMouthX REAL CHECK(LeftMouthX BETWEEN 0 AND 1) CHECK(LeftMouthX IS NULL OR (typeof(LeftMouthX) = 'real')),
    LeftMouthY REAL CHECK(LeftMouthY BETWEEN 0 AND 1) CHECK(LeftMouthY IS NULL OR (typeof(LeftMouthY) = 'real')),
    IsIgnored INTEGER NOT NULL DEFAULT 0 CHECK(IsIgnored IN (0,1)) CHECK(typeof(IsIgnored) = 'integer'),
    CHECK ((RightEyeX IS NULL)+(RightEyeY IS NULL)+(LeftEyeX IS NULL)+(LeftEyeY IS NULL)+
           (NoseX IS NULL)+(NoseY IS NULL)+(RightMouthX IS NULL)+(RightMouthY IS NULL)+
           (LeftMouthX IS NULL)+(LeftMouthY IS NULL) IN (0,10)),
    FOREIGN KEY(DetectionId, PhotographId) REFERENCES Detection(DetectionId, PhotographId) ON DELETE CASCADE,
    UNIQUE(DetectionId, XmpOccurrenceId),
    UNIQUE(DetectionId, SortOrder),
    UNIQUE(FaceOccurrenceId, PhotographId)
);

CREATE TABLE FacePortrait (
    FaceOccurrenceId UUID_BLOB PRIMARY KEY NOT NULL REFERENCES FaceOccurrence ON DELETE CASCADE CHECK(typeof(FaceOccurrenceId) = 'blob' AND length(FaceOccurrenceId) = 16),
    Image BLOB NOT NULL CHECK(length(Image) BETWEEN 1 AND 1048576) CHECK(typeof(Image) = 'blob'),
    Width INTEGER NOT NULL CHECK(Width BETWEEN 1 AND 256) CHECK(typeof(Width) = 'integer'),
    Height INTEGER NOT NULL CHECK(Height BETWEEN 1 AND 256) CHECK(typeof(Height) = 'integer'),
    Format TEXT NOT NULL CHECK(Format='PNG') CHECK(typeof(Format) = 'text'),
    CreatedUtc INTEGER NOT NULL CHECK(typeof(CreatedUtc) = 'integer'),
    ExtractorVersion TEXT NOT NULL CHECK(typeof(ExtractorVersion) = 'text')
);

CREATE TABLE Person (
    PersonId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(PersonId) = 'blob' AND length(PersonId) = 16),
    BirthDate TEXT CHECK(BirthDate IS NULL OR (typeof(BirthDate) = 'text')),
    RepresentativeFaceOccurrenceId UUID_BLOB REFERENCES FaceOccurrence ON DELETE RESTRICT CHECK(RepresentativeFaceOccurrenceId IS NULL OR (typeof(RepresentativeFaceOccurrenceId) = 'blob' AND length(RepresentativeFaceOccurrenceId) = 16)),
    Notes TEXT CHECK(Notes IS NULL OR (typeof(Notes) = 'text')),
    CreatedUtc INTEGER NOT NULL CHECK(typeof(CreatedUtc) = 'integer'),
    ModifiedUtc INTEGER NOT NULL CHECK(typeof(ModifiedUtc) = 'integer')
) WITHOUT ROWID;

CREATE TABLE PersonName (
    PersonNameId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(PersonNameId) = 'blob' AND length(PersonNameId) = 16),
    PersonId UUID_BLOB NOT NULL REFERENCES Person ON DELETE CASCADE CHECK(typeof(PersonId) = 'blob' AND length(PersonId) = 16),
    FirstName TEXT CHECK(FirstName IS NULL OR (typeof(FirstName) = 'text')),
    LastName TEXT CHECK(LastName IS NULL OR (typeof(LastName) = 'text')),
    DisplayName TEXT NOT NULL CHECK(length(trim(DisplayName))>0) CHECK(typeof(DisplayName) = 'text'),
    NormalizedName TEXT NOT NULL CHECK(typeof(NormalizedName) = 'text'),
    IsPrimary INTEGER NOT NULL CHECK(IsPrimary IN (0,1)) CHECK(typeof(IsPrimary) = 'integer'),
    NameType INTEGER NOT NULL CHECK(NameType BETWEEN 0 AND 4) CHECK(typeof(NameType) = 'integer'),
    CreatedUtc INTEGER NOT NULL CHECK(typeof(CreatedUtc) = 'integer'),
    ValidFrom TEXT CHECK(ValidFrom IS NULL OR (typeof(ValidFrom) = 'text')),
    ValidTo TEXT CHECK(ValidTo IS NULL OR (typeof(ValidTo) = 'text')),
    CHECK(ValidFrom IS NULL OR ValidTo IS NULL OR ValidFrom<=ValidTo)
);

CREATE TABLE PersonAssociation (
    PersonAssociationId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(PersonAssociationId) = 'blob' AND length(PersonAssociationId) = 16),
    PersonId UUID_BLOB NOT NULL REFERENCES Person ON DELETE RESTRICT CHECK(typeof(PersonId) = 'blob' AND length(PersonId) = 16),
    PhotographId UUID_BLOB NOT NULL REFERENCES Photograph(PhotographId) ON DELETE RESTRICT CHECK(typeof(PhotographId) = 'blob' AND length(PhotographId) = 16),
    FaceOccurrenceId UUID_BLOB CHECK(FaceOccurrenceId IS NULL OR (typeof(FaceOccurrenceId) = 'blob' AND length(FaceOccurrenceId) = 16)),
    Origin INTEGER NOT NULL CHECK(Origin IN (0,1)) CHECK(typeof(Origin) = 'integer'),
    ConfirmedUtc INTEGER NOT NULL CHECK(typeof(ConfirmedUtc) = 'integer'),
    CreatedUtc INTEGER NOT NULL CHECK(typeof(CreatedUtc) = 'integer'),
    ModifiedUtc INTEGER NOT NULL CHECK(typeof(ModifiedUtc) = 'integer'),
    ConfirmedContentVersion INTEGER CHECK(ConfirmedContentVersion IS NULL OR (ConfirmedContentVersion>0 AND FaceOccurrenceId IS NULL)) CHECK(ConfirmedContentVersion IS NULL OR (typeof(ConfirmedContentVersion) = 'integer')),
    FOREIGN KEY(FaceOccurrenceId, PhotographId) REFERENCES FaceOccurrence(FaceOccurrenceId, PhotographId) ON DELETE RESTRICT
);

CREATE TABLE Keyword (
    KeywordId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(KeywordId) = 'blob' AND length(KeywordId) = 16),
    Name TEXT NOT NULL CHECK(typeof(Name) = 'text'),
    NormalizedName TEXT NOT NULL UNIQUE CHECK(typeof(NormalizedName) = 'text'),
    CreatedUtc INTEGER NOT NULL CHECK(typeof(CreatedUtc) = 'integer')
);

CREATE TABLE PhotographKeyword (
    PhotographId UUID_BLOB NOT NULL REFERENCES Photograph(PhotographId) ON DELETE CASCADE CHECK(typeof(PhotographId) = 'blob' AND length(PhotographId) = 16),
    KeywordId UUID_BLOB NOT NULL REFERENCES Keyword ON DELETE RESTRICT CHECK(typeof(KeywordId) = 'blob' AND length(KeywordId) = 16),
    OriginalName TEXT NOT NULL CHECK(typeof(OriginalName) = 'text'),
    SortOrder INTEGER NOT NULL CHECK(SortOrder>=0) CHECK(typeof(SortOrder) = 'integer'),
    PRIMARY KEY(PhotographId, KeywordId),
    UNIQUE(PhotographId, SortOrder)
) WITHOUT ROWID;

CREATE TABLE ReplacedDetection (
    PhotographId UUID_BLOB NOT NULL REFERENCES Photograph(PhotographId) ON DELETE CASCADE CHECK(typeof(PhotographId) = 'blob' AND length(PhotographId) = 16),
    VersionKey BLOB NOT NULL CHECK(length(VersionKey)=32) CHECK(typeof(VersionKey) = 'blob'),
    PRIMARY KEY(PhotographId, VersionKey)
) WITHOUT ROWID;
