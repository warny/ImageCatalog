CREATE TABLE PersonLifecycle (
    PersonId UUID_BLOB PRIMARY KEY NOT NULL REFERENCES Person ON DELETE CASCADE CHECK(typeof(PersonId)='blob' AND length(PersonId)=16),
    ChangedUtc INTEGER NOT NULL CHECK(typeof(ChangedUtc)='integer')
) WITHOUT ROWID;
