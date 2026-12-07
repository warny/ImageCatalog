namespace ImageCatalog.Core;

/// <summary>Defines explicit, transactional person edits independently of SQLite and WPF.</summary>
public interface ICatalogPeopleEditor
{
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
    public bool BirthDateConflict => Source.BirthDate is not null && Target.BirthDate is not null && Source.BirthDate != Target.BirthDate;
    public bool NotesConflict => Source.Notes is not null && Target.Notes is not null && Source.Notes != Target.Notes;
    public bool PortraitConflict => Source.RepresentativeFaceOccurrenceId.HasValue && Target.RepresentativeFaceOccurrenceId.HasValue;
}

/// <summary>Lists the meaningful explicit choices for conflicting profile fields.</summary>
public enum PersonMergeChoice { Source, Target, Combine }

/// <summary>Groups the explicit decisions made from one preview.</summary>
public sealed record PersonMergeDecisions(PersonMergeChoice? BirthDate = null, PersonMergeChoice? Notes = null,
    PersonMergeChoice? Portrait = null);

/// <summary>Lists a merge or split recorded in the catalog journal.</summary>
public sealed record PersonOperationSummary(Guid OperationId, Guid SourcePersonId, Guid TargetPersonId,
    bool IsSplit, long CreatedUtc, bool IsUndone);
