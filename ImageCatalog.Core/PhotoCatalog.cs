namespace ImageCatalog.Core;

/// <summary>Locates a user-selected catalog independently of the persistence and desktop implementations.</summary>
public interface ICatalogLocation
{
    /// <summary>Gets the previously validated catalog path, if configured.</summary>
    string? GetPath();

    /// <summary>Saves a path after successful validation.</summary>
    void SetPath(string path);
}

/// <summary>Describes the status of an original independently of its indexed contents.</summary>
public enum PhotographAvailability { Available, Missing, Unavailable }

/// <summary>Distinguishes a stored portrait from a pending or currently unavailable extraction.</summary>
public enum PortraitAvailability { Stored, Missing, Unavailable }

/// <summary>Describes the last observation of a photographic companion.</summary>
public enum CatalogMetadataState { Absent, Valid, Invalid, Ambiguous, Inaccessible, Changed }

/// <summary>Contains indexed information without loading original images or portrait BLOBs.</summary>
public sealed record IndexedPhotograph(Guid PhotographId, long PhotographRowId, long StorageRootId,
    string RelativePath, string? Title, string? Description, string? CaptureDate, PhotographAvailability Availability,
    CatalogMetadataState MetadataState, long? CurrentDetectionId);

/// <summary>Combines independent text queries and exact relational search filters.</summary>
public sealed record PhotographQuery(string? Text = null, string? Title = null, string? Description = null,
    IReadOnlyList<string>? Keywords = null, IReadOnlyList<Guid>? PersonIds = null, string? FromDate = null,
    string? ToDate = null, long? StorageRootId = null, bool? HasDetection = null,
    PhotographAvailability? Availability = null, long AfterRowId = 0, int Limit = 100);

/// <summary>Searches photographs using the permanent index.</summary>
public interface IPhotographCatalog
{
    /// <summary>Returns a page of photographs in stable row order.</summary>
    IReadOnlyList<IndexedPhotograph> Search(PhotographQuery query);
}

/// <summary>Distinguishes principal names from retained and alternative name variants.</summary>
public enum PersonNameType { Preferred, Former, Alias, Nickname, SpellingVariant }

/// <summary>Contains one name of a person whose identity is independent of spelling.</summary>
public sealed record CatalogPersonName(Guid PersonNameId, Guid PersonId, string DisplayName, string? FirstName,
    string? LastName, bool IsPrimary, PersonNameType NameType, string? ValidFrom = null, string? ValidTo = null);

/// <summary>Describes the origin of a supplied external label without asserting a person's identity.</summary>
public sealed record ExternalPersonAnnotation(string Name, string Source, Guid? ExplicitPersonId = null);

/// <summary>Represents a suggestion for user confirmation, including competing matches.</summary>
public sealed record PersonNameSuggestion(Guid PersonId, string DisplayName, PersonNameType NameType, bool ExplicitMatch);
