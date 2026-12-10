using ImageCatalog.FaceRecognition;
using ImageCatalog.Index;
using static ImageCatalog.Tests.RecognitionCatalogTests;

namespace ImageCatalog.Tests;

/// <summary>Exercises the numerical and SQLite similarity paths using only synthetic representations.</summary>
internal static class FaceSimilarityTests
{
    internal static readonly ProviderDescriptor Contract = new("similarity", "1", "fixture", new string('b', 64), 100, 1, 2);

    /// <summary>Checks extreme values, reference scores and detached snapshot behavior.</summary>
    internal static void Run(string root, Action<bool, string> assert)
    {
        CheckNumerics(assert);
        CheckSFaceDimensions(assert);
        CheckReferenceSearch(assert);
        string folder = Directory.CreateDirectory(Path.Combine(root, "similarity")).FullName;
        var store = CatalogStore.Create(Path.Combine(folder, "similarity.imc"));
        var registered = store.RegisterRecognitionProvider(Contract);
        var alternate = store.RegisterRecognitionProvider(new(Contract.Provider, "2", Contract.Model, Contract.Sha256, 100, 1, 2));
        var legacy = store.RegisterRecognitionProvider(new("legacy", "1", "fixture", Contract.Sha256, 100, 1));
        assert(store.ReadFaceSimilaritySnapshot(Contract.Identity).Count == 0 &&
            store.ReadFaceSimilaritySnapshot(Contract.Identity).Search(Guid.Empty, 1).Count == 0, "Empty similarity snapshot.");
        Reject<KeyNotFoundException>(() => store.ReadFaceSimilaritySnapshot("unknown"));
        Reject<InvalidOperationException>(() => store.ReadFaceSimilaritySnapshot(legacy.Descriptor.Identity));

        using var db = Connect(store.Path);
        RecognitionCatalogBenchmark.Seed(db, store.GetOrAddRoot(folder).StorageRootId, 15);
        var photos = store.ListRecognitionPhotographs(0, 15, out _).ToArray();
        var faces = new Guid[photos.Length];
        for (int i = 0; i < photos.Length; i++)
        {
            var photo = store.ReadRecognitionPhoto(registered.RecognitionProviderId, photos[i]);
            faces[i] = photo.Faces.Single().Observation.FaceOccurrenceId;
            RecognitionPrepared result = i == 6 ? new(faces[i], null, RecognitionFailure.OperationFailed) :
                new(faces[i], i == 3 ? [0, 1] : [1, 0]);
            store.PublishRecognitionPhoto(photo, [result]);
        }
        var separate = store.ReadRecognitionPhoto(alternate.RecognitionProviderId, photos[0]);
        store.PublishRecognitionPhoto(separate, [new(faces[0], [1, 0])]);
        var singleton = store.ReadFaceSimilaritySnapshot(alternate.Descriptor.Identity);
        var absentId = faces[1];
        assert(singleton.FindOccurrence(faces[0]) is not null && singleton.Search(faces[0], 5).Count == 0 &&
            singleton.FindOccurrence(absentId) is null && singleton.Search(absentId, 5).Count == 0,
            "An absent target is distinct from a current target with no eligible neighbors.");

        Execute(db, $"""
            UPDATE Photograph SET Title='Edited',Revision=Revision+1 WHERE PhotographId={SqlId(photos[0])};
            UPDATE FaceOccurrence SET IsIgnored=1 WHERE FaceOccurrenceId={SqlId(faces[7])};
            UPDATE Photograph SET CurrentDetectionId=NULL WHERE PhotographId={SqlId(photos[8])};
            UPDATE Photograph SET Availability=2 WHERE PhotographId={SqlId(photos[9])};
            UPDATE Photograph SET ContentVerificationPending=1 WHERE PhotographId={SqlId(photos[10])};
            UPDATE Photograph SET ContentVersion=ContentVersion+1 WHERE PhotographId={SqlId(photos[11])};
            UPDATE Photograph SET Orientation=6 WHERE PhotographId={SqlId(photos[12])};
            UPDATE RecognitionProcessing SET Representation=X'0000803F' WHERE FaceOccurrenceId={SqlId(faces[4])};
            UPDATE RecognitionProcessing SET Representation=X'0000807F0000803F' WHERE FaceOccurrenceId={SqlId(faces[5])};
            UPDATE RecognitionProcessing SET Representation=zeroblob(8) WHERE FaceOccurrenceId={SqlId(faces[13])};
            PRAGMA ignore_check_constraints=ON;
            UPDATE RecognitionProcessing SET Representation='not blob' WHERE FaceOccurrenceId={SqlId(faces[14])};
            PRAGMA ignore_check_constraints=OFF;
            """);
        long commits = store.WriteCount;
        var snapshot = store.ReadFaceSimilaritySnapshot(Contract.Identity);
        assert(snapshot.Count == 4 && snapshot.InvalidRepresentations == 4 && snapshot.CatalogId == store.CatalogId &&
            snapshot.FindOccurrence(faces[0])?.ContentVersion > 0 && snapshot.FindOccurrence(faces[0])?.ProcessingVersionId != Guid.Empty,
            "Only fresh, valid representations enter the snapshot. Invalid rows are counted separately.");
        var tied = new[] { faces[1], faces[2] }.Order().ToArray();
        assert(snapshot.Search(faces[0], 1).Single() is { } first && first.Occurrence.FaceOccurrenceId == tied[0] &&
            first.CatalogId == store.CatalogId && first.ProviderId == registered.RecognitionProviderId &&
            snapshot.Search(faces[0], 99, .5).Select(x => x.Occurrence.FaceOccurrenceId).SequenceEqual(tied) &&
            snapshot.Search(faces[0], 99).Last().Similarity == 0 &&
            snapshot.Search(Guid.NewGuid(), 3).Count == 0 && store.WriteCount == commits,
            "Top-K, strict self exclusion, thresholds, tie ordering and reuse are read-only and deterministic.");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Reject<OperationCanceledException>(() => snapshot.Search(faces[0], 2, token: cancellation.Token));
        Reject<ArgumentOutOfRangeException>(() => snapshot.Search(faces[0], 2, double.NaN));

        var writer = CatalogStore.Open(store.Path, integrityCheck: false);
        var concurrent = store.ReadFaceSimilaritySnapshot(Contract.Identity, default, () =>
        {
            Execute(db, $"UPDATE Photograph SET CurrentDetectionId=NULL WHERE PhotographId={SqlId(photos[3])}");
            writer.InvalidateRecognitionProcessing(registered.RecognitionProviderId, 1);
        });
        var after = store.ReadFaceSimilaritySnapshot(Contract.Identity);
        assert(concurrent.Count == snapshot.Count && concurrent.PurgeGeneration == snapshot.PurgeGeneration &&
            concurrent.FindOccurrence(faces[3]) is not null && after.Count < concurrent.Count &&
            after.PurgeGeneration == concurrent.PurgeGeneration + 1,
            "A writer between the registry and row reads cannot mix snapshots. Detached references remain historical.");
        var added = writer.ReadRecognitionPhoto(registered.RecognitionProviderId, photos[6]);
        writer.PublishRecognitionPhoto(added, [new(faces[6], [1, 0])]);
        assert(after.FindOccurrence(faces[6]) is null &&
            writer.ReadFaceSimilaritySnapshot(Contract.Identity).FindOccurrence(faces[6]) is not null,
            "An added representation appears only in a new snapshot.");
        writer.PruneRecognitionProcessing(registered.RecognitionProviderId, 1000);
        var pruned = store.ReadFaceSimilaritySnapshot(Contract.Identity);
        assert(pruned.Count == 0 && pruned.PurgeGeneration == after.PurgeGeneration && snapshot.Count == 4 &&
            store.ReadFaceSimilaritySnapshot(alternate.Descriptor.Identity).Count == 1,
            "Ordinary purge changes the next snapshot without a generation change or cross-provider effects.");
    }

    /// <summary>Tests the double-precision raw implementation against independent float32 normalization.</summary>
    private static void CheckNumerics(Action<bool, string> assert)
    {
        var axis = new SimilarityVector(Contract, [1, 0]);
        assert(axis.Cosine(new(Contract, [float.Epsilon, 0])) == 1 &&
            axis.Cosine(new(Contract, [-float.MaxValue, 0])) == -1 &&
            axis.Cosine(new(Contract, [0, float.Epsilon])) == 0 &&
            new SimilarityVector(Contract, [float.MaxValue, float.Epsilon]).Cosine(axis) == 1,
            "Colinearity, opposite directions, axes, extreme and subnormal values.");
        Reject<ArgumentException>(() => new SimilarityVector(Contract, [1]));
        Reject<ArgumentException>(() => new SimilarityVector(Contract, [0, 0]));
        Reject<ArgumentException>(() => new SimilarityVector(Contract, [float.NaN, 1]));
        Reject<ArgumentException>(() => new SimilarityVector(Contract, [1, float.NegativeInfinity]));
        Reject<ArgumentException>(() => axis.Cosine(new(new("other", "1", "fixture", Contract.Sha256, 100, 1, 2), [1, 0])));
        var random = new Random(712);
        double maximumError = 0;
        var source = new float[] { 1, 0 };
        var detached = new SimilarityVector(Contract, source);
        source[0] = 0;
        assert(detached.Cosine(axis) == 1, "The caller cannot mutate the stored vector.");
        for (int i = 0; i < 1000; i++)
        {
            float[] a = [(float)random.NextDouble(), (float)random.NextDouble()];
            float[] b = [(float)random.NextDouble(), (float)random.NextDouble()];
            var value = new SimilarityVector(Contract, a).Cosine(new(Contract, b));
            double an = double.Hypot(a[0], a[1]), bn = double.Hypot(b[0], b[1]);
            double reference = (double)(float)(a[0] / an) * (float)(b[0] / bn) +
                (double)(float)(a[1] / an) * (float)(b[1] / bn);
            maximumError = double.Max(maximumError, double.Abs(value - reference));
            if (!double.IsFinite(value) || value is < -1 or > 1) throw new InvalidDataException("Invalid score.");
        }
        assert(maximumError < 2e-7, "Float32 normalization is close to the raw double-norm strategy.");
        Console.WriteLine(FormattableString.Invariant($"R4a maximum float32-normalized score error: {maximumError:G6}"));
    }

    /// <summary>Exercises SFace-sized vectors against a scaled decimal reference and independent full sorting.</summary>
    private static void CheckSFaceDimensions(Action<bool, string> assert)
    {
        var provider = new ProviderDescriptor("numeric", "1", "fixture", Contract.Sha256, 100, 1, 128);
        var signed = Enumerable.Range(1, 128).Select(i => (i % 2 == 0 ? 1f : -1f) * i).ToArray();
        var close = signed.Select((x, i) => i == 31 ? x + .001f : x).ToArray();
        var cancellation = Enumerable.Repeat(1f, 128).ToArray();
        var nearOrthogonal = Enumerable.Range(0, 128).Select(i => i % 2 == 0 ? -1f : 1f).ToArray();
        nearOrthogonal[127] += .0001f;
        var extreme = Enumerable.Range(0, 128).Select(i => i % 3 == 0 ? float.MaxValue : -float.Epsilon).ToArray();
        var subnormal = Enumerable.Range(0, 128).Select(i => i % 2 == 0 ? float.Epsilon : -float.Epsilon).ToArray();
        (float[] Left, float[] Right)[] cases =
        [
            (signed, close), (signed, signed.Select(value => -value).ToArray()),
            (signed, signed.Select(value => 2 * value).ToArray()),
            (cancellation, nearOrthogonal), (extreme, subnormal), (subnormal, subnormal),
            (extreme, extreme.Select(value => -value).ToArray())
        ];
        double referenceError = 0, normalizedError = 0;
        var random = new Random(900);
        for (int i = 0; i < 507; i++)
        {
            var (left, right) = i < cases.Length ? cases[i] :
                (Enumerable.Range(0, 128).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray(),
                 Enumerable.Range(0, 128).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray());
            double raw = new SimilarityVector(provider, left).Cosine(new(provider, right));
            referenceError = double.Max(referenceError, double.Abs(raw - ReferenceCosine128(left, right)));
            normalizedError = double.Max(normalizedError, double.Abs(raw - NormalizedFloatCosine(left, right)));
            if (!double.IsFinite(raw) || raw is < -1 or > 1) throw new InvalidDataException("Invalid 128-dimensional score.");
        }
        assert(referenceError < 2e-14 && normalizedError < 2e-7,
            "128-dimensional scores remain finite and close to scaled decimal and normalized float32 references.");
        Console.WriteLine(FormattableString.Invariant($"R4a dim=128 pairs=507 decimal_max_error={referenceError:G8} normalized_float32_max_error={normalizedError:G8}"));

        var query = new SimilarityOccurrence(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, 1, Guid.NewGuid());
        var nearTies = Enumerable.Range(0, 16).Select(i =>
        {
            var vector = signed.ToArray();
            vector[63] += .001f * (i / 2 + 1);
            return (Occurrence: query with { FaceOccurrenceId = Guid.NewGuid() }, Values: vector);
        }).ToArray();
        var snapshot = new FaceSimilaritySnapshot(Guid.NewGuid(), Guid.NewGuid(), provider, 0,
            nearTies.Select(entry => (entry.Occurrence, new SimilarityVector(provider, entry.Values)))
                .Append((query, new(provider, signed))), 0);
        var expected = nearTies.OrderByDescending(entry => ReferenceCosine128(signed, entry.Values))
            .ThenBy(entry => entry.Occurrence.FaceOccurrenceId).Take(9).Select(entry => entry.Occurrence).ToArray();
        assert(snapshot.Search(query.FaceOccurrenceId, 9).Select(entry => entry.Occurrence).SequenceEqual(expected),
            "Close 128-dimensional scores and exact ties sort like the decimal full-ranking reference.");
    }

    /// <summary>Scales by each vector's largest component and accumulates the reference products in decimal.</summary>
    private static double ReferenceCosine128(float[] left, float[] right)
    {
        double leftScale = left.Max(x => double.Abs(x)), rightScale = right.Max(x => double.Abs(x));
        decimal dot = 0, lhs = 0, rhs = 0;
        for (int i = 0; i < left.Length; i++)
        {
            decimal a = (decimal)(left[i] / leftScale), b = (decimal)(right[i] / rightScale);
            dot += a * b;
            lhs += a * a;
            rhs += b * b;
        }
        return double.Clamp((double)dot / double.Sqrt((double)(lhs * rhs)), -1, 1);
    }

    /// <summary>Computes a dot product after independently rounding normalized components to float32.</summary>
    private static double NormalizedFloatCosine(float[] left, float[] right)
    {
        double normLeft = double.Sqrt(left.Sum(value => (double)value * value));
        double normRight = double.Sqrt(right.Sum(value => (double)value * value));
        return left.Zip(right).Sum(pair => (double)(float)(pair.First / normLeft) * (float)(pair.Second / normRight));
    }

    /// <summary>Checks the bounded queue against independent full sorting, including faces from the same photo.</summary>
    private static void CheckReferenceSearch(Action<bool, string> assert)
    {
        Guid photograph = Guid.NewGuid(), detection = Guid.NewGuid();
        var random = new Random(185);
        var data = Enumerable.Range(0, 100).Select(_ =>
        {
            float x = (float)(random.NextDouble() * 2 - 1), y = (float)(random.NextDouble() * 2 - 1);
            return (Occurrence: new SimilarityOccurrence(photograph, detection, Guid.NewGuid(), 1, 1, Guid.NewGuid()),
                Vector: new SimilarityVector(Contract, [x, y]), Expected: x / double.Hypot(x, y));
        }).ToArray();
        var target = new SimilarityOccurrence(photograph, detection, Guid.NewGuid(), 1, 1, Guid.NewGuid());
        var snapshot = new FaceSimilaritySnapshot(Guid.NewGuid(), Guid.NewGuid(), Contract, 0,
            data.Select(entry => (entry.Occurrence, entry.Vector)).Append((target, new(Contract, [1, 0]))), 0);
        var actual = snapshot.Search(target.FaceOccurrenceId, 17, .1);
        var expected = data.Where(entry => entry.Expected >= .1)
            .OrderByDescending(entry => entry.Expected).ThenBy(entry => entry.Occurrence.FaceOccurrenceId).Take(17).ToArray();
        assert(actual.Select(x => x.Occurrence).SequenceEqual(expected.Select(x => x.Occurrence)) &&
            actual.Zip(expected).All(pair => double.Abs(pair.First.Similarity - pair.Second.Expected) < 1e-14),
            "Exact top-K matches the full numerical reference, including other occurrences of the same photograph.");
    }

    /// <summary>Produces a fixture-only SQL literal using the catalog's UUID byte order.</summary>
    private static string SqlId(Guid id) => $"X'{Convert.ToHexString(id.ToByteArray(bigEndian: true))}'";

    /// <summary>Requires a specific exception without hiding unrelated failures.</summary>
    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidDataException($"Expected {typeof(T).Name}.");
    }
}
