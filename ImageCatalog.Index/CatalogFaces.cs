using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>Identifies one occurrence within a uniquely imported detection.</summary>
public sealed record IndexedOccurrence(Guid FaceOccurrenceId, string XmpOccurrenceId, bool HasPortrait);

/// <summary>Represents a stored portrait without needing access to the original.</summary>
public sealed record IndexedPortrait(Guid FaceOccurrenceId, byte[] Png, int Width, int Height, string ExtractorVersion);

public sealed partial class CatalogStore
{
    internal const string PortraitVersion = "png-256-v1";

    /// <summary>Imports an order-independent detection version and retains earlier associated occurrences.</summary>
    public IReadOnlyList<IndexedOccurrence> ImportDetection(Guid photographId, PhotoFaceDetection detection)
    {
        var result = ImportDetection(photographId, detection, ReadRevision(photographId), allowHistorical: true);
        NotifyFaceRegionsChanged(detection.Path);
        return result;
    }

    /// <summary>Publishes a detection only for the row observed before detection work started.</summary>
    internal IReadOnlyList<IndexedOccurrence> ImportDetection(Guid photographId, PhotoFaceDetection detection, long expectedRevision, bool allowHistorical = false, byte[]? xmpHash = null,
        CatalogDetectionObservation? observed = null, byte[]? replacedXmpVersion = null)
    {
        if (detection.Width == 0 || detection.Height == 0 || detection.Occurrences.Count > MaximumRecognitionOccurrences ||
            string.IsNullOrWhiteSpace(detection.Detector))
            throw new InvalidDataException("Détection hors des limites du catalogue.");
        var key = DetectionKey(detection);
        var photo = Bytes(photographId);
        using (var db = Connect(readOnly: true))
        using (var tx = db.BeginTransaction(deferred: true))
        {
            if (observed is not null) RequireObservationLocation(db, tx, observed);
            if (detection.Origin == FaceDetectionOrigin.Catalog && observed?.CurrentDetectionId is { } restoredId)
                key = RestoredVersionKey(db, tx, restoredId, detection);
            if (Scalar(db, tx, """
                SELECT d.DetectionId FROM Photograph p JOIN Detection d ON d.DetectionId=p.CurrentDetectionId
                WHERE p.PhotographId=$photo AND d.VersionKey=$key
                    AND p.FileLength=$length AND p.LastWriteUtc=$stamp AND p.Revision=$revision
                    AND ($hash IS NULL OR p.CurrentDetectionXmpHash IS $hash)
                """, ("$photo", photo), ("$key", key), ("$length", detection.Stamp.Length),
                ("$stamp", detection.Stamp.ModifiedTicks), ("$revision", expectedRevision), ("$hash", xmpHash)) is byte[] existing)
                return ReadOccurrences(db, tx, existing);
        }

        return Write((db, tx) =>
        {
            RequireImportTarget(db, tx, photographId, detection, expectedRevision, xmpHash, observed);
            var current = Scalar(db, tx, "SELECT CurrentDetectionId FROM Photograph WHERE PhotographId=$id",
                ("$id", photo)) as byte[];
            if (current is { } currentId && Scalar(db, tx, "SELECT VersionKey FROM Detection WHERE DetectionId=$d",
                ("$d", currentId)) is byte[] activeKey && activeKey.AsSpan().SequenceEqual(key))
            {
                if (xmpHash is not null) Execute(db, tx, """
                    UPDATE Photograph SET CurrentDetectionXmpHash=$hash,Revision=Revision+1 WHERE PhotographId=$id
                    """, ("$hash", xmpHash), ("$id", photo));
                return ReadOccurrences(db, tx, currentId);
            }
            if (!allowHistorical && IsReplaced(db, tx, photo, key))
                throw new IOException("Cette version de détection est historique et a été remplacée.");
            var detectionId = Scalar(db, tx, "SELECT DetectionId FROM Detection WHERE PhotographId=$photo AND VersionKey=$key",
                ("$photo", photo), ("$key", key)) as byte[] ?? InsertDetection(db, tx, photo, key, detection);
            if (replacedXmpVersion is not null && !key.AsSpan().SequenceEqual(replacedXmpVersion))
                Execute(db, tx, "INSERT INTO ReplacedDetection VALUES($id,$key) ON CONFLICT DO NOTHING",
                    ("$id", photo), ("$key", replacedXmpVersion));
            if (current is { } previous && !previous.AsSpan().SequenceEqual(detectionId))
                Execute(db, tx, """
                    INSERT INTO ReplacedDetection SELECT PhotographId,VersionKey FROM Detection WHERE DetectionId=$d
                    ON CONFLICT DO NOTHING
                    """, ("$d", previous));
            Execute(db, tx, """
                UPDATE Photograph SET CurrentDetectionId=$d,CurrentDetectionDependsOnXmp=$depends,CurrentDetectionXmpHash=$hash,Revision=Revision+1
                WHERE PhotographId=$id
                """, ("$d", detectionId), ("$depends", detection.Origin == FaceDetectionOrigin.Xmp || detection.XmpDependent ? 1 : 0), ("$hash", xmpHash), ("$id", photo));
            RefreshOccurrenceSearch(db, tx, photographId);
            return ReadOccurrences(db, tx, detectionId);
        });
    }

    /// <summary>Rejects a photograph, location or companion changed since the detection was observed.</summary>
    private static void RequireImportTarget(SqliteConnection db, SqliteTransaction tx, Guid photographId, PhotoFaceDetection detection,
        long expectedRevision, byte[]? xmpHash, CatalogDetectionObservation? observed)
    {
        var photo = Bytes(photographId);
        RequireRevision(db, tx, photographId, expectedRevision);
        if (observed is not null) RequireObservationLocation(db, tx, observed);
        if (xmpHash is not null && Scalar(db, tx, "SELECT 1 FROM Photograph WHERE PhotographId=$id AND XmpContentHash IS $hash",
            ("$id", photo), ("$hash", xmpHash)) is null) throw StaleObservation();
        if (Scalar(db, tx, "SELECT 1 FROM Photograph WHERE PhotographId=$id AND FileLength=$length AND LastWriteUtc=$stamp",
            ("$id", photo), ("$length", detection.Stamp.Length), ("$stamp", detection.Stamp.ModifiedTicks)) is null)
            throw new IOException("Détection périmée pour la photographie indexée.");
    }

    /// <summary>Stores an immutable detection version with its occurrences.</summary>
    private byte[] InsertDetection(SqliteConnection db, SqliteTransaction tx, byte[] photo, byte[] key, PhotoFaceDetection detection)
    {
        var detectionId = Bytes(identifiers.Next());
        Execute(db, tx, """
            INSERT INTO Detection(DetectionId,PhotographId,VersionKey,InferenceVersion,DetectorIdentity,SourceLength,SourceLastWriteUtc,Width,Height,
                CreatedUtc,Origin,OccurrenceCount)
            VALUES($versionId,$id,$key,$inference,$detector,$length,$stamp,$width,$height,$now,$origin,$count)
            """, ("$versionId", detectionId), ("$id", photo), ("$key", key),
            ("$inference", detection.InferenceVersion is { } version ? Bytes(version) : null), ("$detector", detection.Detector),
            ("$length", detection.Stamp.Length), ("$stamp", detection.Stamp.ModifiedTicks), ("$width", (long)detection.Width),
            ("$height", (long)detection.Height), ("$now", Now()), ("$origin", detection.Origin == FaceDetectionOrigin.Xmp ? 1 : 0),
            ("$count", detection.Occurrences.Count));
        for (int i = 0; i < detection.Occurrences.Count; i++)
            InsertOccurrence(db, tx, detectionId, photo, i, detection.Occurrences[i]);
        return detectionId;
    }

    /// <summary>Validates restored geometry against its immutable detection version, including after a proven move.</summary>
    private static byte[] RestoredVersionKey(SqliteConnection db, SqliteTransaction tx, Guid id, PhotoFaceDetection detection)
    {
        using var cmd = Command(db, tx, "SELECT SourceLength,SourceLastWriteUtc,VersionKey FROM Detection WHERE DetectionId=$id", [("$id", Bytes(id))]);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) throw StaleObservation();
        var key = DetectionKey(detection with { Stamp = new(row.GetInt64(0), row.GetInt64(1)) });
        if (!key.AsSpan().SequenceEqual((byte[])row[2])) throw StaleObservation();
        return key;
    }

    /// <summary>Detects a previously replaced cache independently of historical payload cleanup.</summary>
    internal bool IsReplaced(Guid photographId, PhotoFaceDetection detection)
    {
        using var db = Connect(readOnly: true);
        var key = DetectionKey(detection);
        var id = Bytes(photographId);
        if (Scalar(db, null, """
            SELECT 1 FROM Photograph p JOIN Detection d ON d.DetectionId=p.CurrentDetectionId
            WHERE p.PhotographId=$id AND d.VersionKey=$key
            """, ("$id", id), ("$key", key)) is not null) return false;
        return IsReplaced(db, null, id, key);
    }

    /// <summary>Tests the replacement marker using the same serialized key as detection import.</summary>
    private static bool IsReplaced(SqliteConnection db, SqliteTransaction? tx, byte[] photo, byte[] key) =>
        Scalar(db, tx, "SELECT 1 FROM ReplacedDetection WHERE PhotographId=$id AND VersionKey=$key", ("$id", photo), ("$key", key)) is not null;

    /// <summary>Finds the dependency of a photograph's current imported XMP result.</summary>
    internal (string Identity, byte[] Version)? CurrentXmpVersion(Guid photographId)
    {
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, """
            SELECT d.DetectorIdentity,d.VersionKey FROM Photograph p JOIN Detection d ON p.CurrentDetectionId=d.DetectionId
            WHERE p.PhotographId=$id AND p.CurrentDetectionDependsOnXmp=1
            """, [("$id", Bytes(photographId))]);
        using var row = cmd.ExecuteReader();
        return row.Read() ? (row.GetString(0), (byte[])row[1]) : null;
    }

    /// <summary>Hashes the exact version, independent of the order of its portable occurrences.</summary>
    internal static byte[] DetectionKey(PhotoFaceDetection detection) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            detection.Detector, detection.Stamp, detection.Width, detection.Height, detection.InferenceVersion,
            Occurrences = detection.Occurrences.OrderBy(face => face.Id, StringComparer.Ordinal)
        }));
    /// <summary>Retires an incompatible companion-backed result while keeping the detection and its associations.</summary>
    internal void ClearDependentDetection(Guid photographId, long expectedRevision, bool includeIndependent = false)
    {
        Write((db, tx) =>
        {
            RequireRevision(db, tx, photographId, expectedRevision);
            int changed = Execute(db, tx, """
                UPDATE Photograph SET CurrentDetectionId=NULL,CurrentDetectionDependsOnXmp=0,CurrentDetectionXmpHash=NULL,Revision=Revision+1
                WHERE PhotographId=$id AND CurrentDetectionId IS NOT NULL AND ($all=1 OR CurrentDetectionDependsOnXmp=1)
                """, ("$id", Bytes(photographId)), ("$all", includeIndependent ? 1 : 0));
            if (changed != 0) RefreshOccurrenceSearch(db, tx, photographId);
            return changed;
        });
    }

    /// <summary>Reconstructs an independent local inference only for the current source and detector.</summary>
    public PhotoFaceDetection? FindLocalDetection(IndexedPhotograph photograph, string imagePath, SourceStamp stamp, string identity) =>
        FindLocalDetection(photograph.PhotographId, imagePath, stamp, identity);

    /// <summary>Reads a compatible independent inference without accessing the original or its XMP.</summary>
    internal PhotoFaceDetection? FindLocalDetection(Guid photographId, string imagePath, SourceStamp stamp, string identity,
        bool permitDependent = false)
    {
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        return ReadCurrentDetection(db, tx, photographId, imagePath, stamp, identity, permitDependent);
    }

    /// <summary>Reads the current detection and geometry inside the caller’s catalog snapshot.</summary>
    private static PhotoFaceDetection? ReadCurrentDetection(SqliteConnection db, SqliteTransaction tx,
        Guid photographId, string imagePath, SourceStamp stamp, string identity, bool permitDependent)
    {
        using var cmd = Command(db, tx, """
            SELECT d.DetectionId,d.Width,d.Height,d.InferenceVersion,p.CurrentDetectionDependsOnXmp FROM Photograph p
                JOIN Detection d ON d.DetectionId=p.CurrentDetectionId
            WHERE p.PhotographId=$id AND d.DetectorIdentity=$name AND p.Availability=0 AND p.FileLength=$length AND p.LastWriteUtc=$stamp
                AND p.ContentVerificationPending=0 AND (p.CurrentDetectionDependsOnXmp=0 OR $dependent=1)
            """, [("$id", Bytes(photographId)), ("$name", identity), ("$length", stamp.Length), ("$stamp", stamp.ModifiedTicks), ("$dependent", permitDependent ? 1 : 0)]);
        byte[] id;
        uint width, height;
        Guid? version;
        bool dependent;
        using (var row = cmd.ExecuteReader())
        {
            if (!row.Read()) return null;
            id = (byte[])row[0]; width = (uint)row.GetInt64(1); height = (uint)row.GetInt64(2);
            version = row.IsDBNull(3) ? null : Id((byte[])row[3]);
            dependent = row.GetBoolean(4);
        }
        using var faces = Command(db, tx, """
            SELECT XmpOccurrenceId,X,Y,Width,Height,Confidence,RightEyeX,RightEyeY,LeftEyeX,LeftEyeY,NoseX,NoseY,
                RightMouthX,RightMouthY,LeftMouthX,LeftMouthY
            FROM FaceOccurrence WHERE DetectionId=$id ORDER BY SortOrder
            """, [("$id", id)]);
        using var rows = faces.ExecuteReader();
        var result = new List<FaceOccurrence>();
        while (rows.Read())
        {
            FaceLandmarks? points = rows.IsDBNull(6) ? null : new(Point(rows, 6), Point(rows, 8), Point(rows, 10), Point(rows, 12), Point(rows, 14));
            result.Add(new(rows.IsDBNull(0) ? $"catalog-{result.Count}" : rows.GetString(0), new(new(rows.GetFloat(1), rows.GetFloat(2), rows.GetFloat(3), rows.GetFloat(4)),
                rows.GetFloat(5), points)));
        }
        return new(imagePath, stamp, width, height, identity, result) { Origin = FaceDetectionOrigin.Catalog, InferenceVersion = version, XmpDependent = dependent };
    }

    /// <summary>Lists paginated portrait identifiers without reading PNG data.</summary>
    public IReadOnlyList<Guid> ListPortraits(Guid photographId, int offset = 0, int limit = 100)
    {
        if (offset < 0 || limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, """
            SELECT o.FaceOccurrenceId FROM FaceOccurrence o JOIN FacePortrait p USING(FaceOccurrenceId) JOIN Detection d USING(DetectionId)
            WHERE o.PhotographId=$id ORDER BY d.CreatedUtc,o.DetectionId,o.SortOrder LIMIT $limit OFFSET $offset
            """, [("$id", Bytes(photographId)), ("$offset", offset), ("$limit", limit)]);
        using var rows = cmd.ExecuteReader();
        var result = new List<Guid>();
        while (rows.Read()) result.Add(Id((byte[])rows[0]));
        return result;
    }

    /// <summary>Inspects whether the crop is stored or needs access to a currently unavailable original.</summary>
    public PortraitAvailability? GetPortraitAvailability(Guid faceOccurrenceId)
    {
        using var db = Connect(readOnly: true);
        return Scalar(db, null, """
            SELECT CASE WHEN b.ExtractorVersion=$version THEN 0 WHEN b.FaceOccurrenceId IS NOT NULL THEN 4
                   WHEN p.FileLength<>d.SourceLength OR p.LastWriteUtc<>d.SourceLastWriteUtc THEN 3
                   WHEN p.Availability=0 AND p.ContentVerificationPending=0 THEN 1 ELSE 2 END
            FROM FaceOccurrence o JOIN Photograph p USING(PhotographId) JOIN Detection d USING(DetectionId)
            LEFT JOIN FacePortrait b ON b.FaceOccurrenceId=o.FaceOccurrenceId
            WHERE o.FaceOccurrenceId=$id
            """, ("$version", PortraitVersion), ("$id", Bytes(faceOccurrenceId))) is long value
            ? (PortraitAvailability)value : null;
    }

    /// <summary>Fetches a single PNG explicitly, without resolving any source path.</summary>
    public IndexedPortrait? GetPortrait(Guid faceOccurrenceId)
    {
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, "SELECT Image,Width,Height,ExtractorVersion FROM FacePortrait WHERE FaceOccurrenceId=$id",
            [("$id", Bytes(faceOccurrenceId))]);
        using var row = cmd.ExecuteReader();
        return row.Read() ? new(faceOccurrenceId, (byte[])row[0], row.GetInt32(1), row.GetInt32(2), row.GetString(3)) : null;
    }

    /// <summary>Validates PNG headers and stores prepared bounded portraits as one short transaction.</summary>
    internal void SavePortraits(IReadOnlyList<(Guid FaceOccurrenceId, byte[] Png)> images)
    {
        var prepared = images.Select(item => (item.FaceOccurrenceId, item.Png, Size: PngSize(item.Png))).ToArray();
        Write((db, tx) =>
        {
            foreach (var item in prepared)
                Execute(db, tx, """
                    INSERT INTO FacePortrait VALUES($id,$image,$w,$h,'PNG',$now,$version)
                    ON CONFLICT(FaceOccurrenceId) DO UPDATE SET Image=excluded.Image,Width=excluded.Width,
                        Height=excluded.Height,CreatedUtc=excluded.CreatedUtc,ExtractorVersion=excluded.ExtractorVersion
                    WHERE FacePortrait.ExtractorVersion<>excluded.ExtractorVersion
                    """, ("$id", Bytes(item.FaceOccurrenceId)), ("$image", item.Png), ("$w", item.Size.Width),
                    ("$h", item.Size.Height), ("$now", Now()), ("$version", PortraitVersion));
            return true;
        });
        if (prepared.Length != 0)
            NotifyPeopleChanged(new(CatalogPeopleChangeKind.Portrait, [], [], prepared.Select(item => item.FaceOccurrenceId).ToArray()));
    }

    /// <summary>Reads the dimensions in the PNG IHDR chunk without decoding the crop.</summary>
    private static (int Width, int Height) PngSize(byte[] png)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (png.Length is < 33 or > 1048576 || !png.AsSpan(0, 8).SequenceEqual(signature) ||
            !png.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException("Portrait PNG invalide.");
        var w = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
        var h = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
        if (w is < 1 or > 256 || h is < 1 or > 256) throw new InvalidDataException("Dimensions de portrait invalides.");
        return (w, h);
    }

    /// <summary>Maps persisted coordinates back to a normalized landmark.</summary>
    private static FacePoint Point(SqliteDataReader row, int field) => new(row.GetFloat(field), row.GetFloat(field + 1));

    /// <summary>Reads portable-to-internal mappings and current portrait availability.</summary>
    private static IReadOnlyList<IndexedOccurrence> ReadOccurrences(SqliteConnection db, SqliteTransaction? tx, byte[] id)
    {
        using var cmd = Command(db, tx, """
            SELECT o.FaceOccurrenceId,o.XmpOccurrenceId,(p.FaceOccurrenceId IS NOT NULL)
            FROM FaceOccurrence o LEFT JOIN FacePortrait p ON o.FaceOccurrenceId=p.FaceOccurrenceId AND p.ExtractorVersion=$version
            WHERE o.DetectionId=$id ORDER BY o.SortOrder
            """, [("$id", id), ("$version", PortraitVersion)]);
        using var rows = cmd.ExecuteReader();
        var result = new List<IndexedOccurrence>();
        while (rows.Read()) result.Add(new(Id((byte[])rows[0]), rows.GetString(1), rows.GetBoolean(2)));
        return result;
    }

    /// <summary>Stores all normalized coordinates of one occurrence without serializing image bytes.</summary>
    private void InsertOccurrence(SqliteConnection db, SqliteTransaction tx, byte[] id, byte[] photo, int position, FaceOccurrence occurrence)
    {
        var face = occurrence.Face;
        var points = face.Landmarks;
        Execute(db, tx, """
            INSERT INTO FaceOccurrence VALUES($face,$d,$photo,$portable,$position,$x,$y,$w,$h,$score,
                $rex,$rey,$lex,$ley,$nx,$ny,$rmx,$rmy,$lmx,$lmy,0)
            """, ("$face", Bytes(identifiers.Next())), ("$d", id), ("$photo", photo), ("$portable", occurrence.Id), ("$position", position),
            ("$x", face.Rectangle.X), ("$y", face.Rectangle.Y), ("$w", face.Rectangle.Width), ("$h", face.Rectangle.Height),
            ("$score", face.Confidence), ("$rex", points?.RightEye.X), ("$rey", points?.RightEye.Y),
            ("$lex", points?.LeftEye.X), ("$ley", points?.LeftEye.Y), ("$nx", points?.Nose.X), ("$ny", points?.Nose.Y),
            ("$rmx", points?.RightMouthCorner.X), ("$rmy", points?.RightMouthCorner.Y),
            ("$lmx", points?.LeftMouthCorner.X), ("$lmy", points?.LeftMouthCorner.Y));
    }
}
