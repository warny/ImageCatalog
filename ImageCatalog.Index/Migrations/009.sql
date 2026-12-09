ALTER TABLE RecognitionProvider ADD COLUMN PurgeGeneration INTEGER NOT NULL DEFAULT 0
    CHECK(typeof(PurgeGeneration)='integer' AND PurgeGeneration>=0);
ALTER TABLE RecognitionProvider ADD COLUMN RepresentationDimensions INTEGER
    CHECK(RepresentationDimensions IS NULL OR (typeof(RepresentationDimensions)='integer' AND RepresentationDimensions BETWEEN 1 AND 4096));
ALTER TABLE RecognitionProcessing ADD COLUMN ContentVersion INTEGER
    CHECK(ContentVersion IS NULL OR (typeof(ContentVersion)='integer' AND ContentVersion>0));
ALTER TABLE RecognitionProcessing ADD COLUMN EffectiveOrientation INTEGER
    CHECK(EffectiveOrientation IS NULL OR (typeof(EffectiveOrientation)='integer' AND EffectiveOrientation BETWEEN 1 AND 8));
ALTER TABLE RecognitionProcessing ADD COLUMN Representation BLOB
    CHECK(Representation IS NULL OR (State=1 AND typeof(Representation)='blob' AND length(Representation) BETWEEN 4 AND 16384 AND length(Representation)%4=0));
UPDATE RecognitionProcessing AS r
SET (ContentVersion,EffectiveOrientation) = (
    SELECT p.ContentVersion,coalesce(p.Orientation,1)
    FROM FaceOccurrence o JOIN Photograph p USING(PhotographId)
    WHERE o.FaceOccurrenceId=r.FaceOccurrenceId AND o.DetectionId=p.CurrentDetectionId
        AND p.ContentVerificationPending=0 AND p.Revision=r.PhotographRevision
);
