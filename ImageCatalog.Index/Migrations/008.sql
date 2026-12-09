CREATE TABLE RecognitionProvider (
    RecognitionProviderId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(RecognitionProviderId)='blob' AND length(RecognitionProviderId)=16),
    Provider TEXT NOT NULL CHECK(typeof(Provider)='text' AND length(Provider) BETWEEN 1 AND 128
        AND substr(Provider,1,1) GLOB '[A-Za-z0-9]' AND instr(Provider,char(0))=0 AND Provider NOT GLOB '*[^A-Za-z0-9._-]*'),
    ImplementationVersion TEXT NOT NULL CHECK(typeof(ImplementationVersion)='text' AND length(ImplementationVersion) BETWEEN 1 AND 128
        AND substr(ImplementationVersion,1,1) GLOB '[A-Za-z0-9]' AND instr(ImplementationVersion,char(0))=0 AND ImplementationVersion NOT GLOB '*[^A-Za-z0-9._-]*'),
    Model TEXT NOT NULL CHECK(typeof(Model)='text' AND length(Model) BETWEEN 1 AND 128
        AND substr(Model,1,1) GLOB '[A-Za-z0-9]' AND instr(Model,char(0))=0 AND Model NOT GLOB '*[^A-Za-z0-9._-]*'),
    ModelSha256 TEXT NOT NULL CHECK(typeof(ModelSha256)='text' AND length(ModelSha256)=64 AND instr(ModelSha256,char(0))=0 AND ModelSha256 NOT GLOB '*[^0-9a-f]*'),
    ModelBytes INTEGER NOT NULL CHECK(typeof(ModelBytes)='integer' AND ModelBytes BETWEEN 1 AND 2147483591),
    ContractVersion INTEGER NOT NULL CHECK(typeof(ContractVersion)='integer' AND ContractVersion BETWEEN 1 AND 2147483647),
    TechnicalIdentity TEXT NOT NULL UNIQUE CHECK(typeof(TechnicalIdentity)='text'
        AND TechnicalIdentity=Provider||'/'||Model||'@'||ModelSha256||'/implementation='||ImplementationVersion||'/contract='||ContractVersion)
) WITHOUT ROWID;

CREATE TABLE RecognitionProcessing (
    RecognitionProviderId UUID_BLOB NOT NULL REFERENCES RecognitionProvider ON DELETE RESTRICT
        CHECK(typeof(RecognitionProviderId)='blob' AND length(RecognitionProviderId)=16),
    FaceOccurrenceId UUID_BLOB NOT NULL REFERENCES FaceOccurrence ON DELETE CASCADE
        CHECK(typeof(FaceOccurrenceId)='blob' AND length(FaceOccurrenceId)=16),
    RecognitionProcessingVersionId UUID_BLOB NOT NULL CHECK(typeof(RecognitionProcessingVersionId)='blob' AND length(RecognitionProcessingVersionId)=16),
    PhotographRevision INTEGER NOT NULL CHECK(typeof(PhotographRevision)='integer' AND PhotographRevision>=0),
    State INTEGER NOT NULL CHECK(typeof(State)='integer' AND State IN (1,2)),
    Diagnostic INTEGER CHECK(
        (State=1 AND Diagnostic IS NULL) OR (State=2 AND typeof(Diagnostic)='integer' AND Diagnostic BETWEEN 1 AND 3)),
    UpdatedUtc INTEGER NOT NULL CHECK(typeof(UpdatedUtc)='integer' AND UpdatedUtc>0),
    PRIMARY KEY (RecognitionProviderId,FaceOccurrenceId)
) WITHOUT ROWID;
CREATE INDEX IX_RecognitionProcessing_FaceOccurrence ON RecognitionProcessing(FaceOccurrenceId);
