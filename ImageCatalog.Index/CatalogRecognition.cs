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
                INSERT INTO RecognitionProvider(RecognitionProviderId,Provider,ImplementationVersion,Model,ModelSha256,ModelBytes,ContractVersion,TechnicalIdentity,RepresentationDimensions) VALUES($id,$provider,$implementation,$model,$hash,$size,$contract,$identity,$dimensions)
                """, ("$id", Bytes(id)), ("$provider", descriptor.Provider), ("$implementation", descriptor.ImplementationVersion),
                ("$model", descriptor.Model), ("$hash", descriptor.Sha256), ("$size", descriptor.ModelBytes),
                ("$contract", descriptor.ContractVersion), ("$identity", descriptor.Identity), ("$dimensions", descriptor.RepresentationDimensions));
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
            SELECT RecognitionProviderId,Provider,ImplementationVersion,Model,ModelSha256,ModelBytes,ContractVersion,RepresentationDimensions
            FROM RecognitionProvider WHERE TechnicalIdentity=$identity
            """, [("$identity", identity)]);
        using var row = cmd.ExecuteReader();
        return !row.Read() ? null : new(Id((byte[])row[0]),
            new(row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetInt32(5), row.GetInt32(6), row.IsDBNull(7) ? null : row.GetInt32(7)));
    }

    /// <summary>Captures a current occurrence from SQLite without opening the original or its companions.</summary>
    public RecognitionObservation? ObserveRecognition(Guid faceOccurrenceId)
    {
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        RecognitionObservation observation;
        using (var cmd = Command(db, tx, RecognitionObservationSql, [("$face", Bytes(faceOccurrenceId))]))
        using (var row = cmd.ExecuteReader())
        {
            if (!row.Read()) return null;
            observation = new(CatalogId, Id((byte[])row[0]), Id((byte[])row[1]), faceOccurrenceId, row.GetInt64(2))
                { ContentVersion = row.GetInt64(3), Orientation = row.GetInt32(4) };
        }
        // The legacy API does not take a provider. Capture each registered generation in the same snapshot.
        using var providers = Command(db, tx, "SELECT RecognitionProviderId,PurgeGeneration FROM RecognitionProvider", []);
        using var generations = providers.ExecuteReader();
        var snapshot = new Dictionary<Guid, long>();
        while (generations.Read()) snapshot.Add(Id((byte[])generations[0]), generations.GetInt64(1));
        return observation with { Generations = snapshot };
    }

    private const string RecognitionObservationSql = """
        SELECT p.PhotographId,o.DetectionId,p.Revision,p.ContentVersion,coalesce(p.Orientation,1) AS EffectiveOrientation
        FROM FaceOccurrence o JOIN Photograph p USING(PhotographId)
        WHERE o.FaceOccurrenceId=$face AND o.DetectionId=p.CurrentDetectionId AND p.ContentVerificationPending=0 AND p.Availability=0 AND o.IsIgnored=0
        """;

    /// <summary>Reports whether the occurrence still belongs to the expected catalog snapshot.</summary>
    private bool IsCurrentRecognition(SqliteConnection db, SqliteTransaction tx, RecognitionObservation observation) =>
        observation.CatalogId == CatalogId &&
        Scalar(db, tx, "SELECT 1 FROM (" + RecognitionObservationSql + ") WHERE PhotographId=$photo AND DetectionId=$detection AND Revision=$revision AND ContentVersion=$content AND EffectiveOrientation=$orientation",
            ("$face", Bytes(observation.FaceOccurrenceId)), ("$photo", Bytes(observation.PhotographId)),
            ("$detection", Bytes(observation.DetectionId)), ("$revision", observation.PhotographRevision), ("$content", observation.ContentVersion), ("$orientation", observation.Orientation)) is not null;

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
    /// <remarks>An exact replay is unchanged. An existing fresh representation is preserved, including on failure.</remarks>
    /// <exception cref="KeyNotFoundException">The provider is not registered in this catalog.</exception>
    public RecognitionWriteResult RecordRecognitionProcessing(Guid providerId, RecognitionObservation observation,
        Guid? expectedVersion, RecognitionFailure? failure = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (failure.HasValue && !Enum.IsDefined(failure.Value)) throw new ArgumentOutOfRangeException(nameof(failure));
        return Write((db, tx) =>
        {
            long generation = RequireRecognitionProvider(db, tx, providerId);
            if (!IsCurrentRecognition(db, tx, observation)) return RecognitionWriteResult.Obsolete;
            if (!MatchesGeneration(observation, providerId, generation)) return RecognitionWriteResult.Purged;
            return SaveRecognition(db, tx, providerId, observation, expectedVersion, failure, null);
        }, token, result => result == RecognitionWriteResult.Saved);
    }

    /// <summary>Tests the provider generation captured before processing, including when no result existed.</summary>
    private static bool MatchesGeneration(RecognitionObservation observation, Guid provider, long generation) =>
        observation.Generations.TryGetValue(provider, out var expected) && expected == generation;

    /// <summary>Writes an admissible occurrence with a new optimistic token and detached representation.</summary>
    private RecognitionWriteResult SaveRecognition(SqliteConnection db, SqliteTransaction tx, Guid providerId,
        RecognitionObservation observation, Guid? expectedVersion, RecognitionFailure? failure, byte[]? representation,
        RecognitionProcessing? snapshot = null, SqliteCommand? command = null)
    {
        var state = failure.HasValue ? RecognitionProcessingState.RetryableFailure : RecognitionProcessingState.Completed;
        var current = snapshot ?? ReadRecognitionProcessing(db, tx, providerId, observation);
        if (current is { State: RecognitionProcessingState.Completed, HasRepresentation: true })
        {
            bool exact = representation is not null && Scalar(db, tx, """
                SELECT 1 FROM RecognitionProcessing WHERE RecognitionProviderId=$provider
                    AND FaceOccurrenceId=$face AND Representation=$representation
                """, ("$provider", Bytes(providerId)), ("$face", Bytes(observation.FaceOccurrenceId)),
                ("$representation", representation)) is not null;
            return exact ? RecognitionWriteResult.Unchanged : RecognitionWriteResult.AlreadyFresh;
        }
        if (representation is null && current.State == state && current.Failure == failure)
            return RecognitionWriteResult.Unchanged;
        if (current.VersionId != expectedVersion) return RecognitionWriteResult.Conflict;
        using var owned = command is null ? CreateRecognitionWrite(db, tx) : null;
        var write = command ?? owned!;
        write.Parameters["$provider"].Value = Bytes(providerId);
        write.Parameters["$face"].Value = Bytes(observation.FaceOccurrenceId);
        write.Parameters["$version"].Value = Bytes(identifiers.Next());
        write.Parameters["$revision"].Value = observation.PhotographRevision;
        write.Parameters["$state"].Value = (int)state;
        write.Parameters["$diagnostic"].Value = (object?)(int?)failure ?? DBNull.Value;
        write.Parameters["$utc"].Value = Now();
        write.Parameters["$content"].Value = observation.ContentVersion;
        write.Parameters["$orientation"].Value = observation.Orientation;
        write.Parameters["$representation"].Value = (object?)representation ?? DBNull.Value;
        write.ExecuteNonQuery();
        return RecognitionWriteResult.Saved;
    }

    /// <summary>Creates one reusable parameterized upsert per photo transaction.</summary>
    private static SqliteCommand CreateRecognitionWrite(SqliteConnection db, SqliteTransaction tx) =>
        Command(db, tx, """
            INSERT INTO RecognitionProcessing(RecognitionProviderId,FaceOccurrenceId,RecognitionProcessingVersionId,
                PhotographRevision,State,Diagnostic,UpdatedUtc,ContentVersion,EffectiveOrientation,Representation)
            VALUES($provider,$face,$version,$revision,$state,$diagnostic,$utc,$content,$orientation,$representation)
            ON CONFLICT(RecognitionProviderId,FaceOccurrenceId) DO UPDATE SET
                RecognitionProcessingVersionId=excluded.RecognitionProcessingVersionId,
                PhotographRevision=excluded.PhotographRevision,State=excluded.State,Diagnostic=excluded.Diagnostic,
                UpdatedUtc=excluded.UpdatedUtc,ContentVersion=excluded.ContentVersion,
                EffectiveOrientation=excluded.EffectiveOrientation,Representation=excluded.Representation
            """, [
            ("$provider", null), ("$face", null), ("$version", null), ("$revision", null), ("$state", null),
            ("$diagnostic", null), ("$utc", null), ("$content", null), ("$orientation", null), ("$representation", null)
        ]);

    /// <summary>Retrieves a previously recorded version, retaining the compare-and-swap token for obsolete attempts.</summary>
    private static RecognitionProcessing ReadRecognitionProcessing(SqliteConnection db, SqliteTransaction tx, Guid providerId,
        RecognitionObservation observation)
    {
        using var cmd = Command(db, tx, """
            SELECT RecognitionProcessingVersionId,ContentVersion,EffectiveOrientation,State,Diagnostic,UpdatedUtc,Representation IS NOT NULL
            FROM RecognitionProcessing WHERE RecognitionProviderId=$provider AND FaceOccurrenceId=$face
            """, [("$provider", Bytes(providerId)), ("$face", Bytes(observation.FaceOccurrenceId))]);
        using var row = cmd.ExecuteReader();
        return row.Read() ? ReadRecognitionState(row, 0, observation) : new(RecognitionProcessingState.Missing);
    }

    /// <summary>Interprets the shared projection without materializing representations.</summary>
    private static RecognitionProcessing ReadRecognitionState(SqliteDataReader row, int i, RecognitionObservation observation) =>
        row.IsDBNull(i) ? new(RecognitionProcessingState.Missing) :
            new(!row.IsDBNull(i + 1) && row.GetInt64(i + 1) == observation.ContentVersion &&
                !row.IsDBNull(i + 2) && row.GetInt32(i + 2) == observation.Orientation
                ? (RecognitionProcessingState)row.GetInt32(i + 3) : RecognitionProcessingState.Obsolete,
                Id((byte[])row[i]), row.GetInt64(i + 5), row.IsDBNull(i + 4) ? null : (RecognitionFailure)row.GetInt32(i + 4))
                { HasRepresentation = row.GetBoolean(i + 6) };

    /// <summary>Reads the generation or rejects an unknown provider inside the caller's snapshot.</summary>
    private static long RequireRecognitionProvider(SqliteConnection db, SqliteTransaction tx, Guid providerId) =>
        Scalar(db, tx, "SELECT PurgeGeneration FROM RecognitionProvider WHERE RecognitionProviderId=$provider",
            ("$provider", Bytes(providerId))) is long value
            ? value : throw new KeyNotFoundException("Fournisseur technique non enregistré dans le catalogue.");

    /// <summary>Purges at most one requested batch of a registered provider's technical rows.</summary>
    /// <exception cref="KeyNotFoundException">The provider is not registered in this catalog.</exception>
    public int PruneRecognitionProcessing(Guid providerId, int limit, CancellationToken token = default)
    {
        return PruneRecognition(providerId, limit, invalidate: false, token);
    }

    /// <summary>Prunes a provider batch and invalidates every earlier publication observation atomically.</summary>
    public int InvalidateRecognitionProcessing(Guid providerId, int limit, CancellationToken token = default) =>
        PruneRecognition(providerId, limit, invalidate: true, token);

    /// <summary>Separates no-op maintenance from a durable invalidation, even for an empty batch.</summary>
    private int PruneRecognition(Guid providerId, int limit, bool invalidate, CancellationToken token)
    {
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        return Write((db, tx) =>
        {
            long generation = RequireRecognitionProvider(db, tx, providerId);
            if (invalidate)
                Execute(db, tx, "UPDATE RecognitionProvider SET PurgeGeneration=$next WHERE RecognitionProviderId=$provider",
                    ("$next", checked(generation + 1)), ("$provider", Bytes(providerId)));
            return Execute(db, tx, """
                DELETE FROM RecognitionProcessing WHERE RecognitionProviderId=$provider AND FaceOccurrenceId IN (
                    SELECT FaceOccurrenceId FROM RecognitionProcessing WHERE RecognitionProviderId=$provider
                    ORDER BY FaceOccurrenceId LIMIT $limit)
                """, ("$provider", Bytes(providerId)), ("$limit", limit));
        }, token, deleted => invalidate || deleted != 0);
    }
}
