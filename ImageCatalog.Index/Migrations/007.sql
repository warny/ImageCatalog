CREATE TABLE PersonMerge (
    SourcePersonId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(SourcePersonId)='blob' AND length(SourcePersonId)=16),
    TargetPersonId UUID_BLOB NOT NULL CHECK(typeof(TargetPersonId)='blob' AND length(TargetPersonId)=16),
    MergedUtc INTEGER NOT NULL CHECK(typeof(MergedUtc)='integer'),
    CHECK(SourcePersonId<>TargetPersonId),
    FOREIGN KEY(SourcePersonId) REFERENCES Person(PersonId) ON DELETE RESTRICT,
    FOREIGN KEY(TargetPersonId) REFERENCES Person(PersonId) ON DELETE RESTRICT
) WITHOUT ROWID;
CREATE INDEX IX_PersonMerge_Target ON PersonMerge(TargetPersonId);
CREATE TABLE PersonOperation (
    OperationId UUID_BLOB PRIMARY KEY NOT NULL CHECK(typeof(OperationId)='blob' AND length(OperationId)=16),
    SourcePersonId UUID_BLOB NOT NULL REFERENCES Person(PersonId) ON DELETE RESTRICT CHECK(typeof(SourcePersonId)='blob' AND length(SourcePersonId)=16),
    TargetPersonId UUID_BLOB NOT NULL REFERENCES Person(PersonId) ON DELETE RESTRICT CHECK(typeof(TargetPersonId)='blob' AND length(TargetPersonId)=16),
    Kind INTEGER NOT NULL CHECK(typeof(Kind)='integer' AND Kind IN (0,1)),
    CreatedUtc INTEGER NOT NULL CHECK(typeof(CreatedUtc)='integer'),
    BeforeJson TEXT NOT NULL CHECK(typeof(BeforeJson)='text' AND json_valid(BeforeJson)),
    AfterHash BLOB NOT NULL CHECK(typeof(AfterHash)='blob' AND length(AfterHash)=32),
    UndoneUtc INTEGER CHECK(UndoneUtc IS NULL OR typeof(UndoneUtc)='integer')
);
CREATE INDEX IX_PersonOperation_Source ON PersonOperation(SourcePersonId,CreatedUtc);
CREATE INDEX IX_PersonOperation_Target ON PersonOperation(TargetPersonId,CreatedUtc);
