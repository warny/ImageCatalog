using System.IO;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Infrastructure;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Detects faces without semantic analysis and separates detection failures from save failures.</summary>
internal sealed class FaceDetectionRun(AnalysisSession session, FaceDetectionService service)
{
    private int saveErrors;
    private string? firstSaveError;

    /// <summary>Detects, optionally saves, then publishes the results that are still valid.</summary>
    public async Task RunAsync()
    {
        var files = session.Request.Files;
        session.Progress.Report(new(AnalysisPhase.DetectFaces, files.Count, 0, files.Count, null, 0));
        var results = await service.DetectAsync(files, session.Token, (path, count) =>
            session.Progress.Report(new(AnalysisPhase.DetectFaces, files.Count, count, files.Count, path,
                int.Min(99, (int)(100L * count / files.Count)))));
        var verified = results.Select(Verify).ToArray();
        session.Token.ThrowIfCancellationRequested();
        if (!session.Preferences.DryRun && session.SavesDetections)
            for (int i = 0; i < verified.Length; i++)
                verified[i] = await SaveAsync(verified[i]);
        session.Token.ThrowIfCancellationRequested();
        verified = verified.Select(Verify).ToArray();
        session.PublishFaces(verified);
        Report(verified);
    }

    /// <summary>Saves one detection and invalidates it when the catalog could not record it.</summary>
    private async Task<FaceDetectionOutcome> SaveAsync(FaceDetectionOutcome item)
    {
        if (item.Detection is not { } photo) return item;
        bool indexed = false;
        try
        {
            await session.IndexDetectionAsync(photo, session.Token);
            indexed = true;
            await session.SaveCompanionAsync(photo, session.Token);
            return item;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException
            or SqliteException or ImageMagick.MagickException)
        {
            string operation = indexed ? "cache XMP" : "catalogue";
            saveErrors++;
            FailureHistory.Shared.Report(ex, "Sauvegarde des visages", photo.Path, operation);
            var message = $"{photo.Path} : sauvegarde ({operation}) : {ex.Message}";
            firstSaveError ??= message;
            session.Diagnostic(message);
            return indexed ? item : new(photo.Path, null, message);
        }
    }

    /// <summary>Publishes individual diagnostics and the final summary.</summary>
    private void Report(FaceDetectionOutcome[] outcomes)
    {
        var errors = outcomes.Where(item => item.Error is not null).ToArray();
        foreach (var item in errors) session.Diagnostic($"{item.Path} : {item.Error}");
        session.Progress.Report(new(AnalysisPhase.Complete, outcomes.Length, outcomes.Length, outcomes.Length, null, 100,
            Faces: outcomes.Sum(item => item.Detection?.Faces.Count ?? 0), FaceErrors: errors.Length,
            FirstFaceError: errors.FirstOrDefault() is { } first ? $"{first.Path} : {first.Error}" : null,
            FaceSaveErrors: saveErrors, FirstFaceSaveError: firstSaveError));
    }

    /// <summary>Rejects results invalidated between an individual detection and the end of the batch.</summary>
    private static FaceDetectionOutcome Verify(FaceDetectionOutcome item)
    {
        if (item.Detection is not { } photo) return item;
        try
        {
            return SourceStamp.Read(photo.Path) == photo.Stamp ? item :
                new(item.Path, null, "Image modifiée depuis la détection.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FailureHistory.Shared.Report(ex, "Vérification du visage", item.Path);
            return new(item.Path, null, ex.Message);
        }
    }
}
