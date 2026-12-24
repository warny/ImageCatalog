using System.IO;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Infrastructure;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Resolves references or restores companions photograph by photograph, without any model.</summary>
internal sealed class OfflineMetadataRun(AnalysisSession session, ReferenceReport report, CatalogReconciler catalog)
{
    /// <summary>Processes the whole selection, then reports the individual failures together.</summary>
    public async Task RunAsync()
    {
        var files = session.Request.Files;
        int done = 0, errors = 0;
        string? firstError = null;
        foreach (var path in files)
        {
            session.Token.ThrowIfCancellationRequested();
            bool changed = false;
            try
            {
                var result = await ProcessAsync(path);
                changed = result.Changed && !session.Preferences.DryRun;
                await catalog.ReconcileAsync(path, result, session.Token);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                System.Xml.XmlException or System.Text.Json.JsonException or ImageMagick.MagickException or SqliteException)
            {
                report.Errors++;
                errors++;
                firstError ??= ex.Message;
                FailureHistory.Shared.Report(ex, session.Request.Restoration == null ? "Résolution des références" : "Reconstitution XMP", path);
                session.Diagnostic(ex.Message);
            }
            done++;
            session.Progress.Report(new(AnalysisPhase.Write, files.Count, done, files.Count, path,
                100 * done / files.Count, FileChanged: changed));
        }
        if (errors > 0) throw new InvalidDataException($"{errors} photographie(s) non traitée(s). {firstError}");
    }

    /// <summary>Applies the requested operation and counts its effect.</summary>
    private async Task<SidecarWriteResult> ProcessAsync(string path)
    {
        var request = session.Request;
        bool simulate = session.Preferences.DryRun;
        bool created = false;
        SidecarWriteResult result;
        if (request.Restoration is { } mode)
        {
            var restored = await session.Cache.RestoreAsync(path, mode, simulate, session.Token);
            session.Diagnostic($"{Path.GetFileName(path)} · {restored.Outcome} · {string.Join(", ", restored.Details)}");
            created = restored.Outcome == "Créé";
            result = restored.Result;
        }
        else result = await session.Cache.ProcessReferencesAsync(path, null, session.Preferences.Model, request.Instruction, session.Token, simulate);

        request.History?.RecordResult(path, result, simulate);
        if (created) report.Created++;
        else if (result.Changed) report.Modified++;
        else report.Unchanged++;
        return result;
    }
}
