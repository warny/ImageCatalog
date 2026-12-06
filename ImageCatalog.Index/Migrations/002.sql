ALTER TABLE Photograph ADD COLUMN Revision INTEGER NOT NULL DEFAULT 0 CHECK(Revision>=0);
ALTER TABLE Photograph ADD COLUMN TechnicalState INTEGER NOT NULL DEFAULT 0 CHECK(TechnicalState BETWEEN 0 AND 2);
ALTER TABLE Photograph ADD COLUMN CurrentDetectionDependsOnXmp INTEGER NOT NULL DEFAULT 0 CHECK(CurrentDetectionDependsOnXmp IN (0,1));
UPDATE Photograph SET CurrentDetectionDependsOnXmp=1
WHERE CurrentDetectionId IN (SELECT DetectionId FROM Detection WHERE Origin=1);
