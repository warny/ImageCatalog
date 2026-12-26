using System.Diagnostics;
using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>Opens short-lived, independently configured SQLite connections for a validated catalog.</summary>
public sealed partial class CatalogStore : IPhotographCatalog
{
    public const int SchemaVersion = 12;
    public const string FileExtension = ".imc";
    public const int ApplicationId = 0x494D4341;
    public string Path { get; }
    public Guid CatalogId { get; private set; }
    public int CatalogPrefix => identifiers.Prefix;
    private CatalogIdGenerator identifiers = null!;
    public event Action<string?>? FaceRegionsChanged;

    /// <summary>Reports a committed change to the current geometry or its dependencies.</summary>
    internal void NotifyFaceRegionsChanged(string? path)
    {
        FaceRegionsChanged?.Invoke(path);
        NotifyPeopleChanged(new(CatalogPeopleChangeKind.Detection, [], [], [], path));
    }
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
        path = ValidatePath(path, newFile: true);
        using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            var store = new CatalogStore(path);
            using var db = store.Connect();
            store.identifiers = CatalogIdGenerator.Random();
            store.CatalogId = store.identifiers.Next();
            if ((string?)Scalar(db, null, "PRAGMA journal_mode=WAL") != "wal")
                throw new InvalidDataException("Le journal WAL du catalogue n’a pas pu être activé.");
            using var tx = db.BeginTransaction();
            Execute(db, tx, MigrationSql("005"));
            Execute(db, tx, CreateSearch);
            Execute(db, tx, MigrationSql("005-objects"));
            ApplyScript(db, tx, 6);
            ApplyScript(db, tx, 7);
            ApplyScript(db, tx, 8);
            ApplyScript(db, tx, 9);
            ApplyScript(db, tx, 10);
            ApplyScript(db, tx, 11);
            ApplyScript(db, tx, 12);
            Execute(db, tx, $"PRAGMA application_id={ApplicationId}; PRAGMA user_version={SchemaVersion};");
            Execute(db, tx, "INSERT INTO CatalogInfo VALUES($id,1,$name,$version,$utc,$utc,$prefix)",
                ("$id", Bytes(store.CatalogId)), ("$name", name), ("$version", SchemaVersion), ("$utc", Now()), ("$prefix", store.CatalogPrefix));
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
    public static CatalogStore Open(string path, bool integrityCheck = true, bool migrate = true) =>
        Open(path, integrityCheck, migrate, migrationBackupId: null);

    /// <summary>Opens a catalog with an optional fixed backup identifier for migration tests.</summary>
    internal static CatalogStore Open(string path, bool integrityCheck, bool migrate, Guid? migrationBackupId)
    {
        var store = new CatalogStore(ValidatePath(path));
        using var db = store.Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        var (version, id) = ValidateSchema(db, tx);
        if (integrityCheck || version < SchemaVersion) ValidateIntegrity(db, tx);
        int? prefix = version >= 6 ? ReadPrefix(db, tx) : null;
        tx.Commit();
        if (version < SchemaVersion)
        {
            if (!migrate) throw new InvalidDataException("Le catalogue doit être ouvert hors simulation pour être migré.");
            db.Close();
            prefix = store.Upgrade(id, migrationBackupId);
        }
        store.identifiers = new(prefix!.Value);
        store.CatalogId = id;
        return store;
    }

    /// <summary>Applies an additive migration atomically, retaining data from the draft schema.</summary>
    private int Upgrade(Guid expectedId, Guid? migrationBackupId)
    {
        using var db = Connect();
        // Rebuild mutually referencing tables with FK actions disabled on this private connection.
        // Foreign keys are checked against both schemas in the same transaction before committing.
        Execute(db, null, "PRAGMA foreign_keys=OFF");
        using var tx = db.BeginTransaction();
        var (version, id) = ValidateSchema(db, tx);
        if (id != expectedId) throw new InvalidDataException("Le catalogue a changé avant sa migration.");
        ValidateIntegrity(db, tx);
        if (version == SchemaVersion) return ReadPrefix(db, tx);
        // BEGIN IMMEDIATE already holds the writer slot; the backup connection reads the exact
        // committed state this transaction is about to migrate, including committed WAL pages.
        BackupBeforeMigration(version, id, migrationBackupId ?? Guid.NewGuid());
        for (int next = version + 1; next <= 4; next++) ApplyScript(db, tx, next);
        Execute(db, tx, "UPDATE CatalogInfo SET SchemaVersion=$version,ModifiedUtc=$utc",
            ("$version", SchemaVersion), ("$utc", Now()));
        if (version < 5) MigrateUuidSchema(db, tx, id);
        if (version < 6)
        {
            ApplyScript(db, tx, 6);
            Execute(db, tx, "UPDATE CatalogInfo SET CatalogPrefix=$prefix WHERE Singleton=1",
                ("$prefix", CatalogIdGenerator.HistoricalPrefix(id)));
        }
        if (version < 7) ApplyScript(db, tx, 7);
        if (version < 8) ApplyScript(db, tx, 8);
        if (version < 9) ApplyScript(db, tx, 9);
        if (version < 10) ApplyScript(db, tx, 10);
        if (version < 11) ApplyScript(db, tx, 11);
        if (version < 12)
        {
            ApplyScript(db, tx, 12);
            foreach (var row in ReadRows(db, tx, "SELECT PersonId FROM PersonLifecycle", []))
                RefreshPersonSearch(db, tx, Id(row[0].Blob!));
        }
        Execute(db, tx, $"PRAGMA user_version={SchemaVersion}");
        if (ValidateSchema(db, tx) != (SchemaVersion, expectedId))
            throw new InvalidDataException("Informations de catalogue incohérentes après migration.");
        ValidateIntegrity(db, tx);
        var prefix = ReadPrefix(db, tx);
        tx.Commit();
        return prefix;
    }

    /// <summary>Reads and validates the permanent prefix in the caller's snapshot.</summary>
    private static int ReadPrefix(SqliteConnection db, SqliteTransaction? tx) =>
        Scalar(db, tx, "SELECT CatalogPrefix FROM CatalogInfo WHERE Singleton=1") is long prefix
            && prefix is >= 0 and <= CatalogIdGenerator.MaximumPrefix
            ? (int)prefix : throw new InvalidDataException("Préfixe de catalogue invalide.");

    /// <summary>Preserves the original schema with SQLite online backup before applying structural changes.</summary>
    private void BackupBeforeMigration(int version, Guid expectedId, Guid backupId)
    {
        var path = Path + $".avant-v{version}-{backupId:N}.sqlite";
        using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            var backup = new CatalogStore(path);
            using (var source = Connect(readOnly: true))
            using (var destination = backup.Connect())
                source.BackupDatabase(destination);
            using var check = backup.Connect(readOnly: true);
            using var snapshot = check.BeginTransaction(deferred: true);
            if (ValidateSchema(check, snapshot) != (version, expectedId))
                throw new InvalidDataException("La sauvegarde préalable ne correspond pas au catalogue historique.");
            ValidateIntegrity(check, snapshot);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    /// <summary>Executes an embedded, versioned schema script inside the caller’s transaction.</summary>
    private static void ApplyScript(SqliteConnection db, SqliteTransaction tx, int version)
    {
        string sql = MigrationSql($"{version:D3}");
        if (version == 10)
        {
            Execute(db, tx, sql);
            // These are static schema identifiers. Each trigger participates in its writer's transaction.
            foreach (string table in (string[])["Photograph", "FaceOccurrence", "RecognitionProcessing", "RecognitionProvider",
                "PersonAssociation", "PersonMerge", "GroupingRejection", "AutomaticAssociationDecision", "GroupingAmbiguity"])
                foreach (string operation in (string[])["INSERT", "UPDATE", "DELETE"])
                    Execute(db, tx, $"CREATE TRIGGER GroupingEpoch_{table}_{operation} AFTER {operation} ON {table} " +
                        "BEGIN UPDATE GroupingEpoch SET Epoch=Epoch+1 WHERE Singleton=1; END");
        }
        else if (version == 1) Execute(db, tx, sql);
        else
            // Additive migration scripts contain simple statements. Execute each one separately
            // so provider batch iteration cannot leave an error undetected during a transaction.
            foreach (var statement in sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                Execute(db, tx, statement);
    }

    /// <summary>Creates and validates a coherent online backup without overwriting a destination.</summary>
    public void BackupTo(string destination)
    {
        destination = ValidatePath(destination, newFile: true);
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
        destination = ValidatePath(destination, newFile: true);
        var source = new CatalogStore(ValidatePath(backup));
        using (File.Open(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            using (var original = source.Connect(readOnly: true))
            using (var copy = new CatalogStore(destination).Connect())
                original.BackupDatabase(copy);
            var restored = Open(destination);
            using var db = restored.Connect();
            if ((string?)Scalar(db, null, "PRAGMA journal_mode=WAL") != "wal")
                throw new InvalidDataException("Le journal WAL du catalogue restauré n’a pas pu être activé.");
            return restored;
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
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
            db.CreateFunction<string, string, byte[], byte[], byte[], byte[], long, double?, string, bool>(
                "ValidDecision", ValidDecision, isDeterministic: true);
            if (Long(db, null, "PRAGMA foreign_keys") != 1)
                throw new InvalidDataException("Clés étrangères SQLite indisponibles.");
            if (CatalogId != Guid.Empty &&
                (Long(db, null, "PRAGMA application_id") != ApplicationId ||
                 Long(db, null, "PRAGMA user_version") != SchemaVersion ||
                 Scalar(db, null, "SELECT CatalogId FROM CatalogInfo WHERE Singleton=1") is not byte[] id ||
                 Id(id) != CatalogId || ReadPrefix(db, null) != CatalogPrefix))
                throw new InvalidDataException("Le fichier du catalogue a été remplacé ou modifié.");
            if (!readOnly) Execute(db, null, "PRAGMA synchronous=FULL");
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    /// <summary>Checks database pages and all foreign-key relationships.</summary>
    private static void ValidateIntegrity(SqliteConnection db, SqliteTransaction tx)
    {
        if ((string?)Scalar(db, tx, "PRAGMA quick_check") != "ok" ||
            Scalar(db, tx, "PRAGMA foreign_key_check") is not null)
            throw new InvalidDataException("Le catalogue SQLite est corrompu ou incohérent.");
    }

    /// <summary>Requires a local file and avoids writing through known linked destinations.</summary>
    private static string ValidatePath(string path, bool newFile = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = System.IO.Path.GetFullPath(path);
        if (newFile && !System.IO.Path.HasExtension(path)) path += FileExtension;
        if (OperatingSystem.IsWindows() && (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(System.IO.Path.GetPathRoot(path)!).DriveType == DriveType.Network))
            throw new IOException("Le catalogue SQLite actif doit être placé sur un disque local.");
        if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Lien interdit pour un fichier de catalogue SQLite.");
        if (System.IO.Path.GetExtension(path).ToLowerInvariant() is not (FileExtension or ".sqlite" or ".sqlite3" or ".db"))
            throw new ArgumentException("Extension de catalogue attendue : .imc (ou .sqlite, .sqlite3, .db pour un ancien catalogue).");
        return path;
    }

    /// <summary>Runs a short write transaction after all external data has been prepared.</summary>
    private T Write<T>(Func<SqliteConnection, SqliteTransaction, T> operation,
        CancellationToken token = default, Func<T, bool>? changed = null)
    {
        using var db = Connect();
        long started = Stopwatch.GetTimestamp();
        using var tx = db.BeginTransaction();
        token.ThrowIfCancellationRequested();
        var result = operation(db, tx);
        token.ThrowIfCancellationRequested();
        if (changed is not null && !changed(result)) return result;
        Execute(db, tx, "UPDATE CatalogInfo SET ModifiedUtc=$utc", ("$utc", Now()));
        token.ThrowIfCancellationRequested();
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
