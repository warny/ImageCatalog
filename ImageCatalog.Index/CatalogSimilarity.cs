using System.Buffers.Binary;
using System.Diagnostics;
using ImageCatalog.FaceRecognition;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    internal const string CurrentRecognitionFace = """
        o.DetectionId=p.CurrentDetectionId AND p.ContentVerificationPending=0 AND p.Availability=0 AND o.IsIgnored=0
        """;

    internal const string SimilarityRowsSql = """
        SELECT p.PhotographId,o.DetectionId,o.FaceOccurrenceId,p.ContentVersion,coalesce(p.Orientation,1),
            s.RecognitionProcessingVersionId,
            CASE WHEN typeof(s.Representation)='blob' AND length(s.Representation)=$bytes THEN s.Representation END
        FROM RecognitionProcessing s
        JOIN FaceOccurrence o USING(FaceOccurrenceId)
        JOIN Photograph p USING(PhotographId)
        WHERE s.RecognitionProviderId=$provider AND s.State=1 AND s.Representation IS NOT NULL
            AND s.ContentVersion=p.ContentVersion AND s.EffectiveOrientation=coalesce(p.Orientation,1)
            AND
        """ + " " + CurrentRecognitionFace;

    /// <summary>Loads the selected provider's valid representations from one read-only SQLite snapshot.</summary>
    public FaceSimilaritySnapshot ReadFaceSimilaritySnapshot(string technicalIdentity, CancellationToken token = default) =>
        ReadFaceSimilaritySnapshot(technicalIdentity, token, null);

    /// <summary>Allows deterministic read interleaving and separated phase timing in tests.</summary>
    internal FaceSimilaritySnapshot ReadFaceSimilaritySnapshot(string technicalIdentity, CancellationToken token,
        Action? snapshotCaptured, Action<string, TimeSpan>? measured = null,
        Action<SqliteConnection, SqliteTransaction>? captureRelated = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(technicalIdentity);
        token.ThrowIfCancellationRequested();
        long started = Stopwatch.GetTimestamp();
        var (registration, generation, encoded, invalid) = ReadRepresentations(technicalIdentity, token, snapshotCaptured, captureRelated);
        measured?.Invoke("read", Stopwatch.GetElapsedTime(started));

        List<(SimilarityOccurrence, SimilarityVector)> result = [];
        var descriptor = registration.Descriptor;
        var values = new float[descriptor.RepresentationDimensions!.Value];
        long decodeTicks = 0, prepareTicks = 0;
        foreach (var (occurrence, blob) in encoded)
        {
            token.ThrowIfCancellationRequested();
            started = measured is null ? 0 : Stopwatch.GetTimestamp();
            for (int i = 0; i < values.Length; i++)
                values[i] = BinaryPrimitives.ReadSingleLittleEndian(blob.AsSpan(i * sizeof(float)));
            bool valid = descriptor.IsValidRepresentation(values);
            if (measured is not null) decodeTicks += Stopwatch.GetTimestamp() - started;
            if (!valid)
            {
                invalid++;
                continue;
            }
            if (measured is not null) started = Stopwatch.GetTimestamp();
            result.Add((occurrence, new(descriptor, values)));
            if (measured is not null) prepareTicks += Stopwatch.GetTimestamp() - started;
        }
        started = Stopwatch.GetTimestamp();
        token.ThrowIfCancellationRequested();
        var snapshot = new FaceSimilaritySnapshot(CatalogId, registration.RecognitionProviderId, descriptor, generation, result, invalid);
        prepareTicks += Stopwatch.GetTimestamp() - started;
        measured?.Invoke("decode", Stopwatch.GetElapsedTime(0, decodeTicks));
        measured?.Invoke("prepare", Stopwatch.GetElapsedTime(0, prepareTicks));
        return snapshot;
    }

    /// <summary>Copies the encoded vectors and any related state from one read transaction.</summary>
    /// <returns>The provider, its purge generation, the usable rows and the number of rows with an invalid size.</returns>
    private (RegisteredRecognitionProvider Registration, long Generation, List<(SimilarityOccurrence Occurrence, byte[] Blob)> Rows, int Invalid)
        ReadRepresentations(string technicalIdentity, CancellationToken token, Action? snapshotCaptured,
            Action<SqliteConnection, SqliteTransaction>? captureRelated)
    {
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        if (Scalar(db, tx, "SELECT CatalogId FROM CatalogInfo WHERE Singleton=1") is not byte[] id || Id(id) != CatalogId)
            throw new InvalidDataException("Le catalogue a changé avant la lecture des représentations.");
        var registration = ReadRecognitionProvider(db, tx, technicalIdentity) ??
            throw new KeyNotFoundException("Fournisseur technique non enregistré.");
        if (registration.Descriptor.RepresentationDimensions is not { } dimensions)
            throw new InvalidOperationException("Ce fournisseur ne déclare aucune dimension de représentation.");
        long generation = RequireRecognitionProvider(db, tx, registration.RecognitionProviderId);
        captureRelated?.Invoke(db, tx);
        snapshotCaptured?.Invoke();
        List<(SimilarityOccurrence, byte[])> encoded = [];
        int invalid = 0;
        using var command = Command(db, tx, SimilarityRowsSql,
            [("$provider", Bytes(registration.RecognitionProviderId)), ("$bytes", dimensions * sizeof(float))]);
        using var row = command.ExecuteReader();
        while (row.Read())
        {
            token.ThrowIfCancellationRequested();
            if (row.IsDBNull(6)) invalid++;
            else encoded.Add((new(Id((byte[])row[0]), Id((byte[])row[1]), Id((byte[])row[2]),
                row.GetInt64(3), row.GetInt32(4), Id((byte[])row[5])), (byte[])row[6]));
        }
        return (registration, generation, encoded, invalid);
    }
}
