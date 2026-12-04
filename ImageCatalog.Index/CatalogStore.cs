using System.Diagnostics;
using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>Opens short-lived, independently configured SQLite connections for a validated catalog.</summary>
public sealed partial class CatalogStore : IPhotographCatalog
{
    public const int SchemaVersion = 3;
    public const int ApplicationId = 0x494D4341;
    public string Path { get; }
    public Guid CatalogId { get; private set; }
    private long writeTicks;
    private long writes;
    public long WriteCount => Interlocked.Read(ref writes);
    public TimeSpan WriteTime => Stopwatch.GetElapsedTime(0, Interlocked.Read(ref writeTicks));

    /// <summary>Holds the canonical path of a catalog.</summary>
    private CatalogStore(string path) => Path = path;

    /// <summary>Creates a catalog at a previously unused local file path.</summary>
    public static CatalogStore Create(string path, string name = "ImageCatalog")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        path = ValidatePath(path);
        using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            var store = new CatalogStore(path);
            using var db = store.Connect();
            store.CatalogId = Guid.NewGuid();
            if ((string?)Scalar(db, null, "PRAGMA journal_mode=WAL") != "wal")
                throw new InvalidDataException("Le journal WAL du catalogue n’a pas pu être activé.");
            using var tx = db.BeginTransaction();
            ApplyScript(db, tx, 1);
            ApplyScript(db, tx, 2);
            ApplyScript(db, tx, 3);
            Execute(db, tx, $"PRAGMA application_id={ApplicationId}; PRAGMA user_version={SchemaVersion};");
            Execute(db, tx, "INSERT INTO CatalogInfo VALUES($id,1,$name,$version,$utc,$utc)",
                ("$id", Bytes(store.CatalogId)), ("$name", name), ("$version", SchemaVersion), ("$utc", Now()));
            tx.Commit();
            return store;
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    /// <summary>Validates an existing catalog without creating or replacing a file.</summary>
    public static CatalogStore Open(string path, bool integrityCheck = true, bool migrate = true)
    {
        var store = new CatalogStore(ValidatePath(path));
        using var db = store.Connect(readOnly: true);
        if (Long(db, null, "PRAGMA application_id") != ApplicationId)
            throw new InvalidDataException("Ce fichier SQLite n’est pas un catalogue ImageCatalog.");
        var version = Long(db, null, "PRAGMA user_version");
        if (version is < 1 or > SchemaVersion)
            throw new InvalidDataException($"Version du catalogue non prise en charge : {version}.");
        if (Long(db, null, """
            SELECT count(*) FROM sqlite_schema WHERE name IN ('CatalogInfo','StorageRoot','Photograph','Detection',
            'FaceOccurrence','FacePortrait','Person','PersonName','PersonAssociation','Keyword','PhotographKeyword',
            'PhotographSearch') AND type='table'
            """) != 12)
            throw new InvalidDataException("Tables du catalogue incomplètes.");
        if (Scalar(db, null, "SELECT CatalogId FROM CatalogInfo WHERE Singleton=1 AND SchemaVersion=$version",
            ("$version", version)) is not byte[] { Length: 16 } id)
            throw new InvalidDataException("Informations de catalogue incohérentes.");
        _ = Long(db, null, "SELECT count(*) FROM PhotographSearch WHERE PhotographSearch MATCH 'validation'");
        if (integrityCheck || version < SchemaVersion) ValidateIntegrity(db);
        if (version < SchemaVersion)
        {
            if (!migrate) throw new InvalidDataException("Le catalogue doit être ouvert hors simulation pour être migré.");
            db.Close();
            store.Upgrade(Id(id));
        }
        store.CatalogId = Id(id);
        return store;
    }

    /// <summary>Applies an additive migration atomically, retaining data from the draft schema.</summary>
    private void Upgrade(Guid expectedId)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();
        if (Long(db, tx, "PRAGMA application_id") != ApplicationId ||
            Scalar(db, tx, "SELECT CatalogId FROM CatalogInfo WHERE Singleton=1") is not byte[] id || Id(id) != expectedId)
            throw new InvalidDataException("Le catalogue a changé avant sa migration.");
        var version = Long(db, tx, "PRAGMA user_version");
        if (version == SchemaVersion) return;
        if (version is < 1 or > SchemaVersion || Long(db, tx, "SELECT SchemaVersion FROM CatalogInfo") != version)
            throw new InvalidDataException("Version de migration inattendue.");
        for (int next = (int)version + 1; next <= SchemaVersion; next++) ApplyScript(db, tx, next);
        Execute(db, tx, "UPDATE CatalogInfo SET SchemaVersion=$version,ModifiedUtc=$utc",
            ("$version", SchemaVersion), ("$utc", Now()));
        Execute(db, tx, $"PRAGMA user_version={SchemaVersion}");
        tx.Commit();
    }

    /// <summary>Executes an embedded, versioned schema script inside the caller’s transaction.</summary>
    private static void ApplyScript(SqliteConnection db, SqliteTransaction tx, int version)
    {
        using var script = typeof(CatalogStore).Assembly.GetManifestResourceStream($"ImageCatalog.Index.Migrations.{version:D3}.sql")!;
        using var reader = new StreamReader(script);
        string sql = reader.ReadToEnd();
        if (version == 1) Execute(db, tx, sql);
        else
            // Additive migration scripts contain simple statements. Execute each one separately
            // so provider batch iteration cannot leave an error undetected during a transaction.
            foreach (var statement in sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                Execute(db, tx, statement);
    }

    /// <summary>Creates and validates a coherent online backup without overwriting a destination.</summary>
    public void BackupTo(string destination)
    {
        destination = ValidatePath(destination);
        using (File.Open(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            using (var source = Connect(readOnly: true))
            using (var copy = new CatalogStore(destination).Connect())
                source.BackupDatabase(copy);
            if (Open(destination).CatalogId != CatalogId) throw new InvalidDataException("Identifiant de sauvegarde inattendu.");
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
    }

    /// <summary>Opens a validated backup and restores it to a new path.</summary>
    public static CatalogStore Restore(string backup, string destination)
    {
        Open(backup).BackupTo(destination);
        var restored = Open(destination);
        using var db = restored.Connect();
        if ((string?)Scalar(db, null, "PRAGMA journal_mode=WAL") != "wal")
            throw new InvalidDataException("Le journal WAL du catalogue restauré n’a pas pu être activé.");
        return restored;
    }

    /// <summary>Creates a non-pooled connection with bounded waiting and foreign keys enabled.</summary>
    private SqliteConnection Connect(bool readOnly = false)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path, Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Pooling = false, ForeignKeys = true, DefaultTimeout = 3
        }.ToString());
        try
        {
            db.Open();
            if (Long(db, null, "PRAGMA foreign_keys") != 1)
                throw new InvalidDataException("Clés étrangères SQLite indisponibles.");
            if (CatalogId != Guid.Empty &&
                (Long(db, null, "PRAGMA application_id") != ApplicationId ||
                 Long(db, null, "PRAGMA user_version") != SchemaVersion ||
                 Scalar(db, null, "SELECT CatalogId FROM CatalogInfo WHERE Singleton=1") is not byte[] id ||
                 Id(id) != CatalogId))
                throw new InvalidDataException("Le fichier du catalogue a été remplacé ou modifié.");
            if (!readOnly) Execute(db, null, "PRAGMA synchronous=FULL");
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    /// <summary>Checks database pages and all foreign-key relationships.</summary>
    private static void ValidateIntegrity(SqliteConnection db)
    {
        if ((string?)Scalar(db, null, "PRAGMA quick_check") != "ok" ||
            Scalar(db, null, "PRAGMA foreign_key_check") is not null)
            throw new InvalidDataException("Le catalogue SQLite est corrompu ou incohérent.");
    }

    /// <summary>Requires a local file and avoids writing through known linked destinations.</summary>
    private static string ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = System.IO.Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(System.IO.Path.GetPathRoot(path)!).DriveType == DriveType.Network))
            throw new IOException("Le catalogue SQLite actif doit être placé sur un disque local.");
        if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Lien interdit pour un fichier de catalogue SQLite.");
        if (System.IO.Path.GetExtension(path) is not (".sqlite" or ".sqlite3" or ".db"))
            throw new ArgumentException("Extension de catalogue attendue : .sqlite, .sqlite3 ou .db.");
        return path;
    }

    /// <summary>Runs a short write transaction after all external data has been prepared.</summary>
    private T Write<T>(Func<SqliteConnection, SqliteTransaction, T> operation)
    {
        using var db = Connect();
        long started = Stopwatch.GetTimestamp();
        using var tx = db.BeginTransaction();
        var result = operation(db, tx);
        Execute(db, tx, "UPDATE CatalogInfo SET ModifiedUtc=$utc", ("$utc", Now()));
        tx.Commit();
        Interlocked.Add(ref writeTicks, Stopwatch.GetTimestamp() - started);
        Interlocked.Increment(ref writes);
        return result;
    }

    /// <summary>Creates a parameterized command owned by the caller.</summary>
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql,
        IEnumerable<(string Name, object? Value)> parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    /// <summary>Executes a parameterized statement.</summary>
    private static int Execute(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(db, tx, sql, parameters);
        return command.ExecuteNonQuery();
    }

    /// <summary>Reads a single parameterized result.</summary>
    private static object? Scalar(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(db, tx, sql, parameters);
        return command.ExecuteScalar();
    }

    /// <summary>Reads a required SQLite integer.</summary>
    private static long Long(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters) => (long)Scalar(db, tx, sql, parameters)!;

    /// <summary>Encodes an identifier in RFC 9562 network byte order.</summary>
    private static byte[] Bytes(Guid value) => value.ToByteArray(bigEndian: true);

    /// <summary>Decodes a network-order identifier.</summary>
    private static Guid Id(byte[] value) => new(value, bigEndian: true);

    /// <summary>Returns the current UTC .NET tick timestamp.</summary>
    private static long Now() => DateTime.UtcNow.Ticks;
}
