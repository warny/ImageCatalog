using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Formats;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Exports the identities of a selection photograph by photograph from current catalog state.</summary>
    private sealed class PeopleSynchronization(CatalogStore store, PeopleExport policy, IProgress<string>? written,
        HashSet<Guid>? retained, long? epoch, PeopleSyncReport report, CancellationToken token)
    {
        private readonly XmpFaceCache cache = new(policy.Append);
        private (long Epoch, HashSet<Guid> Faces)? solid;

        /// <summary>Processes the selection until completion or cancellation and reports the shared I/O counters.</summary>
        public async Task RunAsync(IReadOnlyList<RecognitionScopePhoto> photos, Action<PeopleSyncReport>? progress)
        {
            foreach (var photo in photos)
            {
                if (!await TrySynchronizeAsync(photo)) break;
                report.Done++;
                progress?.Invoke(report);
            }
            report.Cancelled |= token.IsCancellationRequested;
            report.Scans = cache.TargetedScans;
            report.Reads = cache.Reads;
            report.Originals += cache.OriginalOpensForSave;
        }

        /// <summary>Isolates the failure of one photograph.</summary>
        /// <returns>False after a cancellation.</returns>
        private async Task<bool> TrySynchronizeAsync(RecognitionScopePhoto photo)
        {
            var changes = new XmpNameChanges();
            try
            {
                token.ThrowIfCancellationRequested();
                await SynchronizeAsync(photo, changes);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                report.Cancelled = true;
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                ImageMagick.MagickException or JsonException or System.Xml.XmlException or ArgumentException or FormatException or OverflowException)
            { ReportFailure(photo, changes, ex); }
            finally
            {
                report.HashBytes += changes.HashBytes;
                report.HashMilliseconds += changes.HashMilliseconds;
            }
            return true;
        }

        /// <summary>Publishes the authorized names under a double check of their catalog dependencies.</summary>
        private async Task SynchronizeAsync(RecognitionScopePhoto photo, XmpNameChanges changes)
        {
            var current = Capture(photo);
            if (epoch.HasValue && current.GroupingEpoch != epoch) throw new IOException("Associations modifiées avant synchronisation.");
            var desired = current.Links.Where(IsExported)
                .Select(link => new XmpIdentity(link.Name!, link.Occurrence, link.Person, link.Association)).ToArray();
            report.Excluded += current.Links.Length - desired.Length;
            if (desired.Any(link => link.Occurrence != null) && current.Detection is { } geometry &&
                (current.Width != null && geometry.Width != current.Width || current.Height != null && geometry.Height != current.Height))
                throw new InvalidDataException("Dimensions incompatibles avec la photographie.");
            var observation = JsonSerializer.Serialize(current);
            /// <summary>Checks only the effective dependencies of this publication.</summary>
            void Verify()
            {
                var latest = Capture(photo);
                if (epoch.HasValue && latest.GroupingEpoch != epoch || JsonSerializer.Serialize(latest) != observation) throw new IOException("Projection modifiée.");
            }
            var result = await cache.SyncNamesAsync(store.CatalogId, photo.Path, current.Stamp, current.Orientation,
                current.Detection, desired, policy.Identifiers, policy.Simulate, changes, Verify, token, current.Hash, policy.PublicIds);
            if (!result.Changed)
            {
                report.Unchanged++;
                return;
            }
            Count(changes);
            if (policy.Simulate) return;
            report.Bytes += result.PublishedBytes;
            written?.Report(photo.Path);
            Verify();
        }

        /// <summary>Selects the named links allowed by the policy or revalidated by the caller.</summary>
        private bool IsExported(ProjectedLink link) =>
            !link.Unknown && !link.Absorbed && !link.Ignored && !link.Conflict &&
            !string.IsNullOrWhiteSpace(link.Name) && (link.Face == null || link.Occurrence != null) &&
            (link.Confirmed ? policy.Human : link.ValidSolid || retained?.Contains(link.Association) == true);

        /// <summary>Refreshes the shared proof snapshot only after the grouping epoch changes.</summary>
        private PeopleProjection Capture(RecognitionScopePhoto photo)
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (policy.Solid != null && solid == null)
                    {
                        report.Transactions++;
                        solid = store.SolidFaces(policy.Solid, token);
                    }
                    report.Transactions++;
                    if (store.ProjectPeople(photo, solid) is { } observation) return observation;
                    solid = null;
                }
                throw new IOException("Reconnaissance modifiée en cours de lecture.");
            }
            finally { report.ProjectionMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
        }

        /// <summary>Counts the differences of a published or simulated document.</summary>
        private void Count(XmpNameChanges changes)
        {
            if (changes.Exists) report.Modified++;
            else report.Created++;
            if (changes.ReanalysisRequired) report.ReanalysisRequired++;
            report.Added += changes.Added;
            report.Replaced += changes.Replaced;
            report.Removed += changes.Removed;
        }

        /// <summary>Classifies a failure and keeps private values out of the shareable diagnostic.</summary>
        private void ReportFailure(RecognitionScopePhoto photo, XmpNameChanges changes, Exception error)
        {
            if (changes.Conflicts.Count > 0 || error is InvalidDataException)
            {
                report.Conflicts++;
                report.Details.AddRange(changes.Conflicts);
            }
            else if (error is IndexedAbsence || IsMissing(error)) report.Unavailable++;
            else if (error is IOException) report.Deferred++;
            else report.Failed++;
            string detail = error is IOException or InvalidDataException ? error.Message : error.GetType().Name;
            report.Diagnostics.Add($"{photo.PhotographId} · {Explain(photo, changes, error)} · {detail}");
        }

        /// <summary>Recognizes a file or directory that cannot be reached.</summary>
        private static bool IsMissing(Exception error) =>
            error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException;

        /// <summary>Gives the first applicable reason of a failure.</summary>
        private static string Explain(RecognitionScopePhoto photo, XmpNameChanges changes, Exception error)
        {
            if (error is IndexedAbsence) return "Absence déjà indexée";
            if (IsMissing(error))
                return !Directory.Exists(photo.Root.RootPath) ? "Racine indisponible" :
                    !File.Exists(photo.Path) ? "Original indisponible" : "Compagnon inaccessible";
            if (error is InvalidDataException && (changes.Conflicts.Count > 0 || error.Message.Contains("Provenance") ||
                error.Message.Contains("autre catalogue"))) return "Conflit de provenance";
            if (error is InvalidDataException or System.Xml.XmlException) return "Structure XMP ou géométrie incompatible";
            return error is IOException ? "Observation modifiée ou écriture différée" : "Document incompatible";
        }
    }
}
