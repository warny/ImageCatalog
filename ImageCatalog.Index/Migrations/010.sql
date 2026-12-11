DROP VIEW ApplicablePersonAssociation;
DROP TRIGGER Person_Representative;
DROP TRIGGER Person_RepresentativeInsert;
DROP TRIGGER PersonAssociation_RepresentativeDelete;
DROP TRIGGER PersonAssociation_RepresentativeUpdate;
ALTER TABLE PersonAssociation RENAME TO PersonAssociationPrevious;
CREATE TABLE PersonAssociation (
    PersonAssociationId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(PersonAssociationId) = 'blob' AND length(PersonAssociationId) = 16),
    PersonId UUID_BLOB NOT NULL REFERENCES Person ON DELETE RESTRICT CHECK(typeof(PersonId) = 'blob' AND length(PersonId) = 16),
    PhotographId UUID_BLOB NOT NULL REFERENCES Photograph(PhotographId) ON DELETE RESTRICT CHECK(typeof(PhotographId) = 'blob' AND length(PhotographId) = 16),
    FaceOccurrenceId UUID_BLOB CHECK(FaceOccurrenceId IS NULL OR (typeof(FaceOccurrenceId) = 'blob' AND length(FaceOccurrenceId) = 16)),
    Origin INTEGER NOT NULL CHECK(Origin IN (0,1,2)) CHECK(typeof(Origin) = 'integer'),
    ConfirmedUtc INTEGER CHECK(typeof(ConfirmedUtc) = 'integer' OR (Origin=2 AND FaceOccurrenceId IS NOT NULL AND ConfirmedUtc IS NULL)),
    CreatedUtc INTEGER NOT NULL CHECK(typeof(CreatedUtc) = 'integer'),
    ModifiedUtc INTEGER NOT NULL CHECK(typeof(ModifiedUtc) = 'integer'),
    ConfirmedContentVersion INTEGER CHECK(ConfirmedContentVersion IS NULL OR (ConfirmedContentVersion>0 AND FaceOccurrenceId IS NULL)) CHECK(ConfirmedContentVersion IS NULL OR (typeof(ConfirmedContentVersion) = 'integer')),
    FOREIGN KEY(FaceOccurrenceId, PhotographId) REFERENCES FaceOccurrence(FaceOccurrenceId, PhotographId) ON DELETE RESTRICT
);
INSERT INTO PersonAssociation SELECT * FROM PersonAssociationPrevious;
DROP TABLE PersonAssociationPrevious;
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
CREATE VIEW ApplicablePersonAssociation AS
SELECT a.PersonAssociationId,a.PersonId,a.PhotographId,a.FaceOccurrenceId
FROM PersonAssociation a JOIN Photograph p USING(PhotographId)
LEFT JOIN FaceOccurrence f ON f.FaceOccurrenceId=a.FaceOccurrenceId
WHERE p.ContentVerificationPending=0
  AND ((a.FaceOccurrenceId IS NULL AND a.ConfirmedContentVersion=p.ContentVersion)
    OR (a.FaceOccurrenceId IS NOT NULL AND f.DetectionId=p.CurrentDetectionId));

CREATE TABLE GroupingEpoch (
    Singleton INTEGER PRIMARY KEY CHECK(Singleton=1),
    Epoch INTEGER NOT NULL CHECK(typeof(Epoch)='integer' AND Epoch>=0)
);
INSERT INTO GroupingEpoch VALUES(1,0);

CREATE TABLE AutomaticAssociationDecision (
    PersonAssociationId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(PersonAssociationId)='blob' AND length(PersonAssociationId)=16),
    RecognitionProviderId UUID_BLOB NOT NULL REFERENCES RecognitionProvider,
    OccurrenceId UUID_BLOB NOT NULL CHECK(typeof(OccurrenceId)='blob' AND length(OccurrenceId)=16),
    OriginalPersonId UUID_BLOB NOT NULL REFERENCES Person,
    ProcessingVersionId UUID_BLOB NOT NULL CHECK(typeof(ProcessingVersionId)='blob' AND length(ProcessingVersionId)=16),
    Policy TEXT NOT NULL CHECK(json_valid(Policy)),
    Kind INTEGER NOT NULL CHECK(Kind BETWEEN 0 AND 2),
    Similarity REAL CHECK((Kind=0 AND Similarity IS NULL) OR (Kind IN (1,2) AND Similarity IS NOT NULL AND Similarity BETWEEN -1 AND 1)),
    Confidence REAL CHECK(Confidence IS NULL OR Confidence BETWEEN 0 AND 100),
    Evidence TEXT NOT NULL CHECK(json_valid(Evidence)),
    EvaluatedUtc INTEGER NOT NULL CHECK(typeof(EvaluatedUtc)='integer')
) WITHOUT ROWID;
CREATE INDEX IX_AutomaticAssociationDecision_Occurrence ON AutomaticAssociationDecision(OccurrenceId);
CREATE TABLE GroupingRejection (
    FaceOccurrenceId UUID_BLOB NOT NULL CHECK(typeof(FaceOccurrenceId)='blob' AND length(FaceOccurrenceId)=16),
    PersonId UUID_BLOB NOT NULL REFERENCES Person,
    CreatedUtc INTEGER NOT NULL CHECK(typeof(CreatedUtc)='integer'),
    PRIMARY KEY(FaceOccurrenceId,PersonId)
) WITHOUT ROWID;
CREATE TABLE GroupingAmbiguity (
    FaceOccurrenceId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(FaceOccurrenceId)='blob' AND length(FaceOccurrenceId)=16),
    RecognitionProviderId UUID_BLOB NOT NULL REFERENCES RecognitionProvider,
    Policy TEXT NOT NULL CHECK(json_valid(Policy)),
    Evidence TEXT NOT NULL CHECK(json_valid(Evidence)),
    EvaluatedUtc INTEGER NOT NULL CHECK(typeof(EvaluatedUtc)='integer')
) WITHOUT ROWID;

CREATE VIEW GroupingAssociationReview AS
SELECT a.PersonAssociationId,a.PersonId,a.FaceOccurrenceId,
    CASE WHEN a.ConfirmedUtc IS NOT NULL THEN 0
         WHEN d.PersonAssociationId IS NULL OR NOT EXISTS(
             SELECT 1 FROM RecognitionProcessing r JOIN RecognitionProvider rp USING(RecognitionProviderId)
             JOIN FaceOccurrence o USING(FaceOccurrenceId) JOIN Photograph p USING(PhotographId)
             WHERE r.RecognitionProviderId=d.RecognitionProviderId AND r.FaceOccurrenceId=a.FaceOccurrenceId
                AND r.RecognitionProcessingVersionId=d.ProcessingVersionId AND r.State=1 AND r.Representation IS NOT NULL
                AND r.ContentVersion=p.ContentVersion AND r.EffectiveOrientation=coalesce(p.Orientation,1)
                AND p.CurrentDetectionId=o.DetectionId AND p.ContentVerificationPending=0 AND p.Availability=0 AND o.IsIgnored=0
                AND rp.PurgeGeneration=json_extract(d.Evidence,'$.Generation')
         ) OR EXISTS(
             SELECT 1 FROM json_each(d.Evidence,'$.References') reference
             WHERE NOT EXISTS(
                 SELECT 1 FROM RecognitionProcessing r JOIN FaceOccurrence o USING(FaceOccurrenceId)
                 JOIN Photograph p USING(PhotographId) JOIN PersonAssociation a2 USING(FaceOccurrenceId)
                 WHERE r.RecognitionProviderId=d.RecognitionProviderId
                     AND lower(hex(r.FaceOccurrenceId))=replace(json_extract(reference.value,'$.Occurrence.FaceOccurrenceId'),'-','')
                     AND lower(hex(r.RecognitionProcessingVersionId))=replace(json_extract(reference.value,'$.Occurrence.ProcessingVersionId'),'-','')
                     AND lower(hex(a2.PersonId))=replace(json_extract(reference.value,'$.Person'),'-','')
                     AND r.State=1 AND r.Representation IS NOT NULL AND r.ContentVersion=p.ContentVersion
                     AND r.EffectiveOrientation=coalesce(p.Orientation,1) AND p.CurrentDetectionId=o.DetectionId
                     AND p.ContentVerificationPending=0 AND p.Availability=0 AND o.IsIgnored=0
             )
         ) THEN 4
         ELSE d.Kind+1 END AS ReviewStatus
FROM PersonAssociation a LEFT JOIN AutomaticAssociationDecision d USING(PersonAssociationId)
WHERE a.FaceOccurrenceId IS NOT NULL;
