using System.IO;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Infrastructure;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Keeps the connected catalog aligned with published companions without failing the publication.</summary>
internal sealed class CatalogReconciler(AnalysisSession session, ReferenceReport report)
{
    private readonly bool configured = !session.Preferences.DryRun && session.Preferences.ActiveCatalogPath != null;

    /// <summary>Retries missed indexing after restart using the content digest already verified by the writer.</summary>
    public async Task ReconcileAsync(string path, SidecarWriteResult result, CancellationToken token)
    {
        if (!configured || result.ContentHash == null) return;
        try
        {
            if (session.Indexing is not { } indexing) throw new IOException("Catalogue ou racine indisponible.");
            if (!result.Changed && !indexing.RequiresSynchronization(path, result.ContentHash)) return;
            await indexing.SynchronizeAsync(path, token);
            report.Indexed++;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException
            or InvalidOperationException or ImageMagick.MagickException)
        {
            FailureHistory.Shared.Report(ex, "Réconciliation du catalogue", path);
            report.CatalogErrors++;
            session.Diagnostic($"Compagnon validé, actualisation du catalogue en attente. {ex.Message}");
        }
    }
}
