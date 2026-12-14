using System.Text.Json;
using System.Text.Json.Serialization;

namespace ImageCatalog.Index;

/// <summary>Describes the immutable thresholds for one local grouping campaign.</summary>
public sealed record PersonGroupingPolicy(string ProviderIdentity, double AdmissionThreshold = PersonGroupingPolicy.DefaultAdmission,
    double ReliableReferenceThreshold = PersonGroupingPolicy.DefaultReliableReference,
    double MinimumCandidateMargin = PersonGroupingPolicy.DefaultMargin,
    bool AllowNewPeopleWithoutReferences = false)
{
    public const double DefaultAdmission = .35, DefaultReliableReference = .40, DefaultMargin = .02;
    public const int AlgorithmVersion = 3;

    /// <summary>Loads the user-selected JSON configuration without accepting misspelled fields.</summary>
    public static PersonGroupingPolicy Load(string path)
    {
        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    /// <summary>Parses and validates the persisted policy.</summary>
    private static PersonGroupingPolicy Read(Stream stream)
    {
        var policy = JsonSerializer.Deserialize<PersonGroupingPolicy>(stream, new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException("Politique de regroupement absente.");
        policy.Validate();
        return policy;
    }

    /// <summary>Rejects thresholds outside the cosine and margin ranges.</summary>
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ProviderIdentity);
        if (!double.IsFinite(AdmissionThreshold) || AdmissionThreshold is < -1 or > 1 ||
            !double.IsFinite(ReliableReferenceThreshold) || ReliableReferenceThreshold is < -1 or > 1 ||
            ReliableReferenceThreshold < AdmissionThreshold || !double.IsFinite(MinimumCandidateMargin) ||
            MinimumCandidateMargin is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(AdmissionThreshold), "Seuils de regroupement incohérents.");
    }
}

/// <summary>Describes a person who actually prevented at least one new identity in this campaign.</summary>
public sealed record GroupingBlocker(Guid PersonId, string? Name, bool Unknown, int Current, int Usable,
    int References, string Reason);

/// <summary>Reports durable campaign outcomes without exposing face representations.</summary>
public sealed record PersonGroupingReport(PersonGroupingPolicy Policy, int Created, int Associated, int Fragile,
    int Ambiguous, int Protected, int Unchanged, int Review, int Unavailable, int Conflicts, int Invalidated,
    long Transactions, double SnapshotMilliseconds, double DecisionMilliseconds, double PublicationMilliseconds,
    bool Cancelled = false, int HumanConflicts = 0, int PeopleWithoutReferences = 0, int Deferred = 0,
    double ReferenceValidationMilliseconds = 0, int PeopleWithoutCurrentOccurrences = 0,
    int PeopleWithoutValidEmbeddings = 0, int PeopleWithoutAdmissibleAnchors = 0)
{
    public long Comparisons { get; init; }
    public int IncompleteCreations { get; init; }
    public long CurrentOccurrences { get; init; }
    public int UsableRepresentations { get; init; }
    public int AdmissibleReferences { get; init; }
    public int AnchoredPeople { get; init; }
    public int HumanReferences { get; init; }
    public int FounderReferences { get; init; }
    public int SolidReferences { get; init; }
    public int InvalidatedProofs { get; init; }
    [JsonIgnore]
    public IReadOnlyList<GroupingBlocker> Blockers { get; init; } = [];
}


/// <summary>Immutable grouping counters reported at photograph boundaries.</summary>
public sealed record PersonGroupingProgress(string Phase, int Examined, int? Total, int Created, int Associated,
    int Fragile, int Ambiguous, int Deferred);
