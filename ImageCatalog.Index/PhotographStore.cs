using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>A logical root whose path can be explicitly relocated without changing image identities.</summary>
public sealed record StorageRoot(long StorageRootId, string RootPath);

/// <summary>Technical state used for incremental comparison.</summary>
internal sealed record IndexedSource(Guid PhotographId, SourceStamp Stamp, string? XmpPath, SourceStamp? XmpStamp,
    CatalogMetadataState MetadataState, PhotographAvailability Availability, long? CurrentDetectionId);

/// <summary>Displays independent original and companion observations prepared outside the database.</summary>
internal sealed record PhotographUpdate(SourceStamp Stamp, CatalogMetadataState MetadataState, string? CompanionPath,
    SourceStamp? CompanionStamp, byte[]? XmpHash, string? Title, string? Description, string? DefaultTitle,
    string? DefaultDescription, string? TitleLanguage, string? DescriptionLanguage, IReadOnlyList<string> Keywords,
    string? CaptureDate, int? Orientation, byte[]? MatchingDetectionVersion);

public sealed partial class CatalogStore
{
    /// <summary>Gets or registers an explicit root without equating UNC and drive aliases.</summary>
    public StorageRoot GetOrAddRoot(string path)
    {
        path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        var key = PathKey(path);
        using (var db = Connect(readOnly: true))
            if (Scalar(db, null, "SELECT StorageRootId FROM StorageRoot WHERE PathKey=$key", ("$key", key)) is long existing)
                return new(existing, path);
        return Write((db, tx) =>
        {
            Execute(db, tx, "INSERT INTO StorageRoot(Name,RootPath,PathKey) VALUES($path,$path,$key) ON CONFLICT(PathKey) DO NOTHING",
                ("$path", path), ("$key", key));
            return new StorageRoot(Long(db, tx, "SELECT StorageRootId FROM StorageRoot WHERE PathKey=$key", ("$key", key)), path);
        });
    }

    /// <summary>Looks up a root without changing the catalog, including in simulations.</summary>
    public StorageRoot? FindRoot(string path)
    {
        path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        using var db = Connect(readOnly: true);
        return Scalar(db, null, "SELECT StorageRootId FROM StorageRoot WHERE PathKey=$key",
            ("$key", PathKey(path))) is long id ? new(id, path) : null;
    }

    /// <summary>Changes the absolute path while leaving relative paths and identifiers intact.</summary>
    public void RelocateRoot(long storageRootId, string newPath)
    {
        newPath = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(newPath));
        Write((db, tx) =>
        {
            if (Execute(db, tx, "UPDATE StorageRoot SET RootPath=$path,PathKey=$key,LastAvailableUtc=NULL WHERE StorageRootId=$root",
                ("$path", newPath), ("$key", PathKey(newPath)), ("$root", storageRootId)) != 1)
                throw new InvalidOperationException("Racine inconnue.");
            Execute(db, tx, "UPDATE Photograph SET Availability=2 WHERE StorageRootId=$root", ("$root", storageRootId));
            return true;
        });
    }

    /// <summary>Records a user-confirmed move without merging copies or guessing from file dates.</summary>
    public void MovePhotograph(Guid photographId, StorageRoot newRoot, string newRelativePath)
    {
        newRelativePath = RelativePath(newRoot, System.IO.Path.Combine(newRoot.RootPath, newRelativePath));
        Write((db, tx) =>
        {
            if (Execute(db, tx, """
                UPDATE Photograph SET StorageRootId=$root,RelativePath=$relative,PathKey=$key,FileName=$name,Availability=2,
                    XmpRelativePath=NULL,XmpFileLength=NULL,XmpLastWriteUtc=NULL,XmpContentHash=NULL,MetadataState=5,CurrentDetectionId=NULL
                WHERE PhotographId=$id
                """, ("$root", newRoot.StorageRootId), ("$relative", newRelativePath), ("$key", PathKey(newRelativePath)),
                ("$name", System.IO.Path.GetFileName(newRelativePath)), ("$id", Bytes(photographId))) != 1)
                throw new InvalidOperationException("Photographie inconnue.");
            RefreshSearch(db, tx, photographId);
            return true;
        });
    }

    /// <summary>Records observed availability without deleting metadata, associations or portraits.</summary>
    public void SetAvailability(Guid photographId, PhotographAvailability availability) =>
        Write((db, tx) => Execute(db, tx, "UPDATE Photograph SET Availability=$status WHERE PhotographId=$id AND Availability<>$status",
            ("$status", (int)availability), ("$id", Bytes(photographId))));

    /// <summary>Finds existing comparison data using the platform's filename conventions.</summary>
    internal IndexedSource? Find(StorageRoot root, string relative)
    {
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, """
            SELECT PhotographId,FileLength,LastWriteUtc,XmpRelativePath,XmpFileLength,XmpLastWriteUtc,MetadataState,Availability,CurrentDetectionId
            FROM Photograph WHERE StorageRootId=$root AND PathKey=$key
            """, [("$root", root.StorageRootId), ("$key", PathKey(relative))]);
        using var row = cmd.ExecuteReader();
        return !row.Read() ? null : new(Id((byte[])row[0]), new(row.GetInt64(1), row.GetInt64(2)),
            Text(row, 3), row.IsDBNull(4) ? null : new(row.GetInt64(4), row.GetInt64(5)),
            (CatalogMetadataState)row.GetInt32(6), (PhotographAvailability)row.GetInt32(7), Integer(row, 8));
    }

    /// <summary>Writes prepared metadata and refreshes the text index atomically.</summary>
    internal Guid SavePhotograph(StorageRoot root, string relative, PhotographUpdate data)
    {
        return Write((db, tx) =>
        {
            byte[] generated = Bytes(Guid.NewGuid());
            var key = PathKey(relative);
            bool authoritative = data.MetadataState is CatalogMetadataState.Valid or CatalogMetadataState.Absent;
            var id = Id((byte[])Scalar(db, tx, """
                INSERT INTO Photograph(PhotographId,StorageRootId,RelativePath,PathKey,FileName,FileLength,LastWriteUtc,
                    Availability,MetadataState,IndexedUtc,Orientation,CaptureDate)
                VALUES($id,$root,$relative,$key,$name,$length,$stamp,0,$state,$utc,$orientation,$capture)
                ON CONFLICT(StorageRootId,PathKey) DO UPDATE SET
                    RelativePath=excluded.RelativePath, FileName=excluded.FileName, Availability=0,
                    CurrentDetectionId=CASE WHEN FileLength=excluded.FileLength AND LastWriteUtc=excluded.LastWriteUtc
                        THEN CurrentDetectionId ELSE NULL END,
                    ContentHash=CASE WHEN FileLength=excluded.FileLength AND LastWriteUtc=excluded.LastWriteUtc
                        THEN ContentHash ELSE NULL END,
                    Width=CASE WHEN FileLength=excluded.FileLength AND LastWriteUtc=excluded.LastWriteUtc THEN Width END,
                    Height=CASE WHEN FileLength=excluded.FileLength AND LastWriteUtc=excluded.LastWriteUtc THEN Height END,
                    FileLength=excluded.FileLength, LastWriteUtc=excluded.LastWriteUtc, IndexedUtc=excluded.IndexedUtc,
                    MetadataState=excluded.MetadataState, Orientation=coalesce(excluded.Orientation,Orientation),
                    CaptureDate=coalesce(excluded.CaptureDate,CaptureDate)
                RETURNING PhotographId
                """, ("$id", generated), ("$root", root.StorageRootId), ("$relative", relative), ("$key", key),
                ("$name", System.IO.Path.GetFileName(relative)), ("$length", data.Stamp.Length), ("$stamp", data.Stamp.ModifiedTicks),
                ("$state", (int)data.MetadataState), ("$orientation", data.Orientation), ("$capture", data.CaptureDate), ("$utc", Now()))!);
            var idBytes = Bytes(id);
            if (authoritative)
            {
                Execute(db, tx, """
                    UPDATE Photograph SET Title=$title,Description=$description,DefaultTitle=$defaultTitle,DefaultDescription=$defaultDescription,
                        TitleLanguage=$titleLanguage,DescriptionLanguage=$descriptionLanguage,XmpRelativePath=$xmp,XmpFileLength=$length,
                        XmpLastWriteUtc=$stamp,XmpContentHash=$hash,MetadataIndexedUtc=$utc,
                        CurrentDetectionId=CASE WHEN CurrentDetectionId IN (SELECT DetectionId FROM Detection WHERE Origin=1)
                            AND XmpContentHash IS NOT $hash AND NOT EXISTS
                            (SELECT 1 FROM Detection WHERE DetectionId=CurrentDetectionId AND VersionKey=$matching)
                            THEN NULL ELSE CurrentDetectionId END
                    WHERE PhotographId=$id
                    """, ("$title", data.Title), ("$description", data.Description), ("$defaultTitle", data.DefaultTitle),
                    ("$defaultDescription", data.DefaultDescription), ("$titleLanguage", data.TitleLanguage),
                    ("$descriptionLanguage", data.DescriptionLanguage), ("$xmp", data.CompanionPath),
                    ("$length", data.CompanionStamp?.Length), ("$stamp", data.CompanionStamp?.ModifiedTicks),
                    ("$hash", data.XmpHash), ("$matching", data.MatchingDetectionVersion), ("$utc", Now()), ("$id", idBytes));
                ReplaceKeywords(db, tx, idBytes, data.Keywords);
            }
            else Execute(db, tx, """
                UPDATE Photograph SET CurrentDetectionId=NULL
                WHERE PhotographId=$id AND CurrentDetectionId IN (SELECT DetectionId FROM Detection WHERE Origin=1)
                """, ("$id", idBytes));
            Execute(db, tx, "UPDATE StorageRoot SET LastAvailableUtc=$now WHERE StorageRootId=$id AND LastAvailableUtc IS NULL",
                ("$now", Now()), ("$id", root.StorageRootId));
            RefreshSearch(db, tx, id);
            return id;
        });
    }

    /// <summary>Updates ordered keyword links while retaining each photograph's spelling.</summary>
    private static void ReplaceKeywords(SqliteConnection db, SqliteTransaction tx, byte[] id, IReadOnlyList<string> keywords)
    {
        Execute(db, tx, "DELETE FROM PhotographKeyword WHERE PhotographId=$id", ("$id", id));
        int position = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in keywords)
        {
            var key = KeywordKey(name);
            if (key.Length == 0 || !seen.Add(key)) continue;
            Execute(db, tx, """
                INSERT INTO Keyword(Name,NormalizedName,CreatedUtc) VALUES($name,$key,$utc)
                ON CONFLICT(NormalizedName) DO NOTHING
                """, ("$name", name), ("$key", key), ("$utc", Now()));
            Execute(db, tx, """
                INSERT INTO PhotographKeyword SELECT $id,KeywordId,$name,$position FROM Keyword WHERE NormalizedName=$key
                """, ("$id", id), ("$name", name), ("$key", key), ("$position", position++));
        }
    }

    /// <summary>Computes a strong hash only when explicitly requested and retains it if the indexed source is unchanged.</summary>
    public async Task<byte[]> HashOriginalAsync(StorageRoot root, string path, CancellationToken token)
    {
        var relative = RelativePath(root, path);
        var previous = Find(root, relative) ?? throw new InvalidOperationException("Photographie non indexée.");
        if (SourceStamp.Read(path) != previous.Stamp) throw new IOException("Original modifié depuis l’indexation.");
        await using var input = File.OpenRead(path);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(input, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (SourceStamp.Read(path) != previous.Stamp) throw new IOException("Original modifié durant le hachage.");
        Write((db, tx) => Execute(db, tx, """
            UPDATE Photograph SET ContentHash=$hash WHERE PhotographId=$id AND FileLength=$length AND LastWriteUtc=$time
            """, ("$hash", hash), ("$id", Bytes(previous.PhotographId)), ("$length", previous.Stamp.Length),
            ("$time", previous.Stamp.ModifiedTicks)));
        return hash;
    }

    /// <summary>Returns a relative path and rejects sources outside the selected root.</summary>
    internal static string RelativePath(StorageRoot root, string path)
    {
        var result = System.IO.Path.GetRelativePath(root.RootPath, path);
        if (result is "." or ".." || System.IO.Path.IsPathRooted(result) ||
            result.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("La photographie est hors de sa racine.");
        return result;
    }

    /// <summary>Uses the native path comparison policy without resolving storage aliases.</summary>
    private static string PathKey(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;

    /// <summary>Normalizes spelling case without folding accents or punctuation.</summary>
    private static string KeywordKey(string text) => text.Trim().ToUpperInvariant();

    /// <summary>Reads an optional string column.</summary>
    private static string? Text(SqliteDataReader row, int field) => row.IsDBNull(field) ? null : row.GetString(field);

    /// <summary>Reads an optional integer column.</summary>
    private static long? Integer(SqliteDataReader row, int field) => row.IsDBNull(field) ? null : row.GetInt64(field);
}
