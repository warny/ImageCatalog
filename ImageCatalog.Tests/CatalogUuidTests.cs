using ImageCatalog.Core;
using ImageCatalog.Index;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Tests;

/// <summary>Exercises the v5 DDL directly with hostile storage classes and otherwise valid row data.</summary>
internal static class CatalogUuidTests
{
    /// <summary>Proves that UUID affinity, foreign keys, storage checks and selected layouts are enforced by stock SQLite.</summary>
    internal static void Run(string temp, Action<bool, string> assert)
    {
        var path = Path.Combine(temp, "uuid-types.imc");
        var catalog = CatalogStore.Create(path);
        var root = catalog.GetOrAddRoot(Path.Combine(temp, "uuid-root"));
        var person = catalog.CreatePerson();
        assert(catalog.CatalogId.Version == 7 && root.StorageRootId.Version == 7 && person.Version == 7,
            "New catalog, root and person identifiers are UUIDv7");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true }.ToString());
        db.Open();
        var legacy = Guid.NewGuid().ToByteArray(bigEndian: true);
        var imported = CatalogStore.Create(Path.Combine(temp, "other-uuid.imc")).CatalogId.ToByteArray(bigEndian: true);
        Execute("INSERT INTO Person VALUES($id,NULL,NULL,NULL,0,0)", legacy);
        Execute("INSERT INTO Person VALUES($id,NULL,NULL,NULL,0,0)", imported);
        assert((long?)Execute("SELECT count(*) FROM Person WHERE PersonId IN ($id,$value) AND RepresentativeFaceOccurrenceId IS NULL",
            legacy, imported) == 2, "Historical and external UUIDs round-trip with an optional NULL");
        foreach (object? invalid in (object?[])[new byte[15], new byte[17], Guid.NewGuid().ToString(), 10, .25, null])
            Reject("INSERT INTO Person VALUES($id,NULL,NULL,NULL,0,0)", invalid, null,
                "Mandatory UUIDs reject other storage classes, lengths and null");
        Reject("INSERT INTO Person VALUES($id,NULL,NULL,NULL,0,0)", legacy, null, "UUID primary keys reject duplicates");
        Reject("UPDATE Person SET Notes=$value WHERE PersonId=$id", legacy, new byte[2], "Text columns reject BLOB values");
        Reject("UPDATE Person SET ModifiedUtc=$value WHERE PersonId=$id", legacy, "invalid", "Integer columns reject nonconvertible text");
        Execute("UPDATE Person SET ModifiedUtc=$value WHERE PersonId=$id", legacy, "12");
        assert((string?)Execute("SELECT typeof(ModifiedUtc) FROM Person WHERE PersonId=$id", legacy) == "integer",
            "The CHECK tests SQLite's stored class after affinity conversion");
        var name = Guid.CreateVersion7().ToByteArray(bigEndian: true);
        Reject("INSERT INTO PersonName(PersonNameId,PersonId,DisplayName,NormalizedName,IsPrimary,NameType,CreatedUtc) VALUES($id,$value,'A','a',2,0,0)",
            name, legacy, "Boolean domains are enforced");
        Reject("INSERT INTO PersonName(PersonNameId,PersonId,DisplayName,NormalizedName,IsPrimary,NameType,CreatedUtc) VALUES($id,$value,'A','a',1,0,0)",
            name, new byte[16], "Foreign keys require a matching UUID");
        Execute("INSERT INTO PersonName(PersonNameId,PersonId,DisplayName,NormalizedName,IsPrimary,NameType,CreatedUtc) VALUES($id,$value,'A','a',1,0,0)",
            name, legacy);
        Execute("DELETE FROM Person WHERE PersonId=$id", legacy);
        assert((long?)Execute("SELECT count(*) FROM PersonName WHERE PersonNameId=$id", name) == 0,
            "UUID relations retain cascade behavior");
        var photo = Guid.CreateVersion7().ToByteArray(bigEndian: true);
        Execute("""
            INSERT INTO Photograph(PhotographId,StorageRootId,RelativePath,PathKey,FileName,FileLength,LastWriteUtc,MetadataState,Availability,IndexedUtc)
            VALUES($id,$value,'x.jpg','x.jpg','x.jpg',0,0,0,0,0)
            """, photo, root.StorageRootId.ToByteArray(bigEndian: true));
        Reject("UPDATE Photograph SET ContentHash=$value WHERE PhotographId=$id", photo, new byte[31],
            "Hashes retain their binary length constraint");
        var detection = Guid.CreateVersion7().ToByteArray(bigEndian: true);
        Execute("INSERT INTO Detection VALUES($id,$value,zeroblob(32),NULL,'fixture',0,0,20,20,0,0,1)", detection, photo);
        Reject("""
            INSERT INTO FaceOccurrence(FaceOccurrenceId,DetectionId,PhotographId,SortOrder,X,Y,Width,Height,Confidence)
            SELECT $id,DetectionId,PhotographId,0,1.2,.3,.2,.3,.9 FROM Detection WHERE DetectionId=$value
            """, Guid.CreateVersion7().ToByteArray(bigEndian: true), detection, "Normalized coordinates must stay inside the frame");
        assert((long?)Execute("SELECT wr FROM pragma_table_list WHERE name='Photograph'") == 0 &&
            (long?)Execute("SELECT wr FROM pragma_table_list WHERE name='FacePortrait'") == 0 &&
            (long?)Execute("SELECT wr FROM pragma_table_list WHERE name='Person'") == 1 &&
            (string?)Execute("SELECT type FROM pragma_table_xinfo('Photograph') WHERE name='CurrentDetectionId'") == "UUID_BLOB",
            "The layout retains rowids for FTS and portraits and declares UUID_BLOB for references");
        foreach (var table in (string[])["Detection", "Person", "PhotographKeyword", "ReplacedDetection"])
        {
            assert((long?)Execute($"SELECT wr FROM pragma_table_list WHERE name='{table}'") == 1,
                $"{table} uses its declared primary key as storage key");
            try { Execute($"SELECT rowid FROM {table} LIMIT 1"); assert(false, $"{table} should have no rowid"); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 1) { assert(true, $"{table} has no residual rowid"); }
        }
        Execute("DROP INDEX IX_Photograph_CurrentDetection");
        try { CatalogStore.Open(path); assert(false, "A missing v5 index must be rejected"); }
        catch (InvalidDataException) { assert(true, "A missing v5 index is rejected"); }

        /// <summary>Executes a statement with raw SQLite values and returns its scalar value when present.</summary>
        object? Execute(string sql, object? id = null, object? value = null)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            if (sql.Contains("$id", StringComparison.Ordinal)) command.Parameters.AddWithValue("$id", id ?? DBNull.Value);
            if (sql.Contains("$value", StringComparison.Ordinal)) command.Parameters.AddWithValue("$value", value ?? DBNull.Value);
            return command.ExecuteScalar();
        }

        /// <summary>Requires a SQLite constraint error rather than accepting arbitrary query failures.</summary>
        void Reject(string sql, object? id, object? value, string message)
        {
            try { Execute(sql, id, value); assert(false, message); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { assert(true, message); }
        }
    }
}
