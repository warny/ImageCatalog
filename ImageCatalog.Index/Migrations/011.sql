CREATE TABLE PersonLifecycle (
    PersonId UUID_BLOB PRIMARY KEY NOT NULL REFERENCES Person ON DELETE RESTRICT CHECK(typeof(PersonId)='blob' AND length(PersonId)=16),
    State INTEGER NOT NULL CHECK(State IN (1,2)),
    ChangedUtc INTEGER NOT NULL CHECK(typeof(ChangedUtc)='integer'),
    PreviousState INTEGER CHECK(PreviousState IN (0,1)),
    BeforeJson TEXT CHECK(json_valid(BeforeJson)),
    BeforeHash BLOB CHECK(typeof(BeforeHash)='blob' AND length(BeforeHash)=32 OR BeforeHash IS NULL),
    CHECK((State=1 AND PreviousState IS NULL AND BeforeJson IS NULL AND BeforeHash IS NULL)
       OR (State=2 AND PreviousState IS NOT NULL AND BeforeJson IS NOT NULL AND BeforeHash IS NOT NULL))
) WITHOUT ROWID;
CREATE INDEX IX_PersonLifecycle_State ON PersonLifecycle(State,PersonId);
