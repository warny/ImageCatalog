namespace ImageCatalog.Core;

/// <summary>Defines explicit, transactional person edits independently of SQLite and WPF.</summary>
public interface ICatalogPeopleEditor
{
    /// <summary>Atomically attaches or moves one observed mixed selection.</summary>
    void AssignFaces(Guid target, IReadOnlyList<CatalogOccurrenceSummary> observed, CancellationToken token = default);

    /// <summary>Changes the lifecycle of the reviewed identity under an optimistic fence.</summary>
    void ChangePersonState(PersonStateReview review, PersonState state, CancellationToken token = default);

    /// <summary>Permanently removes the reviewed identity and its absorbed sources.</summary>
    void DeletePerson(PersonStateReview review, CancellationToken token = default);

    /// <summary>Creates a distinct person and optionally confirms the supplied anonymous faces.</summary>
    Guid CreatePersonWithFaces(string? name, IReadOnlyList<Guid> faces);

    /// <summary>Confirms the supplied anonymous occurrences for an existing person.</summary>
    void AssociateFaces(Guid person, IReadOnlyList<Guid> faces);

    /// <summary>Removes the selected associations without deleting occurrences.</summary>
    void DissociateMany(IReadOnlyList<Guid> associations);

    /// <summary>Moves selected associations to a different person.</summary>
    void ReassignMany(Guid target, IReadOnlyList<Guid> associations);

    /// <summary>Moves the selected source associations to a new person.</summary>
    Guid SplitPerson(Guid source, string? name, IReadOnlyList<Guid> associations);

    /// <summary>Combines two identities into the explicitly selected destination.</summary>
    void MergePeople(Guid source, Guid target);

    /// <summary>Promotes or removes a selected name entry.</summary>
    void EditPersonName(Guid person, Guid name, bool remove);

    /// <summary>Changes the spelling of an alias while retaining its identifier and type.</summary>
    void RenamePersonAlias(Guid person, Guid name, string displayName);

    /// <summary>Sets or clears the exclusion of occurrences from the review queue.</summary>
    void SetFacesIgnored(IReadOnlyList<Guid> faces, bool ignore);

    /// <summary>Sets or clears the representative occurrence of one person.</summary>
    void SetRepresentative(Guid personId, Guid? faceOccurrenceId);
}

/// <summary>Identifies an active person's editable profile and saved name history.</summary>
public sealed record PersonMergeProfile(Guid PersonId, string? PrimaryName, string? BirthDate, string? Notes,
    Guid? RepresentativeFaceOccurrenceId, IReadOnlyList<string> Names, int Photos, int Occurrences, int HistoricalAssociations);

/// <summary>Captures a read-only decision sheet and optimistic token for a proposed merge.</summary>
public sealed record PersonMergePreview(Guid CatalogId, int CatalogPrefix, PersonMergeProfile Source, PersonMergeProfile Target,
    int SharedPhotos, int DistinctPhotos, int RedundantWholePhotos, string Reference)
{
    public long? SuggestionEpoch { get; init; }
    public PersonState SourceState { get; init; }
    public PersonState TargetState { get; init; }
    public bool BirthDateConflict => Source.BirthDate is not null && Target.BirthDate is not null && Source.BirthDate != Target.BirthDate;
    public bool NotesConflict => Source.Notes is not null && Target.Notes is not null && Source.Notes != Target.Notes;
    public bool PortraitConflict => Source.RepresentativeFaceOccurrenceId.HasValue && Target.RepresentativeFaceOccurrenceId.HasValue;
}

/// <summary>Lists the meaningful explicit choices for conflicting profile fields.</summary>
public enum PersonMergeChoice { Source, Target, Combine }

/// <summary>Groups the explicit decisions made from one preview.</summary>
public sealed record PersonMergeDecisions(PersonMergeChoice? BirthDate = null, PersonMergeChoice? Notes = null,
    PersonMergeChoice? Portrait = null, bool PreferSourceName = false);

/// <summary>Lists a merge or split recorded in the catalog journal.</summary>
public sealed record PersonOperationSummary(Guid OperationId, Guid SourcePersonId, Guid TargetPersonId,
    bool IsSplit, long CreatedUtc, bool IsUndone);

/// <summary>Identifies a validated catalog instance for an edit captured by the interface.</summary>
public sealed record PeopleCatalogIdentity(Guid CatalogId, int CatalogPrefix);

/// <summary>Records the ownership and applicability observed before selecting an association.</summary>
public sealed record PersonAssociationExpectation(Guid PersonAssociationId, Guid PersonId, Guid PhotographId,
    Guid? FaceOccurrenceId, Guid? DetectionId, bool? Ignored, bool AppliesToCurrentContent, long ContentVersion,
    Guid? CurrentDetectionId);

/// <summary>Requests a batch correction against immutable observations of the selected links.</summary>
public sealed record PersonAssociationChange(PeopleCatalogIdentity Catalog,
    IReadOnlyList<PersonAssociationExpectation> Associations, Guid? TargetPersonId);

/// <summary>Distinguishes committed changes that can invalidate people projections.</summary>
public enum CatalogPeopleChangeKind { Identity, Name, Association, Merge, Split, Portrait, Ignored, Detection, MergeUndone }

/// <summary>Describes one committed batch of changes to the people catalog.</summary>
public sealed record CatalogPeopleChange(CatalogPeopleChangeKind Kind, IReadOnlyList<Guid> PersonIds,
    IReadOnlyList<Guid> PhotographIds, IReadOnlyList<Guid> FaceOccurrenceIds, string? PhotographPath = null);

/// <summary>Human directory classification, independent of names, redirects and ignored faces.</summary>
public enum PersonState { Active, Unknown }

/// <summary>Captures the impact and exact version of a lifecycle change before confirmation.</summary>
public sealed record PersonStateReview(Guid Catalog, Guid Person, PersonState State, int Links, int Photos, string Version, int Confirmed, int WholePhotos, int Historical, int Redirects, string? Name);
