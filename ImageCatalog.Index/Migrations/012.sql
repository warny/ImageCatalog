CREATE TABLE SearchAlbum (
    AlbumId BLOB PRIMARY KEY CHECK(length(AlbumId)=16),
    Name TEXT NOT NULL CHECK(length(trim(Name)) BETWEEN 1 AND 160),
    NameKey TEXT UNIQUE NOT NULL,
    Version INTEGER NOT NULL CHECK(Version>0),
    Revision INTEGER NOT NULL CHECK(Revision>0),
    Definition TEXT NOT NULL CHECK(json_valid(Definition))
) STRICT, WITHOUT ROWID;

CREATE TABLE PhotographFacts (
    PhotographId BLOB PRIMARY KEY REFERENCES Photograph(PhotographId) ON DELETE CASCADE,
    Embedded TEXT NOT NULL CHECK(json_valid(Embedded)),
    Fields TEXT NOT NULL CHECK(json_valid(Fields)),
    HasAnalysis INTEGER CHECK(HasAnalysis IN (0,1)),
    Edited INTEGER CHECK(Edited IN (0,1)),
    Anonymous INTEGER CHECK(Anonymous IN (0,1))
) STRICT, WITHOUT ROWID;
