using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Faces;
using ImageCatalog.Formats;

namespace ImageCatalog.Cli;

/// <summary>Detects faces without semantic analysis and emits one JSON report.</summary>
internal sealed class FacesOnlyCommand(Options options, XmpFaceCache cache, CachedFaceDetector<YuNetFaceDetector> detector,
    ThumbnailProvidersConfiguration thumbnails, CancellationToken token)
{
    private int saved, unchanged, saveErrors;

    /// <summary>Runs the detection, then the optional cache and diagnostic exports.</summary>
    public async Task<int> RunAsync(string[] files)
    {
        var results = (await new FaceDetectionService(detector).DetectAsync(files, token)).ToArray();
        if (options.SaveFaceCache) await SaveAsync(results);
        if (options.FaceDiagnostics is { } output) await ExportAsync(results, Path.GetFullPath(output));
        var successful = results.Where(item => item.Detection is not null).ToArray();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Photos = results.Length, Successful = successful.Length, WithFaces = successful.Count(item => item.Detection!.Faces.Count != 0),
            WithoutFaces = successful.Count(item => item.Detection!.Faces.Count == 0),
            Failed = results.Length - successful.Length, Faces = successful.Sum(item => item.Detection!.Faces.Count), Results = results,
            Reused = detector.Reused, Inferred = detector.Inferred, Saved = saved, Unchanged = unchanged, SaveErrors = saveErrors
        }));
        return successful.Length == results.Length && saveErrors == 0 ? 0 : 1;
    }

    /// <summary>Saves every successful detection and counts individual failures.</summary>
    private async Task SaveAsync(IEnumerable<FaceDetectionOutcome> results)
    {
        foreach (var item in results)
        {
            if (item.Detection is not { } photo) continue;
            try
            {
                if ((await cache.SaveAsync(photo, token)).Changed) saved++;
                else unchanged++;
            }
            catch (Exception ex) when (CommandScope.IsFileFailure(ex))
            {
                saveErrors++;
                Console.Error.WriteLine($"{item.Path} : sauvegarde du cache XMP : {ex.Message}");
            }
        }
    }

    /// <summary>Exports one SVG per decoded photograph, numbered by its position in the batch.</summary>
    private async Task ExportAsync(FaceDetectionOutcome[] results, string destination)
    {
        if (thumbnails.ContainsDirectory(destination))
            throw new ArgumentException("Le répertoire configuré de miniatures est en lecture seule.");
        RejectLinks(destination);
        Directory.CreateDirectory(destination);
        for (int i = 0; i < results.Length; i++)
            if (results[i].Detection is { } photo)
                await FaceDiagnosticWriter.WriteAsync(photo, Path.Combine(destination, $"face-{i + 1:D6}.svg"), token);
    }

    /// <summary>Refuses an export that would follow a link in any existing ancestor.</summary>
    private static void RejectLinks(string destination)
    {
        for (var directory = new DirectoryInfo(destination); directory is not null; directory = directory.Parent)
            if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Lien interdit dans le répertoire de diagnostic : {directory.FullName}");
    }
}
