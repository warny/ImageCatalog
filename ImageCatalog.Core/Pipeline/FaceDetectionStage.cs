namespace ImageCatalog.Core;

/// <summary>Detects and publishes the faces of the whole series before any semantic work.</summary>
internal sealed class FaceDetectionStage(PipelineDependencies dependencies, PipelineProgress progress)
{
    /// <summary>Runs the optional detection barrier.</summary>
    /// <returns>The detected source stamps, or null when detection is disabled.</returns>
    public async Task<IReadOnlyDictionary<string, SourceStamp>?> RunAsync(IReadOnlyList<string> files, bool dryRun, CancellationToken token)
    {
        if (dependencies.FaceDetection is not { } detection) return null;
        progress.ReportDetection(0, null);
        var detections = await detection.DetectAsync(files, token, (path, count) => progress.ReportDetection(count, path));
        var failure = detections.FirstOrDefault(item => item.Error is not null);
        if (failure is not null) throw new InvalidDataException($"Détection impossible pour {failure.Path} : {failure.Error}");
        var results = Array.AsReadOnly(detections.Select(item => item.Detection!).ToArray());
        var sources = results.ToDictionary(item => item.Path, item => item.Stamp, StringComparer.Ordinal);
        VerifySources(files, sources, token);
        dependencies.FacesDetected?.Invoke(results);
        if (!dryRun) await SaveAsync(results, token);
        return sources;
    }

    /// <summary>Checks every source and cancellation before publishing the batch.</summary>
    private static void VerifySources(IReadOnlyList<string> files, Dictionary<string, SourceStamp> sources, CancellationToken token)
    {
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            PipelineChecks.VerifySource(path, sources[path]);
        }
        token.ThrowIfCancellationRequested();
    }

    /// <summary>Persists the detections when the caller requested it.</summary>
    private async Task SaveAsync(IEnumerable<PhotoFaceDetection> results, CancellationToken token)
    {
        if (dependencies.SaveFace is not { } save) return;
        foreach (var photo in results) await save(photo, token);
    }
}
