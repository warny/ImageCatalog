using ImageCatalog.FaceRecognition;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Registers a technical descriptor exactly once without changing an existing registration.</summary>
    public RegisteredRecognitionProvider RegisterRecognitionProvider(ProviderDescriptor descriptor, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.Provider.Length > 128 || descriptor.ImplementationVersion.Length > 128 || descriptor.Model.Length > 128)
            throw new ArgumentException("Descripteur de fournisseur trop long.", nameof(descriptor));

        return Write((db, tx) =>
        {
            var existing = ReadRecognitionProvider(db, tx, descriptor.Identity);
            if (existing is not null)
            {
                if (existing.Descriptor != descriptor)
                    throw new InvalidDataException("Identité technique déjà enregistrée avec un descripteur différent.");
                return (Provider: existing, Changed: false);
            }
            var id = identifiers.Next();
            Execute(db, tx, """
                INSERT INTO RecognitionProvider VALUES($id,$provider,$implementation,$model,$hash,$size,$contract,$identity)
                """, ("$id", Bytes(id)), ("$provider", descriptor.Provider), ("$implementation", descriptor.ImplementationVersion),
                ("$model", descriptor.Model), ("$hash", descriptor.Sha256), ("$size", descriptor.ModelBytes),
                ("$contract", descriptor.ContractVersion), ("$identity", descriptor.Identity));
            return (Provider: new RegisteredRecognitionProvider(id, descriptor), Changed: true);
        }, token, result => result.Changed).Provider;
    }

    /// <summary>Looks up a descriptor by its permanent identity, returning null when it is unregistered.</summary>
    public RegisteredRecognitionProvider? FindRecognitionProvider(string technicalIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(technicalIdentity);
        using var db = Connect(readOnly: true);
        return ReadRecognitionProvider(db, null, technicalIdentity);
    }

    /// <summary>Reads the immutable registry entry inside the caller's snapshot.</summary>
    private static RegisteredRecognitionProvider? ReadRecognitionProvider(SqliteConnection db, SqliteTransaction? tx, string identity)
    {
        using var cmd = Command(db, tx, """
            SELECT RecognitionProviderId,Provider,ImplementationVersion,Model,ModelSha256,ModelBytes,ContractVersion
            FROM RecognitionProvider WHERE TechnicalIdentity=$identity
            """, [("$identity", identity)]);
        using var row = cmd.ExecuteReader();
        return !row.Read() ? null : new(Id((byte[])row[0]),
            new(row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetInt32(5), row.GetInt32(6)));
    }

    /// <summary>Captures a current occurrence from SQLite without opening the original or its companions.</summary>
    public RecognitionObservation? ObserveRecognition(Guid faceOccurrenceId)
    {
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, RecognitionObservationSql, [("$face", Bytes(faceOccurrenceId))]);
        using var row = cmd.ExecuteReader();
        return row.Read() ? new(CatalogId, Id((byte[])row[0]), Id((byte[])row[1]), faceOccurrenceId, row.GetInt64(2)) : null;
    }

    private const string RecognitionObservationSql = """
        SELECT p.PhotographId,o.DetectionId,p.Revision
        FROM FaceOccurrence o JOIN Photograph p USING(PhotographId)
        WHERE o.FaceOccurrenceId=$face AND o.DetectionId=p.CurrentDetectionId AND p.ContentVerificationPending=0
        """;

    /// <summary>Reports whether the occurrence still belongs to the expected catalog snapshot.</summary>
    private bool IsCurrentRecognition(SqliteConnection db, SqliteTransaction tx, RecognitionObservation observation) =>
        observation.CatalogId == CatalogId &&
        Scalar(db, tx, "SELECT 1 FROM (" + RecognitionObservationSql + ") WHERE PhotographId=$photo AND DetectionId=$detection AND Revision=$revision",
            ("$face", Bytes(observation.FaceOccurrenceId)), ("$photo", Bytes(observation.PhotographId)),
            ("$detection", Bytes(observation.DetectionId)), ("$revision", observation.PhotographRevision)) is not null;

    /// <summary>Reads a registered provider's attempt and derives obsolescence from one SQLite snapshot.</summary>
    /// <exception cref="KeyNotFoundException">The provider is not registered in this catalog.</exception>
    public RecognitionProcessing ReadRecognitionProcessing(Guid providerId, RecognitionObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        RequireRecognitionProvider(db, tx, providerId);
        if (!IsCurrentRecognition(db, tx, observation)) return new(RecognitionProcessingState.Obsolete);
        return ReadRecognitionProcessing(db, tx, providerId, observation);
    }

    /// <summary>Publishes a prepared attempt only for a current observation and a matching version when changing state.</summary>
    /// <remarks>An equivalent state returns Unchanged without validating the expected version.</remarks>
    /// <exception cref="KeyNotFoundException">The provider is not registered in this catalog.</exception>
    public RecognitionWriteResult RecordRecognitionProcessing(Guid providerId, RecognitionObservation observation,
        Guid? expectedVersion, RecognitionFailure? failure = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (failure.HasValue && !Enum.IsDefined(failure.Value)) throw new ArgumentOutOfRangeException(nameof(failure));
        var state = failure.HasValue ? RecognitionProcessingState.RetryableFailure : RecognitionProcessingState.Completed;
        return Write((db, tx) =>
        {
            RequireRecognitionProvider(db, tx, providerId);
            if (!IsCurrentRecognition(db, tx, observation)) return RecognitionWriteResult.Obsolete;
            var current = ReadRecognitionProcessing(db, tx, providerId, observation);
            if (current.State == state && current.Failure == failure) return RecognitionWriteResult.Unchanged;
            if (current.VersionId != expectedVersion) return RecognitionWriteResult.Conflict;
            Execute(db, tx, """
                INSERT INTO RecognitionProcessing VALUES($provider,$face,$version,$revision,$state,$diagnostic,$utc)
                ON CONFLICT(RecognitionProviderId,FaceOccurrenceId) DO UPDATE SET
                    RecognitionProcessingVersionId=excluded.RecognitionProcessingVersionId,
                    PhotographRevision=excluded.PhotographRevision,State=excluded.State,
                    Diagnostic=excluded.Diagnostic,UpdatedUtc=excluded.UpdatedUtc
                """, ("$provider", Bytes(providerId)), ("$face", Bytes(observation.FaceOccurrenceId)),
                ("$version", Bytes(identifiers.Next())), ("$revision", observation.PhotographRevision),
                ("$state", (int)state), ("$diagnostic", (int?)failure), ("$utc", Now()));
            return RecognitionWriteResult.Saved;
        }, token, result => result == RecognitionWriteResult.Saved);
    }

    /// <summary>Retrieves a previously recorded version, retaining the compare-and-swap token for obsolete attempts.</summary>
    private static RecognitionProcessing ReadRecognitionProcessing(SqliteConnection db, SqliteTransaction tx, Guid providerId,
        RecognitionObservation observation)
    {
        using var cmd = Command(db, tx, """
            SELECT RecognitionProcessingVersionId,PhotographRevision,State,Diagnostic,UpdatedUtc
            FROM RecognitionProcessing WHERE RecognitionProviderId=$provider AND FaceOccurrenceId=$face
            """, [("$provider", Bytes(providerId)), ("$face", Bytes(observation.FaceOccurrenceId))]);
        using var row = cmd.ExecuteReader();
        return !row.Read() ? new(RecognitionProcessingState.Missing) :
            new(row.GetInt64(1) == observation.PhotographRevision ? (RecognitionProcessingState)row.GetInt32(2) : RecognitionProcessingState.Obsolete,
                Id((byte[])row[0]), row.GetInt64(4), row.IsDBNull(3) ? null : (RecognitionFailure)row.GetInt32(3));
    }

    /// <summary>Rejects an unknown provider inside the same transaction as the technical operation.</summary>
    private static void RequireRecognitionProvider(SqliteConnection db, SqliteTransaction tx, Guid providerId)
    {
        if (Scalar(db, tx, "SELECT 1 FROM RecognitionProvider WHERE RecognitionProviderId=$provider",
            ("$provider", Bytes(providerId))) is null)
            throw new KeyNotFoundException("Fournisseur technique non enregistré dans le catalogue.");
    }

    /// <summary>Purges at most one requested batch of a registered provider's technical rows.</summary>
    /// <exception cref="KeyNotFoundException">The provider is not registered in this catalog.</exception>
    public int PruneRecognitionProcessing(Guid providerId, int limit, CancellationToken token = default)
    {
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        return Write((db, tx) =>
        {
            RequireRecognitionProvider(db, tx, providerId);
            return Execute(db, tx, """
                DELETE FROM RecognitionProcessing WHERE RecognitionProviderId=$provider AND FaceOccurrenceId IN (
                    SELECT FaceOccurrenceId FROM RecognitionProcessing WHERE RecognitionProviderId=$provider
                    ORDER BY FaceOccurrenceId LIMIT $limit)
                """, ("$provider", Bytes(providerId)), ("$limit", limit));
        }, token, deleted => deleted != 0);
    }
}
