ALTER TABLE Photograph ADD COLUMN CurrentDetectionXmpHash BLOB CHECK(length(CurrentDetectionXmpHash)=32);
CREATE TABLE ReplacedDetection (
    PhotographId BLOB NOT NULL REFERENCES Photograph(PhotographId) ON DELETE CASCADE,
    VersionKey BLOB NOT NULL CHECK(length(VersionKey)=32),
    PRIMARY KEY(PhotographId, VersionKey)
) STRICT;
INSERT INTO ReplacedDetection
SELECT d.PhotographId,d.VersionKey FROM Detection d JOIN Photograph p USING(PhotographId)
WHERE p.CurrentDetectionId IS NOT d.DetectionId;
