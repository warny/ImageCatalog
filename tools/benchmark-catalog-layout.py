#!/usr/bin/env python3
"""Compare SQLite layouts using identical UUIDs and deterministic synthetic photos."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import re
import resource
import sqlite3
import tempfile
from time import perf_counter

MIGRATIONS = Path(__file__).resolve().parents[1] / "ImageCatalog.Index" / "Migrations"
CANDIDATES = {"StorageRoot", "Detection", "FaceOccurrence", "Person", "PersonName",
              "PersonAssociation", "Keyword", "PhotographKeyword", "ReplacedDetection"}
PNG = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=")
FTS = """CREATE VIRTUAL TABLE PhotographSearch USING fts5(FileName, Title, Description, Keywords, Persons,
    tokenize='unicode61 remove_diacritics 2');"""


def uid(group, number):
    """Produce the same RFC 9562 UUIDv7 bytes in every layout."""
    return ((1_700_000_000_000 + number).to_bytes(6, "big") + bytes((0x70, group, 0x80))
            + number.to_bytes(7, "big"))


def schema(layout):
    """Derive controlled variants from the migration DDL and preserve domain checks."""
    ddl = (MIGRATIONS / "005.sql").read_text()
    if layout == "D":
        return ddl
    ddl = ddl.replace(") WITHOUT ROWID;", ");")
    if layout == "A":
        ddl = ddl.replace("UUID_BLOB", "BLOB")
        ddl = re.sub(r" CHECK\((?:\w+ IS NULL OR \()?typeof\((\w+)\) = 'blob' AND length\(\1\) = 16\)\)?",
                     r" CHECK(length(\1) = 16)", ddl)
        ddl = re.sub(r" CHECK\((?:\w+ IS NULL OR \()?typeof\(\w+\) = '\w+'\)\)?", "", ddl)
    suffix = " STRICT" if layout == "A" else " WITHOUT ROWID"
    for table in re.finditer(r"CREATE TABLE (\w+) \([\s\S]*?\n\);", ddl):
        if layout == "A" or layout == "C" and table.group(1) in CANDIDATES:
            ddl = ddl.replace(table.group(), table.group()[:-1] + suffix + ";")
    return ddl


def timed(action):
    """Return elapsed milliseconds for a fully consumed operation."""
    start = perf_counter()
    action()
    return round((perf_counter() - start) * 1000, 3)


QUERIES = {
    "primary": "SELECT RelativePath FROM Photograph WHERE PhotographId=?",
    "foreign": "SELECT SortOrder FROM FaceOccurrence WHERE DetectionId=? ORDER BY SortOrder",
    "join": "SELECT p.RelativePath FROM FaceOccurrence f JOIN Detection d USING(DetectionId) "
            "JOIN Photograph p ON p.PhotographId=d.PhotographId WHERE f.FaceOccurrenceId=?",
    "fts": "SELECT rowid FROM PhotographSearch WHERE PhotographSearch MATCH ? LIMIT 25",
    "people": "SELECT n.DisplayName FROM ApplicablePersonAssociation a JOIN PersonName n USING(PersonId) "
              "WHERE a.PhotographId=? AND n.IsPrimary=1",
    "occurrences_by_photo": "SELECT FaceOccurrenceId FROM FaceOccurrence WHERE PhotographId=?",
    "current_reference": "SELECT PhotographId FROM Photograph WHERE CurrentDetectionId=?",
    "representative_reference": "SELECT PersonId FROM Person WHERE RepresentativeFaceOccurrenceId=?",
    "occurrences": "SELECT f.FaceOccurrenceId,f.X,f.Y,b.FaceOccurrenceId IS NOT NULL "
                   "FROM FaceOccurrence f LEFT JOIN FacePortrait b USING(FaceOccurrenceId) "
                   "WHERE f.DetectionId=? ORDER BY f.SortOrder",
}


def run(file, layout, count, rich):
    """Populate one database and measure equivalent statements with fixed transaction settings."""
    db = sqlite3.connect(file)
    db.executescript("PRAGMA page_size=4096; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;"
                     "PRAGMA cache_size=-8192; PRAGMA foreign_keys=ON;" +
                     schema(layout) + FTS + (MIGRATIONS / "005-objects.sql").read_text())
    root = uid(1, 0)
    db.execute("INSERT INTO StorageRoot VALUES(?, 'Photos','/photos','/photos',0)", (root,))
    db.commit()

    def insert_photos():
        """Insert photos, keywords and base FTS rows in one transaction."""
        with db:
            db.execute("INSERT INTO Keyword VALUES(?,'Jardin','jardin',0)", (uid(2, 0),))
            for i in range(count):
                photo = uid(3, i)
                db.execute("INSERT INTO Photograph(PhotographId,StorageRootId,RelativePath,PathKey,"
                           "FileName,FileLength,LastWriteUtc,MetadataState,Availability,IndexedUtc) "
                           "VALUES(?,?,?,?,?,1000,1,1,0,1)", (photo, root, f"{i}.jpg", f"{i}.jpg", f"{i}.jpg"))
                db.execute("INSERT INTO PhotographKeyword VALUES(?,?,'Jardin',0)", (photo, uid(2, 0)))
                db.execute("INSERT INTO PhotographSearch(rowid,FileName,Keywords) VALUES(?,?,'Jardin')", (i + 1, f"{i}.jpg"))

    def features():
        """Import detections, multiple occurrences, PNGs, names and confirmed associations."""
        with db:
            for i in range(rich):
                photo, detection = uid(3, i), uid(4, i)
                db.execute("INSERT INTO Detection VALUES(?,?,?,NULL,'yunet',1000,1,4000,3000,0,0,3)",
                           (detection, photo, hashlib.sha256(detection).digest()))
                historical = uid(9, i)
                db.execute("INSERT INTO Detection VALUES(?,?,?,NULL,'yunet',1000,1,4000,3000,0,0,0)",
                           (historical, photo, hashlib.sha256(historical).digest()))
                db.execute("INSERT INTO ReplacedDetection VALUES(?,?)", (photo, hashlib.sha256(historical).digest()))
                db.execute("UPDATE Photograph SET CurrentDetectionId=? WHERE PhotographId=?", (detection, photo))
                for j in range(3):
                    k = i * 3 + j
                    face, person = uid(5, k), uid(6, k)
                    db.execute("INSERT INTO FaceOccurrence(FaceOccurrenceId,DetectionId,PhotographId,XmpOccurrenceId,"
                               "SortOrder,X,Y,Width,Height,Confidence) VALUES(?,?,?,?,?,.2,.3,.2,.3,.9)",
                               (face, detection, photo, f"occurrence-{k}", j))
                    db.execute("INSERT INTO FacePortrait VALUES(?,?,1,1,'PNG',0,'fixture')", (face, PNG))
                    db.execute("INSERT INTO Person VALUES(?,NULL,NULL,NULL,0,0)", (person,))
                    for alias in (0, 1):
                        name = f"Nom{k}-{alias}"
                        db.execute("INSERT INTO PersonName VALUES(?,?,NULL,NULL,?,?,?,0,0,NULL,NULL)",
                                   (uid(7, 2 * k + alias), person, name, name.lower(), 1 - alias))
                    db.execute("INSERT INTO PersonAssociation VALUES(?,?,?,?,0,0,0,0,NULL)", (uid(8, k), person, photo, face))
                db.execute("UPDATE PhotographSearch SET Persons=? WHERE rowid=?", (f"Nom{i * 3}-0", i + 1))

    def modify():
        """Update a bounded set of photographs through their binary business keys."""
        with db:
            db.executemany("UPDATE Photograph SET Revision=Revision+1 WHERE PhotographId=?",
                           [(uid(3, i),) for i in range(min(count, 1000))])

    measurements = {"insert": timed(insert_photos), "import": timed(features), "update": timed(modify)}
    db.execute("PRAGMA wal_checkpoint(TRUNCATE)").fetchall()
    stats = {"file": file.stat().st_size, "pages": db.execute("PRAGMA page_count").fetchone()[0],
             "free": db.execute("PRAGMA freelist_count").fetchone()[0]}
    try:
        table_names = {r[1] for r in db.execute("PRAGMA table_list")}
        stats["objects"] = {name: {"kind": "table" if name in table_names else "index", "bytes": size}
                            for name, size in db.execute("SELECT name,sum(pgsize) FROM dbstat GROUP BY name")}
    except sqlite3.OperationalError:
        pass

    def copy_layout():
        """Measure copying the populated schema to a fresh target of this layout."""
        target_file = file.with_name("copy.sqlite")
        target = sqlite3.connect(target_file)
        target.executescript("PRAGMA page_size=4096; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;"
                             "PRAGMA cache_size=-8192;" + schema(layout) + FTS)
        target.execute("ATTACH DATABASE ? AS source", (str(file),))
        with target:
            for table, in target.execute("SELECT name FROM main.sqlite_schema WHERE type='table' "
                                         "AND name NOT LIKE 'sqlite_%' AND name NOT LIKE 'PhotographSearch%'").fetchall():
                target.execute(f"INSERT INTO main.{table} SELECT * FROM source.{table}")
            target.execute("INSERT INTO main.PhotographSearch(rowid,FileName,Title,Description,Keywords,Persons) "
                           "SELECT rowid,FileName,Title,Description,Keywords,Persons FROM source.PhotographSearch")
        target.executescript((MIGRATIONS / "005-objects.sql").read_text())
        assert target.execute("PRAGMA foreign_key_check").fetchone() is None
        target.close()
        target_file.unlink()

    measurements["layout_copy"] = timed(copy_layout)
    db.close()
    db = sqlite3.connect(file)
    db.executescript("PRAGMA cache_size=-8192; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;")
    plans = {}
    for name, query in QUERIES.items():
        def sample(i):
            """Bind the matching binary UUID, or the literal FTS query."""
            return ("jardin",) if name == "fts" else (uid({"foreign": 4, "join": 5, "occurrences": 4, "current_reference": 4,
                                                      "representative_reference": 5}.get(name, 3), i),)

        def read():
            """Execute and consume the same sample of 200 requests."""
            for i in range(200):
                db.execute(query, sample(i % max(1, min(rich, count)))).fetchall()

        measurements[name + "_first"] = timed(read)
        measurements[name + "_warm"] = timed(read)
        plans[name] = [r[3] for r in db.execute("EXPLAIN QUERY PLAN " + query, sample(0))]

    def prune():
        """Delete inactive detections through the same referenced-key checks as the catalog."""
        with db:
            db.execute("DELETE FROM Detection WHERE NOT EXISTS (SELECT 1 FROM Photograph p "
                       "WHERE p.CurrentDetectionId=Detection.DetectionId) AND NOT EXISTS ("
                       "SELECT 1 FROM FaceOccurrence f JOIN PersonAssociation a USING(FaceOccurrenceId) "
                       "WHERE f.DetectionId=Detection.DetectionId)")

    measurements["prune"] = timed(prune)
    measurements["unchanged_scan"] = timed(lambda: db.execute(
        "SELECT PhotographId,FileLength,LastWriteUtc,CurrentDetectionId FROM Photograph WHERE StorageRootId=?",
        (root,)).fetchall())
    db.close()
    return {"layout": layout, "photos": count, "rich": rich, "sqlite": sqlite3.sqlite_version,
            "ms": measurements, "size": stats, "plans": plans,
            "process_peak_kib": resource.getrusage(resource.RUSAGE_SELF).ru_maxrss}


def main():
    """Run counter-ordered repetitions with isolated fresh databases."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--layouts", default="ABCD")
    parser.add_argument("--repetitions", type=int, default=3)
    parser.add_argument("--volumes", nargs="+", type=int, default=[100, 500, 5000, 50000])
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="imagecatalog-layout-") as directory:
        for iteration in range(args.repetitions):
            offset = iteration % len(args.layouts)
            layouts = args.layouts[offset:] + args.layouts[:offset]
            for count in args.volumes:
                for layout in layouts:
                    path = Path(directory) / "sample.sqlite"
                    print(json.dumps({"pass": iteration + 1, **run(path, layout, count, min(count, 500))}), flush=True)
                    path.unlink()


if __name__ == "__main__":
    main()
