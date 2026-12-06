INSERT INTO CatalogInfo(
    CatalogId, Singleton, Name, SchemaVersion, CreatedUtc,
    ModifiedUtc)
SELECT
    s.CatalogId, s.Singleton, s.Name, s.SchemaVersion, s.CreatedUtc,
    s.ModifiedUtc
FROM LegacyCatalogInfo s;

INSERT INTO StorageRoot(
    StorageRootId, Name, RootPath, PathKey, LastAvailableUtc)
SELECT
    (SELECT NewId FROM MapStorageRoot WHERE OldId=s.StorageRootId), s.Name, s.RootPath, s.PathKey, s.LastAvailableUtc
FROM LegacyStorageRoot s;

INSERT INTO Photograph(
    PhotographRowId, PhotographId, StorageRootId, RelativePath, PathKey,
    FileName, FileLength, LastWriteUtc, ContentHash, Width,
    Height, Orientation, CaptureDate, Title, Description,
    DefaultTitle, DefaultDescription, TitleLanguage, DescriptionLanguage, XmpRelativePath,
    XmpFileLength, XmpLastWriteUtc, XmpContentHash, MetadataState, MetadataIndexedUtc,
    Availability, IndexedUtc, CurrentDetectionId, Revision, TechnicalState,
    CurrentDetectionDependsOnXmp, CurrentDetectionXmpHash, ContentVersion, ContentVerificationPending)
SELECT
    s.PhotographRowId, s.PhotographId, (SELECT NewId FROM MapStorageRoot WHERE OldId=s.StorageRootId), s.RelativePath, s.PathKey,
    s.FileName, s.FileLength, s.LastWriteUtc, s.ContentHash, s.Width,
    s.Height, s.Orientation, s.CaptureDate, s.Title, s.Description,
    s.DefaultTitle, s.DefaultDescription, s.TitleLanguage, s.DescriptionLanguage, s.XmpRelativePath,
    s.XmpFileLength, s.XmpLastWriteUtc, s.XmpContentHash, s.MetadataState, s.MetadataIndexedUtc,
    s.Availability, s.IndexedUtc, (SELECT NewId FROM MapDetection WHERE OldId=s.CurrentDetectionId), s.Revision, s.TechnicalState,
    s.CurrentDetectionDependsOnXmp, s.CurrentDetectionXmpHash, s.ContentVersion, s.ContentVerificationPending
FROM LegacyPhotograph s;

INSERT INTO Detection(
    DetectionId, PhotographId, VersionKey, InferenceVersion, DetectorIdentity,
    SourceLength, SourceLastWriteUtc, Width, Height, CreatedUtc,
    Origin, OccurrenceCount)
SELECT
    (SELECT NewId FROM MapDetection WHERE OldId=s.DetectionId), s.PhotographId, s.VersionKey, s.InferenceVersion, s.DetectorIdentity,
    s.SourceLength, s.SourceLastWriteUtc, s.Width, s.Height, s.CreatedUtc,
    s.Origin, s.OccurrenceCount
FROM LegacyDetection s;

INSERT INTO FaceOccurrence(
    FaceOccurrenceId, DetectionId, PhotographId, XmpOccurrenceId, SortOrder,
    X, Y, Width, Height, Confidence,
    RightEyeX, RightEyeY, LeftEyeX, LeftEyeY, NoseX,
    NoseY, RightMouthX, RightMouthY, LeftMouthX, LeftMouthY,
    IsIgnored)
SELECT
    s.FaceOccurrenceId, (SELECT NewId FROM MapDetection WHERE OldId=s.DetectionId), s.PhotographId, s.XmpOccurrenceId, s.SortOrder,
    s.X, s.Y, s.Width, s.Height, s.Confidence,
    s.RightEyeX, s.RightEyeY, s.LeftEyeX, s.LeftEyeY, s.NoseX,
    s.NoseY, s.RightMouthX, s.RightMouthY, s.LeftMouthX, s.LeftMouthY,
    s.IsIgnored
FROM LegacyFaceOccurrence s;

INSERT INTO FacePortrait(
    FaceOccurrenceId, Image, Width, Height, Format,
    CreatedUtc, ExtractorVersion)
SELECT
    s.FaceOccurrenceId, s.Image, s.Width, s.Height, s.Format,
    s.CreatedUtc, s.ExtractorVersion
FROM LegacyFacePortrait s;

INSERT INTO Person(
    PersonId, BirthDate, RepresentativeFaceOccurrenceId, Notes, CreatedUtc,
    ModifiedUtc)
SELECT
    s.PersonId, s.BirthDate, s.RepresentativeFaceOccurrenceId, s.Notes, s.CreatedUtc,
    s.ModifiedUtc
FROM LegacyPerson s;

INSERT INTO PersonName(
    PersonNameId, PersonId, FirstName, LastName, DisplayName,
    NormalizedName, IsPrimary, NameType, CreatedUtc, ValidFrom,
    ValidTo)
SELECT
    s.PersonNameId, s.PersonId, s.FirstName, s.LastName, s.DisplayName,
    s.NormalizedName, s.IsPrimary, s.NameType, s.CreatedUtc, s.ValidFrom,
    s.ValidTo
FROM LegacyPersonName s;

INSERT INTO PersonAssociation(
    PersonAssociationId, PersonId, PhotographId, FaceOccurrenceId, Origin,
    ConfirmedUtc, CreatedUtc, ModifiedUtc, ConfirmedContentVersion)
SELECT
    s.PersonAssociationId, s.PersonId, s.PhotographId, s.FaceOccurrenceId, s.Origin,
    s.ConfirmedUtc, s.CreatedUtc, s.ModifiedUtc, s.ConfirmedContentVersion
FROM LegacyPersonAssociation s;

INSERT INTO Keyword(
    KeywordId, Name, NormalizedName, CreatedUtc)
SELECT
    (SELECT NewId FROM MapKeyword WHERE OldId=s.KeywordId), s.Name, s.NormalizedName, s.CreatedUtc
FROM LegacyKeyword s;

INSERT INTO PhotographKeyword(
    PhotographId, KeywordId, OriginalName, SortOrder)
SELECT
    s.PhotographId, (SELECT NewId FROM MapKeyword WHERE OldId=s.KeywordId), s.OriginalName, s.SortOrder
FROM LegacyPhotographKeyword s;

INSERT INTO ReplacedDetection(
    PhotographId, VersionKey)
SELECT
    s.PhotographId, s.VersionKey
FROM LegacyReplacedDetection s;
UPDATE sqlite_sequence SET seq=max(seq,coalesce((SELECT seq FROM sqlite_sequence WHERE name='LegacyPhotograph'),0))
WHERE name='Photograph';
INSERT INTO sqlite_sequence(name,seq)
SELECT 'Photograph',seq FROM sqlite_sequence WHERE name='LegacyPhotograph'
AND NOT EXISTS(SELECT 1 FROM sqlite_sequence WHERE name='Photograph');

DROP TABLE LegacyReplacedDetection;
DROP TABLE LegacyPhotographKeyword;
DROP TABLE LegacyKeyword;
DROP TABLE LegacyPersonAssociation;
DROP TABLE LegacyPersonName;
DROP TABLE LegacyPerson;
DROP TABLE LegacyFacePortrait;
DROP TABLE LegacyFaceOccurrence;
DROP TABLE LegacyDetection;
DROP TABLE LegacyPhotograph;
DROP TABLE LegacyStorageRoot;
DROP TABLE LegacyCatalogInfo;
