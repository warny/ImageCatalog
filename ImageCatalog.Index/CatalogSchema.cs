using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    private static readonly (string Name, string Columns)[] InitialCatalogTables =
    [
        ("CatalogInfo", "CatalogId:BLOB Singleton:INTEGER Name:TEXT SchemaVersion:INTEGER CreatedUtc:INTEGER ModifiedUtc:INTEGER"),
        ("StorageRoot", "StorageRootId:INTEGER Name:TEXT RootPath:TEXT PathKey:TEXT LastAvailableUtc:INTEGER"),
        ("Photograph", "PhotographRowId:INTEGER PhotographId:BLOB StorageRootId:INTEGER RelativePath:TEXT PathKey:TEXT " +
            "FileName:TEXT FileLength:INTEGER LastWriteUtc:INTEGER ContentHash:BLOB Width:INTEGER Height:INTEGER " +
            "Orientation:INTEGER CaptureDate:TEXT Title:TEXT Description:TEXT DefaultTitle:TEXT " +
            "DefaultDescription:TEXT TitleLanguage:TEXT DescriptionLanguage:TEXT XmpRelativePath:TEXT " +
            "XmpFileLength:INTEGER XmpLastWriteUtc:INTEGER XmpContentHash:BLOB MetadataState:INTEGER " +
            "MetadataIndexedUtc:INTEGER Availability:INTEGER IndexedUtc:INTEGER CurrentDetectionId:INTEGER"),
        ("Detection", "DetectionId:INTEGER PhotographId:BLOB VersionKey:BLOB InferenceVersion:BLOB DetectorIdentity:TEXT " +
            "SourceLength:INTEGER SourceLastWriteUtc:INTEGER Width:INTEGER Height:INTEGER CreatedUtc:INTEGER " +
            "Origin:INTEGER OccurrenceCount:INTEGER"),
        ("FaceOccurrence", "FaceOccurrenceId:BLOB DetectionId:INTEGER PhotographId:BLOB XmpOccurrenceId:TEXT SortOrder:INTEGER " +
            "X:REAL Y:REAL Width:REAL Height:REAL Confidence:REAL RightEyeX:REAL RightEyeY:REAL LeftEyeX:REAL " +
            "LeftEyeY:REAL NoseX:REAL NoseY:REAL RightMouthX:REAL RightMouthY:REAL LeftMouthX:REAL LeftMouthY:REAL " +
            "IsIgnored:INTEGER"),
        ("FacePortrait", "FaceOccurrenceId:BLOB Image:BLOB Width:INTEGER Height:INTEGER Format:TEXT CreatedUtc:INTEGER " +
            "ExtractorVersion:TEXT"),
        ("Person", "PersonId:BLOB BirthDate:TEXT RepresentativeFaceOccurrenceId:BLOB Notes:TEXT CreatedUtc:INTEGER " +
            "ModifiedUtc:INTEGER"),
        ("PersonName", "PersonNameId:BLOB PersonId:BLOB FirstName:TEXT LastName:TEXT DisplayName:TEXT NormalizedName:TEXT " +
            "IsPrimary:INTEGER NameType:INTEGER CreatedUtc:INTEGER ValidFrom:TEXT ValidTo:TEXT"),
        ("PersonAssociation", "PersonAssociationId:BLOB PersonId:BLOB PhotographId:BLOB FaceOccurrenceId:BLOB Origin:INTEGER " +
            "ConfirmedUtc:INTEGER CreatedUtc:INTEGER ModifiedUtc:INTEGER"),
        ("Keyword", "KeywordId:INTEGER Name:TEXT NormalizedName:TEXT CreatedUtc:INTEGER"),
        ("PhotographKeyword", "PhotographId:BLOB KeywordId:INTEGER OriginalName:TEXT SortOrder:INTEGER"),
        ("PhotographSearch", "FileName: Title: Description: Keywords: Persons:"),
    ];

    /// <summary>Validates a supported schema version and its identity inside one SQLite snapshot.</summary>
    private static (int Version, Guid CatalogId) ValidateSchema(SqliteConnection db, SqliteTransaction tx)
    {
        if (Long(db, tx, "PRAGMA application_id") != ApplicationId)
            throw new InvalidDataException("Ce fichier SQLite n’est pas un catalogue ImageCatalog.");
        long version = Long(db, tx, "PRAGMA user_version");
        if (version is < 1 or > SchemaVersion)
            throw new InvalidDataException($"Version du catalogue non prise en charge : {version}.");

        foreach (var (name, initial) in InitialCatalogTables)
        {
            var columns = initial;
            if (name == "Photograph")
            {
                if (version >= 2) columns += " Revision:INTEGER TechnicalState:INTEGER CurrentDetectionDependsOnXmp:INTEGER";
                if (version >= 3) columns += " CurrentDetectionXmpHash:BLOB";
                if (version >= 4) columns += " ContentVersion:INTEGER ContentVerificationPending:INTEGER";
            }
            if (name == "PersonAssociation" && version >= 4) columns += " ConfirmedContentVersion:INTEGER";
            ValidateStructure(db, tx, name, name == "PhotographSearch" ? "virtual" : "table", columns);
        }
        if (version >= 3)
            ValidateStructure(db, tx, "ReplacedDetection", "table", "PhotographId:BLOB VersionKey:BLOB");
        if (version >= 4)
            ValidateStructure(db, tx, "ApplicablePersonAssociation", "view", "PersonAssociationId:BLOB PersonId:BLOB PhotographId:BLOB FaceOccurrenceId:BLOB");
        if (Long(db, tx, "SELECT count(*) FROM CatalogInfo") != 1 ||
            Scalar(db, tx, "SELECT CatalogId FROM CatalogInfo WHERE Singleton=1 AND SchemaVersion=$version",
                ("$version", version)) is not byte[] { Length: 16 } id)
            throw new InvalidDataException("Informations de catalogue incohérentes.");
        try { _ = Long(db, tx, "SELECT count(*) FROM PhotographSearch WHERE PhotographSearch MATCH 'validation'"); }
        catch (SqliteException ex) { throw new InvalidDataException("Index FTS5 incompatible.", ex); }
        return ((int)version, Id(id));
    }

    /// <summary>Checks the kind and exact declared column names and types of a catalog structure.</summary>
    private static void ValidateStructure(SqliteConnection db, SqliteTransaction tx, string name, string kind, string columns)
    {
        if (Scalar(db, tx, """
            SELECT 1 FROM pragma_table_list WHERE schema='main' AND name=$name AND type=$kind
                AND ($kind<>'table' OR strict=1)
            """, ("$name", name), ("$kind", kind)) is not long)
            throw new InvalidDataException($"Structure du catalogue absente ou incompatible : {name}.");

        using var command = Command(db, tx, "SELECT name,type FROM pragma_table_info($name,'main')", [("$name", name)]);
        using var rows = command.ExecuteReader();
        var expected = columns.Split(' ').ToHashSet(StringComparer.Ordinal);
        while (rows.Read())
            if (!expected.Remove(rows.GetString(0) + ":" + rows.GetString(1)))
                throw new InvalidDataException($"Colonne du catalogue incompatible : {name}.{rows.GetString(0)}.");
        if (expected.Count != 0)
            throw new InvalidDataException($"Colonnes du catalogue manquantes : {name}.");
    }
}
