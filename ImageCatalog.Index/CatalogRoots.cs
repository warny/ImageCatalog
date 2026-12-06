using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Resolves an explicit permanent root or the closest registered ancestor of a scope.</summary>
    public StorageRoot? ResolveRoot(string directory, bool create, string? permanentRoot = null)
    {
        directory = System.IO.Path.GetFullPath(directory);
        if (permanentRoot is not null)
        {
            permanentRoot = System.IO.Path.GetFullPath(permanentRoot);
            if (!ContainsPath(permanentRoot, directory)) throw new ArgumentException("Le dossier traité est hors de sa racine permanente.");
            return create ? GetOrAddRoot(permanentRoot) : FindRoot(permanentRoot);
        }
        return Roots().FirstOrDefault(candidate => ContainsPath(candidate.RootPath, directory)) ??
            (create ? GetOrAddRoot(directory) : null);
    }

    /// <summary>Reads registered paths in deepest-first order, keeping UNC and drive aliases distinct.</summary>
    internal IReadOnlyList<StorageRoot> Roots()
    {
        using var db = Connect(readOnly: true);
        return ReadRoots(db, null);
    }

    /// <summary>Reads the root set inside an optional publication transaction.</summary>
    private static IReadOnlyList<StorageRoot> ReadRoots(SqliteConnection db, SqliteTransaction? tx)
    {
        using var cmd = Command(db, tx, "SELECT StorageRootId,RootPath FROM StorageRoot ORDER BY length(RootPath) DESC,StorageRootId", []);
        using var rows = cmd.ExecuteReader();
        var roots = new List<StorageRoot>();
        while (rows.Read()) roots.Add(new(Id((byte[])rows[0]), rows.GetString(1)));
        return roots;
    }

    /// <summary>Checks path component containment without resolving filesystem aliases.</summary>
    internal static bool ContainsPath(string root, string path)
    {
        string relative = System.IO.Path.GetRelativePath(root, path);
        return !System.IO.Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <summary>Records one completed observation per root and checks it was not relocated.</summary>
    internal void RecordRootAccess(StorageRoot root) =>
        Write((db, tx) => Execute(db, tx, """
            UPDATE StorageRoot SET LastAvailableUtc=max(coalesce(LastAvailableUtc,0),$now)
            WHERE StorageRootId=$root AND PathKey=$key
            """, ("$root", Bytes(root.StorageRootId)), ("$key", PathKey(root.RootPath)), ("$now", Now())));

    /// <summary>Rejects results prepared for a relocated root or a changed photograph row.</summary>
    private static IOException StaleObservation() => new("Observation du catalogue obsolète. Relancer l’indexation.");
}
