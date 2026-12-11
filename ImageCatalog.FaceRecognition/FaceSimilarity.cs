namespace ImageCatalog.FaceRecognition;

/// <summary>Holds a validated raw vector and its double-precision norm for repeated comparisons.</summary>
public sealed class SimilarityVector
{
    private readonly float[] values;
    private readonly double norm;

    /// <summary>Copies and validates finite, nonzero values against the declared provider dimension.</summary>
    public SimilarityVector(ProviderDescriptor provider, ReadOnlySpan<float> values)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (values.Length != provider.RepresentationDimensions) throw new ArgumentException("Incompatible dimension.", nameof(values));
        this.values = values.ToArray();
        if (!provider.IsValidRepresentation(this.values)) throw new ArgumentException("Invalid representation.", nameof(values));
        Provider = provider;
        double squared = 0;
        foreach (double value in this.values) squared += value * value;
        norm = double.Sqrt(squared);
    }

    public ProviderDescriptor Provider { get; }

    /// <summary>Computes raw cosine for representations produced under an identical provider contract.</summary>
    public double Cosine(SimilarityVector other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Provider != other.Provider) throw new ArgumentException("Incompatible provider contract.", nameof(other));
        double product = 0;
        for (int i = 0; i < values.Length; i++) product += (double)values[i] * other.values[i];
        return double.Clamp(product / (norm * other.norm), -1, 1);
    }
}

/// <summary>Identifies the durable dependencies of one scored occurrence.</summary>
public sealed record SimilarityOccurrence(Guid PhotographId, Guid DetectionId, Guid FaceOccurrenceId,
    long ContentVersion, int EffectiveOrientation, Guid ProcessingVersionId);

/// <summary>Returns a raw score and durable references without returning a vector.</summary>
public sealed record SimilarityCandidate(Guid CatalogId, Guid ProviderId, SimilarityOccurrence Occurrence, double Similarity);

/// <summary>Owns a detached, point-in-time set of representations for one catalog and provider.</summary>
/// <remarks>References can become stale. A future publisher must verify them against the live catalog.</remarks>
public sealed class FaceSimilaritySnapshot
{
    private readonly Dictionary<Guid, (SimilarityOccurrence Occurrence, SimilarityVector Vector)> entries;

    /// <summary>Builds a reusable index of detached values and validates the shared contract.</summary>
    public FaceSimilaritySnapshot(Guid catalogId, Guid providerId, ProviderDescriptor provider, long purgeGeneration,
        IEnumerable<(SimilarityOccurrence Occurrence, SimilarityVector Vector)> entries, int invalidRepresentations)
    {
        (CatalogId, ProviderId, Provider, PurgeGeneration, InvalidRepresentations) =
            (catalogId, providerId, provider, purgeGeneration, invalidRepresentations);
        this.entries = entries.ToDictionary(entry => entry.Occurrence.FaceOccurrenceId);
        if (this.entries.Values.Any(entry => entry.Vector.Provider != provider))
            throw new ArgumentException("Incompatible provider contract.", nameof(entries));
    }

    public Guid CatalogId { get; }
    public Guid ProviderId { get; }
    public ProviderDescriptor Provider { get; }
    public long PurgeGeneration { get; }
    public int InvalidRepresentations { get; }
    public int Count => entries.Count;

    /// <summary>Returns the target dependencies, or null when the occurrence is absent from this snapshot.</summary>
    public SimilarityOccurrence? FindOccurrence(Guid occurrenceId) =>
        entries.TryGetValue(occurrenceId, out var entry) ? entry.Occurrence : null;

    /// <summary>Enumerates detached reference metadata without exposing representation values.</summary>
    public IEnumerable<SimilarityOccurrence> Occurrences => entries.Values.Select(entry => entry.Occurrence);

    /// <summary>Compares two occurrences from the same snapshot with no ranking or allocation.</summary>
    public double Compare(Guid left, Guid right) => entries[left].Vector.Cosine(entries[right].Vector);

    /// <summary>Finds exact neighbors using bounded top-K storage and stable occurrence-ID ordering for ties.</summary>
    public IReadOnlyList<SimilarityCandidate> Search(Guid occurrenceId, int count,
        double? minimum = null, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        if (minimum is { } threshold && (!double.IsFinite(threshold) || threshold is < -1 or > 1))
            throw new ArgumentOutOfRangeException(nameof(minimum));
        token.ThrowIfCancellationRequested();
        if (!entries.TryGetValue(occurrenceId, out var target)) return [];

        var best = new PriorityQueue<SimilarityCandidate, (double Score, Guid Id)>(WorstFirst);
        foreach (var (id, entry) in entries)
        {
            token.ThrowIfCancellationRequested();
            if (id == occurrenceId) continue;
            double score = target.Vector.Cosine(entry.Vector);
            if (score < minimum) continue;
            var rank = (score, id);
            if (best.Count < count)
                best.Enqueue(new(CatalogId, ProviderId, entry.Occurrence, score), rank);
            else if (best.TryPeek(out _, out var worst) && WorstFirst.Compare(rank, worst) > 0)
                best.EnqueueDequeue(new(CatalogId, ProviderId, entry.Occurrence, score), rank);
        }
        var result = new SimilarityCandidate[best.Count];
        for (int i = result.Length - 1; i >= 0; i--) result[i] = best.Dequeue();
        token.ThrowIfCancellationRequested();
        return Array.AsReadOnly(result);
    }

    private static readonly IComparer<(double Score, Guid Id)> WorstFirst =
        Comparer<(double Score, Guid Id)>.Create((left, right) =>
            left.Score != right.Score ? left.Score.CompareTo(right.Score) : right.Id.CompareTo(left.Id));
}
