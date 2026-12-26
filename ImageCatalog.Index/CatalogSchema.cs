using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Validates a supported schema version and its identity inside one SQLite snapshot.</summary>
    private static (int Version, Guid CatalogId) ValidateSchema(SqliteConnection db, SqliteTransaction tx)
    {
        if (Long(db, tx, "PRAGMA application_id") != ApplicationId)
            throw new InvalidDataException("Ce fichier SQLite n’est pas un catalogue ImageCatalog.");
        long version = Long(db, tx, "PRAGMA user_version");
        if (version is < 1 or > SchemaVersion)
            throw new InvalidDataException($"Version du catalogue non prise en charge : {version}.");

        if (version == 11 && Long(db, tx, "SELECT count(*) FROM pragma_table_info('PersonLifecycle') WHERE name='State'") != 0)
            throw new InvalidDataException("Catalogue v11 de développement incompatible. Conservez ce fichier et ouvrez une copie de la sauvegarde v10 avec cette version.");
        ValidateSchemaObjects(db, tx, (int)version);
        if (Long(db, tx, "SELECT count(*) FROM CatalogInfo") != 1 ||
            Scalar(db, tx, "SELECT CatalogId FROM CatalogInfo WHERE Singleton=1 AND SchemaVersion=$version",
                ("$version", version)) is not byte[] { Length: 16 } id)
            throw new InvalidDataException("Informations de catalogue incohérentes.");
        try { _ = Long(db, tx, "SELECT count(*) FROM PhotographSearch WHERE PhotographSearch MATCH 'validation'"); }
        catch (SqliteException ex) { throw new InvalidDataException("Index FTS5 incompatible.", ex); }
        return ((int)version, Id(id));
    }

    /// <summary>Holds the declared SQL and SQLite layout reported for a schema version.</summary>
    private sealed record SchemaSnapshot(
        Dictionary<(string Type, string Name), string> Objects,
        Dictionary<string, (string Kind, bool WithoutRowId, bool Strict)> Tables);

    private static readonly Lazy<SchemaSnapshot>[] Schemas = Enumerable.Range(1, SchemaVersion)
        .Select(version => new Lazy<SchemaSnapshot>(() => ReadReferenceSchema(version))).ToArray();

    /// <summary>Uses the bundled scripts as the source of truth for each version, including every SQL constraint.</summary>
    private static SchemaSnapshot ReadReferenceSchema(int version)
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var tx = db.BeginTransaction();
        if (version < 5)
        {
            for (int step = 1; step <= version; step++) ApplyScript(db, tx, step);
        }
        else
        {
            Execute(db, tx, MigrationSql("005"));
            Execute(db, tx, CreateSearch);
            Execute(db, tx, MigrationSql("005-objects"));
            if (version >= 6) ApplyScript(db, tx, 6);
            if (version >= 7) ApplyScript(db, tx, 7);
            if (version >= 8) ApplyScript(db, tx, 8);
            if (version >= 9) ApplyScript(db, tx, 9);
            if (version >= 10) ApplyScript(db, tx, 10);
            if (version >= 11) ApplyScript(db, tx, 11);
            if (version >= 12) ApplyScript(db, tx, 12);
        }
        return ReadSchemaSnapshot(db, tx);
    }

    /// <summary>Reads stock SQLite DDL and layout metadata without consulting any photo data.</summary>
    private static SchemaSnapshot ReadSchemaSnapshot(SqliteConnection db, SqliteTransaction tx)
    {
        var objects = new Dictionary<(string, string), string>();
        using (var command = Command(db, tx, """
            SELECT type,name,sql FROM sqlite_schema WHERE sql IS NOT NULL AND name NOT GLOB 'sqlite_*' AND name NOT GLOB 'PhotographSearch_*'
            """, []))
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                objects[(rows.GetString(0), rows.GetString(1))] = NormalizeDdl(rows.GetString(2));

        var tables = new Dictionary<string, (string, bool, bool)>(StringComparer.Ordinal);
        using (var command = Command(db, tx, """
            SELECT name,type,wr,strict FROM pragma_table_list WHERE schema='main' AND name NOT GLOB 'sqlite_*'
            """, []))
        using (var rows = command.ExecuteReader())
            while (rows.Read()) tables[rows.GetString(0)] = (rows.GetString(1), rows.GetBoolean(2), rows.GetBoolean(3));
        return new(objects, tables);
    }

    /// <summary>Checks exact versioned DDL, covering declared types, checks, indexes, foreign keys, views and triggers.</summary>
    private static void ValidateSchemaObjects(SqliteConnection db, SqliteTransaction tx, int version)
    {
        var expected = Schemas[version - 1].Value;
        var actual = ReadSchemaSnapshot(db, tx);
        foreach (var (structure, sql) in expected.Objects)
            if (!actual.Objects.TryGetValue(structure, out var value) || value != sql)
                throw new InvalidDataException($"Structure du catalogue absente ou incompatible : {structure.Name}.");
        foreach (var (name, layout) in expected.Tables)
            if (!actual.Tables.TryGetValue(name, out var value) || value != layout)
                throw new InvalidDataException($"Organisation de table incompatible : {name}.");
    }

    /// <summary>Normalizes script line endings without changing quoted SQL literals.</summary>
    private static string NormalizeDdl(string sql) => sql.ReplaceLineEndings("\n").Trim();

}
