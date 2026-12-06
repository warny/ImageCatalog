CREATE INDEX IX_Photograph_Availability ON Photograph(Availability, PhotographRowId);

CREATE INDEX IX_Photograph_CaptureDate ON Photograph(CaptureDate);

CREATE INDEX IX_Photograph_ContentHash ON Photograph(ContentHash) WHERE ContentHash IS NOT NULL;

CREATE UNIQUE INDEX UX_PersonName_Primary ON PersonName(PersonId) WHERE IsPrimary=1;

CREATE INDEX IX_PersonName_Person ON PersonName(PersonId);

CREATE INDEX IX_PersonName_Normalized ON PersonName(NormalizedName);

CREATE UNIQUE INDEX UX_PersonAssociation_Face ON PersonAssociation(FaceOccurrenceId) WHERE FaceOccurrenceId IS NOT NULL;

CREATE UNIQUE INDEX UX_PersonAssociation_Photograph ON PersonAssociation(PersonId, PhotographId) WHERE FaceOccurrenceId IS NULL;

CREATE INDEX IX_PersonAssociation_Person ON PersonAssociation(PersonId);

CREATE INDEX IX_PersonAssociation_Photograph ON PersonAssociation(PhotographId);

CREATE INDEX IX_PhotographKeyword_Keyword ON PhotographKeyword(KeywordId);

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

CREATE TRIGGER Photograph_SearchDelete AFTER DELETE ON Photograph
BEGIN DELETE FROM PhotographSearch WHERE rowid=OLD.PhotographRowId; END;

CREATE VIEW ApplicablePersonAssociation AS
SELECT a.PersonAssociationId,a.PersonId,a.PhotographId,a.FaceOccurrenceId
FROM PersonAssociation a JOIN Photograph p USING(PhotographId)
LEFT JOIN FaceOccurrence f ON f.FaceOccurrenceId=a.FaceOccurrenceId
WHERE p.ContentVerificationPending=0
  AND ((a.FaceOccurrenceId IS NULL AND a.ConfirmedContentVersion=p.ContentVersion)
    OR (a.FaceOccurrenceId IS NOT NULL AND f.DetectionId=p.CurrentDetectionId));

CREATE INDEX IX_Photograph_CurrentDetection ON Photograph(CurrentDetectionId,PhotographId) WHERE CurrentDetectionId IS NOT NULL;

CREATE INDEX IX_Person_Representative ON Person(RepresentativeFaceOccurrenceId) WHERE RepresentativeFaceOccurrenceId IS NOT NULL;

CREATE INDEX IX_FaceOccurrence_Photograph ON FaceOccurrence(PhotographId);
