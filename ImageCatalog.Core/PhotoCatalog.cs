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
public enum PortraitAvailability { Stored, Missing, Unavailable, OriginalVersionUnavailable, ExtractorOutdated }

/// <summary>Describes the last observation of a photographic companion.</summary>
public enum CatalogMetadataState { Absent, Valid, Invalid, Ambiguous, Inaccessible, Changed }

/// <summary>Contains indexed information without loading original images or portrait BLOBs.</summary>
public sealed record IndexedPhotograph(Guid PhotographId, long PhotographRowId, Guid StorageRootId,
    string RelativePath, string? Title, string? Description, string? CaptureDate, PhotographAvailability Availability,
    CatalogMetadataState MetadataState, Guid? CurrentDetectionId);

/// <summary>Combines independent text queries and exact relational search filters.</summary>
public sealed record PhotographQuery(string? Text = null, string? Title = null, string? Description = null,
    IReadOnlyList<string>? Keywords = null, IReadOnlyList<Guid>? PersonIds = null, string? FromDate = null,
    string? ToDate = null, Guid? StorageRootId = null, bool? HasDetection = null,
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

/// <summary>Binds scoped, confirmed naming data and its dependency fingerprint to one original version.</summary>
public sealed record ConfirmedPhotographContext(SourceStamp SourceStamp, IReadOnlyList<string> Names, string? DependencyKey,
    Guid? PhotographId = null, Guid? StorageRootId = null, string? RelativePath = null, long? Revision = null,
    Guid? CurrentDetectionId = null);

/// <summary>Summarizes a person without loading the representative image bytes.</summary>
public sealed record CatalogPersonSummary(Guid PersonId, string? PrimaryName, Guid? RepresentativeFaceOccurrenceId,
    long PhotographCount, long HistoricalPhotographCount = 0, Guid? ExplicitRepresentativeFaceId = null, long OccurrenceCount = 0)
{
    public long Candidacies { get; init; }
    public PersonState State { get; init; }
    public long FragileAssociations { get; init; }
    public long AssociationsToReview { get; init; }
    public long HumanConflicts { get; init; }
    public bool RequiresAssociationReview => FragileAssociations != 0 || AssociationsToReview != 0 || HumanConflicts != 0;
}

/// <summary>Captures the indexed original behind one face and its oriented geometry.</summary>
public sealed record FaceValidationSource(Guid PhotographId, Guid DetectionId, string Path, long ContentVersion,
    SourceStamp Stamp, int Orientation, int Width, int Height, bool VerifiedGeometry, PhotographAvailability Availability);

/// <summary>Defines stable database ordering before occurrence pagination.</summary>
public enum OccurrenceSort { Catalog, Chronological, Review }

/// <summary>Controls the displayed representation without changing occurrence selection.</summary>
public enum FaceValidationMode { Expanded, Faces, Photographs }

/// <summary>Projects a face record with typed internal IDs and its separate portable XMP identifier.</summary>
public sealed record CatalogOccurrenceSummary(Guid FaceOccurrenceId, Guid PhotographId, Guid DetectionId,
    string? XmpOccurrenceId, bool IsCurrent, bool IsIgnored, Guid? PersonId, bool HasPortrait,
    FaceRectangle Rectangle, float Confidence, PortraitAvailability PortraitAvailability, Guid? AssociationId = null, string? RelativePath = null, PersonAssociationExpectation? Expectation = null, string? PersonName = null, bool VerificationPending = false, long ContentVersion = 0)
{
    public Guid CatalogId { get; init; }
    public bool UnknownOwner { get; init; }
    public bool HasEvaluation { get; init; }
    public bool IncompleteCreation { get; init; }
    public bool CandidateRejected { get; init; }
    public bool CandidateResolved { get; init; }
    public double? Admission { get; init; }
    public double? Reliable { get; init; }
    public double? AnchorSimilarity { get; init; }
    public long? LinkModifiedUtc { get; init; }
    public FaceValidationSource? ValidationSource { get; init; }
    public AutomaticFaceStatus AutomaticStatus { get; init; }
    public double? AssociationSimilarity { get; init; }
    public bool IsHumanConfirmed { get; init; }
    public bool IsHumanAssociation { get; init; }
    public bool HasHumanConflict { get; init; }
    public bool CanAssociate => IsCurrent && !VerificationPending && !IsIgnored && PersonId is null;
}

/// <summary>Identifies automatic links and unassigned ambiguity separately from human ownership.</summary>
public enum AutomaticFaceStatus { None, Founder, Solid, Fragile, NeedsReview, Ambiguous, HistoricalAmbiguity, ReferencesUnavailable }

/// <summary>Filters face consultation independently by lifecycle and confirmed annotations.</summary>
public sealed record CatalogOccurrenceQuery(Guid? PhotographId = null, Guid? PersonId = null,
    bool? Current = null, bool? Anonymous = null, bool? Ignored = null, int Offset = 0, int Limit = 100, Guid? StorageRootId = null, string? FileName = null, bool? VerificationPending = null, string? FromDate = null, string? ToDate = null,
    OccurrenceSort Sort = OccurrenceSort.Catalog, Guid? FocusedOccurrence = null, Guid? ExactOccurrence = null, Guid? CandidatePerson = null, bool AmbiguousOnly = false);

/// <summary>Describes a storage root without probing the original filesystem.</summary>
public sealed record CatalogStorageRoot(Guid StorageRootId, string RootPath, long? LastAvailableUtc);

/// <summary>Resolves the indexed location and visual dimensions without accessing the original.</summary>
public sealed record CatalogPhotographLocation(Guid PhotographId, Guid StorageRootId, string RelativePath,
    string AbsolutePath, uint? Width, uint? Height, PhotographAvailability Availability, PersonPhotoAssociationState? AssociationState = null, long ContentVersion = 0);

/// <summary>Provides bounded read models for person and face interfaces without image data.</summary>
public interface ICatalogPeopleReader
{
    /// <summary>Lists a bounded page of registered roots without checking their availability.</summary>
    IReadOnlyList<CatalogStorageRoot> ListStorageRoots(int offset = 0, int limit = 100);

    /// <summary>Looks up the recorded full path and oriented dimensions of one photograph.</summary>
    CatalogPhotographLocation? PhotographLocation(Guid photographId);

    /// <summary>Pages persons, with primary name and separate portrait identifier.</summary>
    IReadOnlyList<CatalogPersonSummary> ListPeople(int offset = 0, int limit = 100);

    /// <summary>Lists all names of one person.</summary>
    IReadOnlyList<CatalogPersonName> PersonNames(Guid personId);

    /// <summary>Pages current or historical relational occurrences without loading BLOBs.</summary>
    IReadOnlyList<CatalogOccurrenceSummary> ListOccurrences(CatalogOccurrenceQuery query);

    /// <summary>Pages distinct photos associated with a person, including historical associations.</summary>
    IReadOnlyList<IndexedPhotograph> PersonPhotographs(Guid personId, long afterRowId = 0, int limit = 100);
}


/// <summary>Describes applicability independently of whether the original file is online.</summary>
public enum PersonPhotoAssociationState { Current, Historical, PendingVerification }
