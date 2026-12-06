using ImageCatalog.Core;

namespace ImageCatalog.Index;

/// <summary>Contains one current result and the exact XMP evidence required when that result is dependent.</summary>
public sealed record CatalogFaceSnapshot(Guid PhotographId, PhotoFaceDetection? Detection,
    string? CompanionPath, SourceStamp? CompanionStamp, byte[]? CompanionHash);

public sealed partial class CatalogStore
{
    /// <summary>Resolves existing roots and reads current geometry in one read-only SQLite transaction.</summary>
    public CatalogFaceSnapshot? ReadFaceSnapshot(string path, SourceStamp stamp, string detector)
    {
        path = System.IO.Path.GetFullPath(path);
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        foreach (var root in ReadRoots(db, tx).Where(root => ContainsPath(root.RootPath, path)))
        {
            if (Find(db, tx, root, RelativePath(root, path)) is not { } photo) continue;
            var detection = photo.Stamp == stamp
                ? ReadCurrentDetection(db, tx, photo.PhotographId, path, stamp, detector, permitDependent: true)
                : null;
            if (detection is { XmpDependent: true } &&
                (photo.XmpPath is null || photo.XmpStamp is null || photo.XmpHash is null ||
                 photo.BoundXmpHash is null || !photo.XmpHash.AsSpan().SequenceEqual(photo.BoundXmpHash)))
                detection = null;
            return new(photo.PhotographId, detection, photo.XmpPath is { } relative
                ? System.IO.Path.Combine(root.RootPath, relative) : null, photo.XmpStamp, photo.BoundXmpHash);
        }
        return null;
    }

    /// <summary>Prevents passive fallback from displaying a known replaced companion version.</summary>
    public bool IsReplacedFaceSnapshot(Guid photographId, PhotoFaceDetection detection) => IsReplaced(photographId, detection);
}
