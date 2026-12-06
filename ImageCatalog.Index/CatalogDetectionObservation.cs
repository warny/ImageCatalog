using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>Binds deferred detection work to one original and one catalog row version.</summary>
public sealed record CatalogDetectionObservation(Guid PhotographId, long Revision, SourceStamp SourceStamp,
    StorageRoot Root, string RelativePath, Guid? CurrentDetectionId);

public sealed partial class CatalogStore
{
    /// <summary>Verifies the captured identity, source and storage location under a SQLite transaction.</summary>
    private static void RequireObservationLocation(SqliteConnection db, SqliteTransaction tx, CatalogDetectionObservation observation)
    {
        if (Scalar(db, tx, """
            SELECT 1 FROM Photograph p JOIN StorageRoot r USING(StorageRootId)
            WHERE p.PhotographId=$id AND p.Revision=$revision AND p.FileLength=$length AND p.LastWriteUtc=$stamp
                AND p.StorageRootId=$root AND p.PathKey=$relative AND r.PathKey=$rootPath
            """, ("$id", Bytes(observation.PhotographId)), ("$revision", observation.Revision),
            ("$length", observation.SourceStamp.Length), ("$stamp", observation.SourceStamp.ModifiedTicks),
            ("$root", Bytes(observation.Root.StorageRootId)), ("$relative", PathKey(observation.RelativePath)),
            ("$rootPath", PathKey(observation.Root.RootPath))) is null)
            throw StaleObservation();
    }

    /// <summary>Publishes deferred work against its captured observation, never against a newly resolved path.</summary>
    public IReadOnlyList<IndexedOccurrence> PublishDetection(CatalogDetectionObservation observation, PhotoFaceDetection detection) =>
        PublishDetection(observation, detection, null);

    /// <summary>Publishes deferred detection and, when supplied, ties it to indexed companion bytes.</summary>
    internal IReadOnlyList<IndexedOccurrence> PublishDetection(CatalogDetectionObservation observation, PhotoFaceDetection detection,
        byte[]? xmpHash, byte[]? replacedXmpVersion = null)
    {
        var path = System.IO.Path.Combine(observation.Root.RootPath, observation.RelativePath);
        if (observation.SourceStamp != detection.Stamp ||
            PathKey(System.IO.Path.GetFullPath(detection.Path)) != PathKey(path))
            throw StaleObservation();
        return ImportDetection(observation.PhotographId, detection, observation.Revision, xmpHash: xmpHash, observed: observation, replacedXmpVersion: replacedXmpVersion);
    }
}
