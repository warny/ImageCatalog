using System.Buffers.Binary;
using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Reads the next bounded page of photograph identifiers without retaining a SQLite cursor.</summary>
    public IReadOnlyList<Guid> ListRecognitionPhotographs(long afterRow, int limit, out long lastRow)
    {
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, """
            SELECT PhotographRowId,PhotographId FROM Photograph WHERE PhotographRowId>$after ORDER BY PhotographRowId LIMIT $limit
            """, [("$after", afterRow), ("$limit", limit)]);
        using var rows = cmd.ExecuteReader();
        var ids = new List<Guid>();
        lastRow = afterRow;
        while (rows.Read())
        {
            lastRow = rows.GetInt64(0);
            ids.Add(Id((byte[])rows[1]));
        }
        return ids;
    }

    /// <summary>Materializes all applicable faces and their tokens before the caller opens the original.</summary>
    public RecognitionPhoto ReadRecognitionPhoto(Guid providerId, Guid photographId)
    {
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        return ReadRecognitionPhoto(db, tx, providerId, photographId);
    }

    /// <summary>Reads common dependencies and occurrence states in the caller's transaction.</summary>
    private RecognitionPhoto ReadRecognitionPhoto(SqliteConnection db, SqliteTransaction tx, Guid providerId, Guid photographId, long? capturedGeneration = null)
    {
        long generation = capturedGeneration ?? RequireRecognitionProvider(db, tx, providerId);
        RecognitionPhoto photo;
        using (var command = Command(db, tx, """
            SELECT p.Revision,p.ContentVersion,coalesce(p.Orientation,1),p.ContentVerificationPending,p.Availability,
                p.RelativePath,r.RootPath,p.FileLength,p.LastWriteUtc,d.DetectionId,d.Width,d.Height
            FROM Photograph p JOIN StorageRoot r USING(StorageRootId)
            LEFT JOIN Detection d ON d.DetectionId=p.CurrentDetectionId AND d.PhotographId=p.PhotographId
            WHERE p.PhotographId=$photo
            """, [("$photo", Bytes(photographId))]))
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) return new(RecognitionPhotoStatus.Missing, photographId);
            if (row.GetBoolean(3)) return new(RecognitionPhotoStatus.PendingContinuity, photographId);
            if (row.GetInt32(4) != 0) return new(RecognitionPhotoStatus.Unavailable, photographId);
            if (row.IsDBNull(9)) return new(RecognitionPhotoStatus.NoDetection, photographId);
            photo = new(RecognitionPhotoStatus.Ready, photographId)
            {
                ProviderId = providerId,
                Path = System.IO.Path.Combine(row.GetString(6), row.GetString(5)),
                Stamp = new(row.GetInt64(7), row.GetInt64(8)),
                Width = checked((uint)row.GetInt64(10)),
                Height = checked((uint)row.GetInt64(11)),
                Observation = new(CatalogId, photographId, Id((byte[])row[9]), Guid.Empty, row.GetInt64(0))
                {
                    ContentVersion = row.GetInt64(1),
                    Orientation = row.GetInt32(2),
                    Generations = new Dictionary<Guid, long> { [providerId] = generation }
                }
            };
        }
        var observation = photo.Observation!;
        using var faces = Command(db, tx, """
            SELECT o.FaceOccurrenceId,o.RightEyeX,o.RightEyeY,o.LeftEyeX,o.LeftEyeY,o.NoseX,o.NoseY,
                o.RightMouthX,o.RightMouthY,o.LeftMouthX,o.LeftMouthY,
                s.RecognitionProcessingVersionId,s.ContentVersion,s.EffectiveOrientation,s.State,s.Diagnostic,s.UpdatedUtc,
                s.Representation IS NOT NULL
            FROM FaceOccurrence o LEFT JOIN RecognitionProcessing s
                ON s.FaceOccurrenceId=o.FaceOccurrenceId AND s.RecognitionProviderId=$provider
            WHERE o.DetectionId=$detection AND o.PhotographId=$photo AND o.IsIgnored=0
            ORDER BY o.SortOrder
            """, [("$provider", Bytes(providerId)), ("$detection", Bytes(observation.DetectionId)), ("$photo", Bytes(photographId))]);
        using var rows = faces.ExecuteReader();
        var result = new List<RecognitionFace>();
        while (rows.Read())
        {
            var face = observation with { FaceOccurrenceId = Id((byte[])rows[0]) };
            FaceLandmarks? points = rows.IsDBNull(1) ? null :
                new(Point(rows, 1), Point(rows, 3), Point(rows, 5), Point(rows, 7), Point(rows, 9));
            result.Add(new(face, ReadRecognitionState(rows, 11, face), points));
        }
        return photo with { Faces = result.AsReadOnly() };
    }

    /// <summary>Publishes accepted results in one short transaction with independent per-face conflicts.</summary>
    public IReadOnlyDictionary<Guid, RecognitionWriteResult> PublishRecognitionPhoto(RecognitionPhoto photo,
        IReadOnlyList<RecognitionPrepared> prepared, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(photo);
        ArgumentNullException.ThrowIfNull(prepared);
        token.ThrowIfCancellationRequested();
        if (photo.Observation is not { } expected || prepared.Count > 512) throw new ArgumentException("Observation invalide.");
        var selected = photo.Faces.ToDictionary(item => item.Observation.FaceOccurrenceId);
        var results = prepared.ToDictionary(item => item.FaceOccurrenceId, item => EncodeRepresentation(item));
        if (results.Keys.Any(id => !selected.ContainsKey(id))) throw new ArgumentException("Occurrence hors observation.");
        if (results.Count == 0) return new Dictionary<Guid, RecognitionWriteResult>();

        return Write((db, tx) =>
        {
            long generation = RequireRecognitionProvider(db, tx, photo.ProviderId);
            if (expected.CatalogId != CatalogId) return Rejected(results, RecognitionWriteResult.Obsolete);
            if (!MatchesGeneration(expected, photo.ProviderId, generation))
                return Rejected(results, RecognitionWriteResult.Purged);
            var current = ReadRecognitionPhoto(db, tx, photo.ProviderId, photo.PhotographId, generation);
            if (current.Observation is not { } observed || observed.DetectionId != expected.DetectionId ||
                observed.PhotographRevision != expected.PhotographRevision || observed.ContentVersion != expected.ContentVersion ||
                observed.Orientation != expected.Orientation)
                return Rejected(results, RecognitionWriteResult.Obsolete);

            var latest = current.Faces.ToDictionary(face => face.Observation.FaceOccurrenceId);
            var outcomes = new Dictionary<Guid, RecognitionWriteResult>();
            using var command = CreateRecognitionWrite(db, tx);
            foreach (var (id, value) in results)
            {
                token.ThrowIfCancellationRequested();
                if (!latest.TryGetValue(id, out var face))
                    outcomes.Add(id, RecognitionWriteResult.Obsolete);
                else if (face.Processing.VersionId != selected[id].Processing.VersionId)
                    outcomes.Add(id, RecognitionWriteResult.Conflict);
                else
                    outcomes.Add(id, SaveRecognition(db, tx, photo.ProviderId, face.Observation, face.Processing.VersionId,
                        value.Failure, value.Bytes, face.Processing, command));
            }
            return outcomes;
        }, token, outcomes => outcomes.Values.Contains(RecognitionWriteResult.Saved));
    }

    /// <summary>Returns a common failure for every prepared occurrence.</summary>
    private static Dictionary<Guid, RecognitionWriteResult> Rejected(
        Dictionary<Guid, (RecognitionFailure? Failure, byte[]? Bytes)> prepared, RecognitionWriteResult status) =>
        prepared.Keys.ToDictionary(id => id, _ => status);

    /// <summary>Validates and serializes finite float32 values in canonical little-endian order before opening SQLite.</summary>
    private static (RecognitionFailure? Failure, byte[]? Bytes) EncodeRepresentation(RecognitionPrepared item)
    {
        if (item.Failure is { } failure && Enum.IsDefined(failure) && item.Values is null) return (failure, null);
        if (item.Failure is not null || item.Values is not { Count: >= 1 and <= 4096 } values)
            throw new ArgumentException("Résultat technique invalide.");
        var data = new byte[values.Count * sizeof(float)];
        for (int i = 0; i < values.Count; i++)
        {
            float value = values[i];
            if (!float.IsFinite(value)) throw new ArgumentException("Valeur non finie.");
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * sizeof(float)), value);
        }
        return (null, data);
    }
}
