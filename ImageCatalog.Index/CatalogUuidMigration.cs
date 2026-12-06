using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    private const string CreateSearch = """
        CREATE VIRTUAL TABLE PhotographSearch USING fts5(FileName, Title, Description, Keywords, Persons,
            tokenize='unicode61 remove_diacritics 2');
        """;

    /// <summary>Reads the static SQL for a versioned catalog step.</summary>
    private static string MigrationSql(string name)
    {
        using var script = typeof(CatalogStore).Assembly.GetManifestResourceStream($"ImageCatalog.Index.Migrations.{name}.sql")!;
        using var reader = new StreamReader(script);
        return reader.ReadToEnd();
    }

    /// <summary>Rebuilds the relational tables while leaving the FTS5 table and its row identifiers in place.</summary>
    private static void MigrateUuidSchema(SqliteConnection db, SqliteTransaction tx, Guid catalogId)
    {
        long created = Long(db, tx, "SELECT CreatedUtc FROM CatalogInfo WHERE Singleton=1");
        foreach (string table in (string[])["StorageRoot", "Detection", "Keyword"])
        {
            Execute(db, tx, $"CREATE TEMP TABLE Map{table}(OldId INTEGER PRIMARY KEY, NewId BLOB NOT NULL UNIQUE)");
            var keys = new List<long>();
            using (var query = Command(db, tx, $"SELECT {table}Id FROM {table} ORDER BY {table}Id", []))
            using (var rows = query.ExecuteReader())
                while (rows.Read()) keys.Add(rows.GetInt64(0));
            using var insert = Command(db, tx, $"INSERT INTO Map{table} VALUES($old,$new)", [("$old", 0L), ("$new", Array.Empty<byte>())]);
            insert.Prepare();
            foreach (long key in keys)
            {
                insert.Parameters["$old"].Value = key;
                insert.Parameters["$new"].Value = MigratedIdentifier(catalogId, table, key, created);
                insert.ExecuteNonQuery();
            }
        }
        Execute(db, tx, MigrationSql("005-stage"));
        Execute(db, tx, MigrationSql("005"));
        Execute(db, tx, MigrationSql("005-copy"));
        Execute(db, tx, MigrationSql("005-objects"));
    }

    /// <summary>Maps a legacy integer to reproducible UUIDv7 bytes within the original catalog namespace.</summary>
    internal static byte[] MigratedIdentifier(Guid catalogId, string table, long key, long createdTicks)
    {
        // Hash the network-order catalog UUID, a fixed-width signed key, and the ASCII entity name.
        Span<byte> seed = stackalloc byte[48];
        catalogId.TryWriteBytes(seed, bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(seed[16..], key);
        int entityLength = Encoding.ASCII.GetBytes(table, seed[24..]);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(seed[..(24 + entityLength)], hash);
        long unixMilliseconds = (Math.Clamp(createdTicks, DateTime.UnixEpoch.Ticks, DateTime.MaxValue.Ticks) - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;
        BinaryPrimitives.WriteInt64BigEndian(hash, unixMilliseconds << 16 | BinaryPrimitives.ReadUInt16BigEndian(hash[6..]));
        hash[6] = (byte)((hash[6] & 0x0f) | 0x70);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return hash[..16].ToArray();
    }
}
