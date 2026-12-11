using ImageCatalog.Core;

namespace ImageCatalog.Index;

/// <summary>A catalog photograph and the registered root and path observed at campaign start.</summary>
public sealed record RecognitionScopePhoto(Guid PhotographId, StorageRoot Root, string Path);

public sealed partial class CatalogStore
{
    /// <summary>Captures stored photograph identifiers using registered roots and directory boundaries.</summary>
    public IReadOnlyList<RecognitionScopePhoto> CaptureRecognitionScope(string? directory = null,
        bool recursive = false, StorageRoot? root = null, CancellationToken token = default)
    {
        if (directory is not null) directory = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(directory));
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        if (Scalar(db, tx, "SELECT CatalogId FROM CatalogInfo WHERE Singleton=1") is not byte[] id || Id(id) != CatalogId)
            throw new InvalidDataException("Le catalogue connecté a changé.");
        using var command = Command(db, tx, """
            SELECT p.PhotographId,r.StorageRootId,r.RootPath,p.RelativePath
            FROM Photograph p JOIN StorageRoot r USING(StorageRootId)
            WHERE $root IS NULL OR r.StorageRootId=$root ORDER BY p.PhotographRowId
            """, [("$root", root is null ? null : Bytes(root.StorageRootId))]);
        using var rows = command.ExecuteReader();
        var result = new List<RecognitionScopePhoto>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            string path = System.IO.Path.Combine(rows.GetString(2), rows.GetString(3));
            string parent = System.IO.Path.GetDirectoryName(path)!;
            if (directory is not null && (recursive ? !ContainsPath(directory, parent) :
                System.IO.Path.GetRelativePath(directory, parent) != ".")) continue;
            result.Add(new(Id((byte[])rows[0]), new(Id((byte[])rows[1]), rows.GetString(2)), path));
        }
        return result.AsReadOnly();
    }

    /// <summary>Lists registered providers that declare a searchable representation contract.</summary>
    public IReadOnlyList<string> GroupingProviderIdentities()
    {
        using var db = Connect(readOnly: true);
        using var command = Command(db, null, """
            SELECT TechnicalIdentity FROM RecognitionProvider WHERE RepresentationDimensions IS NOT NULL ORDER BY TechnicalIdentity
            """, []);
        using var rows = command.ExecuteReader();
        var result = new List<string>();
        while (rows.Read()) result.Add(rows.GetString(0));
        return result.AsReadOnly();
    }
}
