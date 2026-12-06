ALTER TABLE Photograph ADD COLUMN ContentVersion INTEGER NOT NULL DEFAULT 1 CHECK(ContentVersion>0);
ALTER TABLE Photograph ADD COLUMN ContentVerificationPending INTEGER NOT NULL DEFAULT 0 CHECK(ContentVerificationPending IN (0,1));
ALTER TABLE PersonAssociation ADD COLUMN ConfirmedContentVersion INTEGER CHECK(ConfirmedContentVersion IS NULL OR (ConfirmedContentVersion>0 AND FaceOccurrenceId IS NULL));
UPDATE Photograph SET ContentVerificationPending=1
WHERE Availability=2 AND MetadataState=5 AND ContentHash IS NOT NULL;
CREATE VIEW ApplicablePersonAssociation AS
SELECT a.PersonAssociationId,a.PersonId,a.PhotographId,a.FaceOccurrenceId
FROM PersonAssociation a JOIN Photograph p USING(PhotographId)
LEFT JOIN FaceOccurrence f ON f.FaceOccurrenceId=a.FaceOccurrenceId
WHERE p.ContentVerificationPending=0
  AND ((a.FaceOccurrenceId IS NULL AND a.ConfirmedContentVersion=p.ContentVersion)
    OR (a.FaceOccurrenceId IS NOT NULL AND f.DetectionId=p.CurrentDetectionId));
UPDATE PhotographSearch SET Persons=coalesce((
    SELECT group_concat(n.DisplayName,' ') FROM PersonName n
    WHERE n.PersonId IN (
        SELECT a.PersonId FROM ApplicablePersonAssociation a JOIN Photograph p USING(PhotographId)
        WHERE p.PhotographRowId=PhotographSearch.rowid
    )
),'')
WHERE rowid IN (SELECT p.PhotographRowId FROM Photograph p JOIN PersonAssociation a USING(PhotographId));
