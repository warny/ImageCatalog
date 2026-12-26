using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>A logical root whose path can be explicitly relocated without changing image identities.</summary>
public sealed record StorageRoot(Guid StorageRootId, string RootPath);

/// <summary>Technical state used for incremental comparison.</summary>
internal sealed record IndexedSource(Guid PhotographId, SourceStamp Stamp, string? XmpPath, SourceStamp? XmpStamp,
    CatalogMetadataState MetadataState, PhotographAvailability Availability, Guid? CurrentDetectionId, long Revision, bool DependsOnXmp, int TechnicalState, byte[]? XmpHash, byte[]? BoundXmpHash, byte[]? ContentHash, bool ContentVerificationPending, string? Embedded = null);

/// <summary>Displays independent original and companion observations prepared outside the database.</summary>
internal sealed record PhotographUpdate(SourceStamp Stamp, CatalogMetadataState MetadataState, string? CompanionPath,
    SourceStamp? CompanionStamp, byte[]? XmpHash, string? Title, string? Description, string? DefaultTitle,
    string? DefaultDescription, string? TitleLanguage, string? DescriptionLanguage, IReadOnlyList<string> Keywords,
    string? CaptureDate, int? Orientation, byte[]? MatchingDetectionVersion, uint? Width, uint? Height, int TechnicalState, bool? ContinuesMovedOriginal = null, SearchFacts? Facts = null);

public sealed partial class CatalogStore
{
    /// <summary>Gets or registers an explicit root without equating UNC and drive aliases.</summary>
    public StorageRoot GetOrAddRoot(string path)
    {
        path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        var key = PathKey(path);
        using (var db = Connect(readOnly: true))
            if (Scalar(db, null, "SELECT StorageRootId FROM StorageRoot WHERE PathKey=$key", ("$key", key)) is byte[] existing)
                return new(Id(existing), path);
        return Write((db, tx) =>
        {
            Execute(db, tx, "INSERT INTO StorageRoot(StorageRootId,Name,RootPath,PathKey) VALUES($id,$path,$path,$key) ON CONFLICT(PathKey) DO NOTHING",
                ("$id", Bytes(identifiers.Next())), ("$path", path), ("$key", key));
            return new StorageRoot(Id((byte[])Scalar(db, tx, "SELECT StorageRootId FROM StorageRoot WHERE PathKey=$key", ("$key", key))!), path);
        });
    }

    /// <summary>Looks up a root without changing the catalog, including in simulations.</summary>
    public StorageRoot? FindRoot(string path)
    {
        path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        using var db = Connect(readOnly: true);
        return Scalar(db, null, "SELECT StorageRootId FROM StorageRoot WHERE PathKey=$key",
            ("$key", PathKey(path))) is byte[] id ? new(Id(id), path) : null;
    }

    /// <summary>Changes the absolute path while leaving relative paths and identifiers intact.</summary>
    public void RelocateRoot(Guid storageRootId, string newPath)
    {
        newPath = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(newPath));
        var original = Roots().FirstOrDefault(root => root.StorageRootId == storageRootId)
            ?? throw new InvalidOperationException("Racine inconnue.");
        if (PathKey(original.RootPath) == PathKey(newPath)) return;
        var proofs = ReadRootContinuityCandidates(storageRootId).Select(photo =>
        {
            var hash = photo.Hash;
            if (hash is null && TryReadIdentity(System.IO.Path.Combine(original.RootPath, photo.RelativePath)) is { } source &&
                source.Stamp == photo.Stamp) hash = source.Hash;
            return (photo.Id, photo.Revision, Hash: hash);
        }).ToArray();
        Write((db, tx) =>
        {
            if (Execute(db, tx, "UPDATE StorageRoot SET RootPath=$path,PathKey=$key,LastAvailableUtc=NULL WHERE StorageRootId=$root AND PathKey=$old",
                ("$path", newPath), ("$key", PathKey(newPath)), ("$root", Bytes(storageRootId)), ("$old", PathKey(original.RootPath))) != 1)
                throw StaleObservation();
            // Recheck the affected rows in case an association or source changed while reading files.
            var latest = ReadRootContinuityCandidates(storageRootId, db, tx);
            if (!latest.Select(photo => (photo.Id, photo.Revision)).SequenceEqual(proofs.Select(photo => (photo.Id, photo.Revision))))
                throw StaleObservation();
            foreach (var proof in proofs)
            {
                Execute(db, tx, """
                    UPDATE Photograph SET ContentVerificationPending=$pending,ContentHash=$hash,
                        ContentVersion=ContentVersion+CASE WHEN $pending=0 THEN 1 ELSE 0 END
                    WHERE PhotographId=$id
                    """, ("$pending", proof.Hash is null ? 0 : 1), ("$hash", proof.Hash), ("$id", Bytes(proof.Id)));
                RefreshSearch(db, tx, proof.Id);
            }
            Execute(db, tx, "UPDATE Photograph SET Availability=2,Revision=Revision+1 WHERE StorageRootId=$root", ("$root", Bytes(storageRootId)));
            return true;
        });
        NotifyFaceRegionsChanged(null);
    }

    /// <summary>Finds photos whose whole-image confirmations require proof when changing root.</summary>
    private IReadOnlyList<(Guid Id, string RelativePath, long Revision, SourceStamp Stamp, byte[]? Hash)> ReadRootContinuityCandidates(Guid rootId)
    {
        using var db = Connect(readOnly: true);
        return ReadRootContinuityCandidates(rootId, db, null);
    }

    /// <summary>Reads root continuity candidates from the caller's SQLite snapshot.</summary>
    private static IReadOnlyList<(Guid Id, string RelativePath, long Revision, SourceStamp Stamp, byte[]? Hash)> ReadRootContinuityCandidates(
        Guid rootId, SqliteConnection db, SqliteTransaction? tx)
    {
        using var cmd = Command(db, tx, """
            SELECT p.PhotographId,p.RelativePath,p.Revision,p.FileLength,p.LastWriteUtc,p.ContentHash
            FROM Photograph p WHERE p.StorageRootId=$root AND EXISTS (
                SELECT 1 FROM PersonAssociation a WHERE a.PhotographId=p.PhotographId
                AND a.ConfirmedContentVersion=p.ContentVersion
            ) ORDER BY p.PhotographId
            """, [("$root", Bytes(rootId))]);
        using var rows = cmd.ExecuteReader();
        var result = new List<(Guid, string, long, SourceStamp, byte[]?)>();
        while (rows.Read())
            result.Add((Id((byte[])rows[0]), rows.GetString(1), rows.GetInt64(2),
                new(rows.GetInt64(3), rows.GetInt64(4)), rows.IsDBNull(5) ? null : (byte[])rows[5]));
        return result;
    }

    /// <summary>Records a user-confirmed move without merging copies or guessing from file dates.</summary>
    public void MovePhotograph(Guid photographId, StorageRoot newRoot, string newRelativePath)
    {
        var source = GetMoveSource(photographId);
        long revision = source.Revision;
        newRelativePath = RelativePath(newRoot, System.IO.Path.Combine(newRoot.RootPath, newRelativePath));
        string destination = System.IO.Path.Combine(newRoot.RootPath, newRelativePath);
        byte[]? hash = source.ContentHash;
        if (hash is null && TryReadIdentity(source.AbsolutePath) is { } original && original.Stamp == source.Stamp)
            hash = original.Hash;
        var target = TryReadIdentity(destination);
        bool verified = hash is not null && target is { } found && hash.AsSpan().SequenceEqual(found.Hash);
        bool pending = hash is not null && target is null;
        bool keepIndependent = !source.DependsOnXmp && (verified || pending);
        if (verified && SourceStamp.Read(destination) != target!.Value.Stamp) throw StaleObservation();
        Write((db, tx) =>
        {
            RequireRevision(db, tx, photographId, revision);
            if (Scalar(db, tx, "SELECT PathKey FROM StorageRoot WHERE StorageRootId=$root",
                ("$root", Bytes(newRoot.StorageRootId))) as string != PathKey(newRoot.RootPath)) throw StaleObservation();
            var absolute = System.IO.Path.Combine(newRoot.RootPath, newRelativePath);
            foreach (var candidate in ReadRoots(db, tx).Where(item => ContainsPath(item.RootPath, absolute)))
                if (Scalar(db, tx, "SELECT 1 FROM Photograph WHERE StorageRootId=$root AND PathKey=$key AND PhotographId<>$photo",
                    ("$root", Bytes(candidate.StorageRootId)), ("$key", PathKey(RelativePath(candidate, absolute))),
                    ("$photo", Bytes(photographId))) is not null)
                    throw new IOException("Une autre photographie occupe déjà ce chemin dans le catalogue.");
            if (!keepIndependent && !verified && !pending)
                MarkCurrentReplaced(db, tx, Bytes(photographId));
            if (Execute(db, tx, """
                UPDATE Photograph SET StorageRootId=$root,RelativePath=$relative,PathKey=$key,FileName=$name,Availability=2,
                    XmpRelativePath=NULL,XmpFileLength=NULL,XmpLastWriteUtc=NULL,XmpContentHash=NULL,CurrentDetectionXmpHash=NULL,
                    MetadataState=5,TechnicalState=CASE WHEN $keep OR $verified THEN TechnicalState ELSE 0 END,
                    CurrentDetectionId=CASE WHEN $keep THEN CurrentDetectionId END,
                    CurrentDetectionDependsOnXmp=0,Revision=Revision+1,
                    ContentHash=CASE WHEN $pending OR $verified THEN $hash END,
                    ContentVerificationPending=$pending,
                    ContentVersion=ContentVersion+CASE WHEN $pending OR $verified THEN 0 ELSE 1 END,
                    FileLength=coalesce($length,FileLength),LastWriteUtc=coalesce($stamp,LastWriteUtc)
                WHERE PhotographId=$id
                """, ("$root", Bytes(newRoot.StorageRootId)), ("$relative", newRelativePath), ("$key", PathKey(newRelativePath)),
                ("$name", System.IO.Path.GetFileName(newRelativePath)), ("$id", Bytes(photographId)),
                ("$keep", keepIndependent ? 1 : 0), ("$verified", verified ? 1 : 0), ("$pending", pending ? 1 : 0), ("$hash", hash),
                ("$length", verified ? target!.Value.Stamp.Length : null), ("$stamp", verified ? target!.Value.Stamp.ModifiedTicks : null)) != 1)
                throw new InvalidOperationException("Photographie inconnue.");
            // The new location has no verified sidecar until its next indexing pass.
            Execute(db, tx, "DELETE FROM PhotographFacts WHERE PhotographId=$id", ("$id", Bytes(photographId)));
            RefreshSearch(db, tx, photographId);
            return true;
        });
        NotifyFaceRegionsChanged(source.AbsolutePath);
        NotifyFaceRegionsChanged(destination);
    }

    /// <summary>Reads the permanent source location and evidence used to verify an explicit move.</summary>
    private (string AbsolutePath, long Revision, SourceStamp Stamp, byte[]? ContentHash, bool DependsOnXmp) GetMoveSource(Guid id)
    {
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, """
            SELECT RootPath,RelativePath,Revision,FileLength,LastWriteUtc,ContentHash,CurrentDetectionDependsOnXmp
            FROM Photograph JOIN StorageRoot USING(StorageRootId) WHERE PhotographId=$id
            """, [("$id", Bytes(id))]);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) throw StaleObservation();
        return (System.IO.Path.Combine(row.GetString(0), row.GetString(1)), row.GetInt64(2),
            new(row.GetInt64(3), row.GetInt64(4)), row.IsDBNull(5) ? null : (byte[])row[5], row.GetBoolean(6));
    }

    /// <summary>Hashes a stable accessible file on demand, leaving inaccessible destinations pending.</summary>
    internal static (SourceStamp Stamp, byte[] Hash)? TryReadIdentity(string path)
    {
        try
        {
            var stamp = SourceStamp.Read(path);
            using var input = File.OpenRead(path);
            var hash = System.Security.Cryptography.SHA256.HashData(input);
            if (SourceStamp.Read(path) == stamp) return (stamp, hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Retains the current fingerprint when continuity has been disproved.</summary>
    private static void MarkCurrentReplaced(SqliteConnection db, SqliteTransaction tx, byte[] id) =>
        Execute(db, tx, """
            INSERT INTO ReplacedDetection
            SELECT d.PhotographId,d.VersionKey FROM Photograph p JOIN Detection d ON p.CurrentDetectionId=d.DetectionId
            WHERE p.PhotographId=$id ON CONFLICT DO NOTHING
            """, ("$id", id));

    /// <summary>Records observed availability without deleting metadata, associations or portraits.</summary>
    public void SetAvailability(Guid photographId, PhotographAvailability availability) =>
        SetAvailability(photographId, availability, ReadRevision(photographId));

    /// <summary>Applies an availability observation only to the same row version.</summary>
    internal void SetAvailability(Guid photographId, PhotographAvailability availability, long revision)
    {
        var location = Write((db, tx) =>
        {
            RequireRevision(db, tx, photographId, revision);
            int changed = Execute(db, tx, """
                UPDATE Photograph SET Availability=$status,Revision=Revision+1 WHERE PhotographId=$id AND Availability<>$status
                """, ("$status", (int)availability), ("$id", Bytes(photographId)));
            return changed == 0 ? null : PhotographLocation(db, tx, photographId);
        });
        if (location is not null) NotifyFaceRegionsChanged(location.AbsolutePath);
    }

    /// <summary>Captures a photograph version before preparing an observation.</summary>
    internal long ReadRevision(Guid photographId)
    {
        using var db = Connect(readOnly: true);
        return (long?)Scalar(db, null, "SELECT Revision FROM Photograph WHERE PhotographId=$id", ("$id", Bytes(photographId)))
            ?? throw StaleObservation();
    }

    /// <summary>Validates an expected row version under the write lock.</summary>
    private static void RequireRevision(SqliteConnection db, SqliteTransaction? tx, Guid photographId, long revision)
    {
        if (Scalar(db, tx, "SELECT Revision FROM Photograph WHERE PhotographId=$id", ("$id", Bytes(photographId))) is not long actual ||
            actual != revision) throw StaleObservation();
    }

    /// <summary>Finds existing comparison data using the platform's filename conventions.</summary>
    internal IndexedSource? Find(StorageRoot root, string relative)
    {
        using var db = Connect(readOnly: true);
        return Find(db, null, root, relative);
    }

    /// <summary>Reads the photo and its fingerprints using the caller's relational snapshot.</summary>
    private static IndexedSource? Find(SqliteConnection db, SqliteTransaction? tx, StorageRoot root, string relative)
    {
        using var cmd = Command(db, tx, """
            SELECT PhotographId,FileLength,LastWriteUtc,XmpRelativePath,XmpFileLength,XmpLastWriteUtc,MetadataState,Availability,CurrentDetectionId,Revision,CurrentDetectionDependsOnXmp,TechnicalState,XmpContentHash,CurrentDetectionXmpHash,ContentHash,ContentVerificationPending,
                (SELECT Embedded FROM PhotographFacts f WHERE f.PhotographId=Photograph.PhotographId)
            FROM Photograph WHERE StorageRootId=$root AND PathKey=$key
            """, [("$root", Bytes(root.StorageRootId)), ("$key", PathKey(relative))]);
        using var row = cmd.ExecuteReader();
        return !row.Read() ? null : new(Id((byte[])row[0]), new(row.GetInt64(1), row.GetInt64(2)),
            Text(row, 3), row.IsDBNull(4) ? null : new(row.GetInt64(4), row.GetInt64(5)),
            (CatalogMetadataState)row.GetInt32(6), (PhotographAvailability)row.GetInt32(7), OptionalId(row, 8), row.GetInt64(9), row.GetBoolean(10), row.GetInt32(11),
            row.IsDBNull(12) ? null : (byte[])row[12], row.IsDBNull(13) ? null : (byte[])row[13], row.IsDBNull(14) ? null : (byte[])row[14], row.GetBoolean(15), Text(row, 16));
    }

    /// <summary>Writes prepared metadata and refreshes the text index atomically.</summary>
    internal Guid SavePhotograph(StorageRoot root, string relative, IndexedSource? expected, PhotographUpdate data)
    {
        return Write((db, tx) =>
        {
            VerifyObservedLocation(db, tx, root, relative, expected);
            byte[] generated = Bytes(identifiers.Next());
            var key = PathKey(relative);
            bool orientationChanged = expected is not null && data.TechnicalState == 1 &&
                Scalar(db, tx, "SELECT coalesce(Orientation,1) FROM Photograph WHERE PhotographId=$id",
                    ("$id", Bytes(expected.PhotographId))) is long previousOrientation &&
                previousOrientation != (data.Orientation ?? 1);
            if (expected is not null && (data.ContinuesMovedOriginal == false || orientationChanged))
                MarkCurrentReplaced(db, tx, Bytes(expected.PhotographId));
            bool authoritative = data.MetadataState is CatalogMetadataState.Valid or CatalogMetadataState.Absent;
            var id = Id((byte[])Scalar(db, tx, """
                INSERT INTO Photograph(PhotographId,StorageRootId,RelativePath,PathKey,FileName,FileLength,LastWriteUtc,
                    Availability,MetadataState,IndexedUtc,Orientation,CaptureDate,Width,Height,TechnicalState)
                VALUES($id,$root,$relative,$key,$name,$length,$stamp,0,$state,$utc,$orientation,$capture,$width,$height,$technical)
                ON CONFLICT(StorageRootId,PathKey) DO UPDATE SET
                    RelativePath=excluded.RelativePath, FileName=excluded.FileName, Availability=0,
                    CurrentDetectionId=CASE WHEN NOT $orientationChanged AND ($continuity=1 OR ($continuity IS NULL AND FileLength=excluded.FileLength AND LastWriteUtc=excluded.LastWriteUtc))
                        THEN CurrentDetectionId ELSE NULL END,
                    ContentHash=CASE WHEN $continuity=1 OR ($continuity IS NULL AND FileLength=excluded.FileLength AND LastWriteUtc=excluded.LastWriteUtc)
                        THEN ContentHash ELSE NULL END,
                    ContentVersion=ContentVersion+CASE
                        WHEN $continuity=1 OR ($continuity IS NULL AND FileLength=excluded.FileLength AND LastWriteUtc=excluded.LastWriteUtc)
                        THEN 0 ELSE 1 END,
                    ContentVerificationPending=0,
                    Width=CASE WHEN $technical=1 THEN excluded.Width ELSE Width END,
                    Height=CASE WHEN $technical=1 THEN excluded.Height ELSE Height END,
                    CurrentDetectionDependsOnXmp=CASE WHEN $continuity=1 OR ($continuity IS NULL AND FileLength=excluded.FileLength AND LastWriteUtc=excluded.LastWriteUtc)
                        THEN CurrentDetectionDependsOnXmp ELSE 0 END,
                    FileLength=excluded.FileLength, LastWriteUtc=excluded.LastWriteUtc, IndexedUtc=excluded.IndexedUtc,
                    MetadataState=excluded.MetadataState, Revision=Revision+1,
                    TechnicalState=CASE WHEN $technical=0 THEN TechnicalState ELSE $technical END,
                    Orientation=CASE WHEN $technical=1 THEN excluded.Orientation ELSE Orientation END,
                    CaptureDate=CASE WHEN $technical=1 THEN excluded.CaptureDate ELSE CaptureDate END
                RETURNING PhotographId
                """, ("$id", generated), ("$root", Bytes(root.StorageRootId)), ("$relative", relative), ("$key", key),
                ("$name", System.IO.Path.GetFileName(relative)), ("$length", data.Stamp.Length), ("$stamp", data.Stamp.ModifiedTicks),
                ("$state", (int)data.MetadataState), ("$continuity", data.ContinuesMovedOriginal is { } proof ? (proof ? 1 : 0) : null), ("$technical", data.TechnicalState), ("$width", (long?)data.Width),
                ("$height", (long?)data.Height), ("$orientation", data.Orientation), ("$orientationChanged", orientationChanged), ("$capture", data.CaptureDate), ("$utc", Now()))!);
            var idBytes = Bytes(id);
            if (authoritative)
            {
                Execute(db, tx, """
                    UPDATE Photograph SET Title=$title,Description=$description,DefaultTitle=$defaultTitle,DefaultDescription=$defaultDescription,
                        TitleLanguage=$titleLanguage,DescriptionLanguage=$descriptionLanguage,XmpRelativePath=$xmp,XmpFileLength=$length,
                        XmpLastWriteUtc=$stamp,XmpContentHash=$hash,MetadataIndexedUtc=$utc,
                        CurrentDetectionXmpHash=CASE WHEN XmpContentHash IS $hash THEN CurrentDetectionXmpHash
                            WHEN EXISTS(SELECT 1 FROM Detection WHERE DetectionId=CurrentDetectionId AND VersionKey=$matching)
                            THEN $hash ELSE NULL END,
                        CurrentDetectionId=CASE WHEN CurrentDetectionDependsOnXmp=1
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
                WHERE PhotographId=$id AND CurrentDetectionDependsOnXmp=1
                """, ("$id", idBytes));
            Execute(db, tx, "UPDATE Photograph SET CurrentDetectionDependsOnXmp=0,CurrentDetectionXmpHash=NULL WHERE PhotographId=$id AND CurrentDetectionId IS NULL",
                ("$id", idBytes));
            if (authoritative && data.Facts is { } facts)
                Execute(db, tx, "INSERT OR REPLACE INTO PhotographFacts VALUES($id,$embedded,$fields,$analysis,$edited,$anonymous)",
                    ("$id", idBytes), ("$embedded", facts.Embedded), ("$fields", facts.Fields), ("$analysis", facts.Analysis),
                    ("$edited", facts.Edited), ("$anonymous", facts.Anonymous));
            else Execute(db, tx, "DELETE FROM PhotographFacts WHERE PhotographId=$id", ("$id", idBytes));
            RefreshSearch(db, tx, id);
            return id;
        });
    }

    /// <summary>Prevents stale publication after a relocation, concurrent edit or overlapping insertion.</summary>
    private static void VerifyObservedLocation(SqliteConnection db, SqliteTransaction tx, StorageRoot root,
        string relative, IndexedSource? expected)
    {
        if (Scalar(db, tx, "SELECT PathKey FROM StorageRoot WHERE StorageRootId=$id",
            ("$id", Bytes(root.StorageRootId))) is not string key || key != PathKey(root.RootPath)) throw StaleObservation();
        if (expected is not null)
        {
            RequireRevision(db, tx, expected.PhotographId, expected.Revision);
            return;
        }
        var absolute = System.IO.Path.Combine(root.RootPath, relative);
        foreach (var candidate in ReadRoots(db, tx).Where(item => ContainsPath(item.RootPath, absolute)))
            if (Scalar(db, tx, "SELECT 1 FROM Photograph WHERE StorageRootId=$root AND PathKey=$key",
                ("$root", Bytes(candidate.StorageRootId)), ("$key", PathKey(RelativePath(candidate, absolute)))) is not null)
                throw StaleObservation();
    }

    /// <summary>Updates ordered keyword links while retaining each photograph's spelling.</summary>
    private void ReplaceKeywords(SqliteConnection db, SqliteTransaction tx, byte[] id, IReadOnlyList<string> keywords)
    {
        Execute(db, tx, "DELETE FROM PhotographKeyword WHERE PhotographId=$id", ("$id", id));
        int position = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in keywords)
        {
            var key = KeywordKey(name);
            if (key.Length == 0 || !seen.Add(key)) continue;
            Execute(db, tx, """
                INSERT INTO Keyword(KeywordId,Name,NormalizedName,CreatedUtc) VALUES($keyword,$name,$key,$utc)
                ON CONFLICT(NormalizedName) DO NOTHING
                """, ("$keyword", Bytes(identifiers.Next())), ("$name", name), ("$key", key), ("$utc", Now()));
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
        if (previous.ContentVerificationPending)
            throw new IOException("Réindexer la destination avant de calculer son empreinte.");
        if (SourceStamp.Read(path) != previous.Stamp) throw new IOException("Original modifié depuis l’indexation.");
        await using var input = File.OpenRead(path);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(input, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (SourceStamp.Read(path) != previous.Stamp) throw new IOException("Original modifié durant le hachage.");
        Write((db, tx) =>
        {
            RequireRevision(db, tx, previous.PhotographId, previous.Revision);
            return Execute(db, tx, "UPDATE Photograph SET ContentHash=$hash,Revision=Revision+1 WHERE PhotographId=$id",
                ("$hash", hash), ("$id", Bytes(previous.PhotographId)));
        });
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
    private static string KeywordKey(string text) => text.Trim().Normalize().ToUpperInvariant();

    /// <summary>Reads an optional string column.</summary>
    private static string? Text(SqliteDataReader row, int field) => row.IsDBNull(field) ? null : row.GetString(field);

    /// <summary>Reads an optional binary identifier in network order.</summary>
    private static Guid? OptionalId(SqliteDataReader row, int field) => row.IsDBNull(field) ? null : Id((byte[])row[field]);

    /// <summary>Reads an optional integer column.</summary>
    private static long? Integer(SqliteDataReader row, int field) => row.IsDBNull(field) ? null : row.GetInt64(field);
}
