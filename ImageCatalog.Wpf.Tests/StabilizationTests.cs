using System.Collections.Concurrent;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.ImageMetadata;

namespace ImageCatalog.Wpf.Tests;

/// <summary>Exercises the stabilization invariants with controlled I/O and a portable UI queue.</summary>
internal static partial class Program
{
    /// <summary>Tests one bounded retry, persistent instability and eviction during a concurrent read.</summary>
    private static async Task CheckStableMetadataAsync(string root)
    {
        string image = Path.Combine(root, "concurrent.jpg");
        string companion = image + ".xmp";
        File.WriteAllText(image, "image");
        File.WriteAllText(companion, "initial");
        int passes = 0;
        var retry = new ImageMetadataService((path, xmp, _) =>
        {
            string value = File.ReadAllText(xmp.Selected!);
            if (++passes == 1) File.AppendAllText(companion, "+");
            return Task.FromResult(new ConsultedMetadata(
                [new("Title", value, MetadataSource.SidecarXmp), new("Format", "JPEG", MetadataSource.File)], []));
        });
        var fresh = await retry.LoadAsync(image, new(companion), default);
        Assert(passes == 2 && fresh.Fields[0].Value == "initial+" && fresh.Warnings.Count == 0,
            "An unstable XMP read retries once and returns the verified version");

        passes = 0;
        var changing = new ImageMetadataService((path, _, _) =>
        {
            ++passes;
            File.AppendAllText(path, "!");
            return Task.FromResult(new ConsultedMetadata(
                [new("Title", "constant", MetadataSource.SidecarXmp), new("Format", "JPEG", MetadataSource.File)], []));
        });
        var partial = await changing.LoadAsync(image, new(companion), default);
        Assert(passes == 2 && partial.Fields.Single() is { Key: "Title", Source: MetadataSource.SidecarXmp } &&
            partial.Warnings.Single().Contains("modification", StringComparison.Ordinal),
            "An unstable image is withheld without losing independently verified XMP");
        await changing.LoadAsync(image, new(companion), default);
        Assert(passes == 4, "An unstable result is never cached");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var service = new ImageMetadataService(async (_, xmp, token) =>
        {
            string text = File.ReadAllText(xmp.Selected!);
            if (Interlocked.Increment(ref reads) == 1)
            {
                started.SetResult();
                await release.Task.WaitAsync(token);
            }
            return MakeMetadata(text);
        });
        var pending = service.LoadAsync(image, new(companion), default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        RewriteWithSameStamp(companion, "remplacé".Replace('é', 'e'));
        service.Invalidate([image]);
        release.SetResult();
        Assert((await pending).Fields.Single().Value == "remplace" && reads == 2,
            "A reader invalidated while running cannot publish or reinsert the previous content");
        Assert((await service.LoadAsync(image, new(companion), default)).Fields.Single().Value == "remplace" && reads == 2,
            "The verified retry is reused by an ordinary read");
    }

    /// <summary>Tests watcher, explicit pipeline notification and manual refresh as independent invalidation sources.</summary>
    private static void CheckMetadataInvalidationSources(string root) => MetadataContext.Run(async ui =>
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "metadata-signals")).FullName;
        string image = Path.Combine(directory, "photo.jpg");
        string unseen = Path.Combine(directory, "unseen.jpg");
        string companion = image + ".xmp";
        File.WriteAllText(image, "image");
        File.WriteAllText(unseen, "image");
        File.WriteAllText(companion, "alpha");
        int reads = 0;
        var service = new ImageMetadataService((_, sidecar, _) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(MakeMetadata(File.ReadAllText(sidecar.Selected!)));
        });
        var selection = new DirectorySelection(directory, [image, unseen]);
        using (var watched = new MetadataDirectory(service, () => true, ui))
        {
            watched.Open(selection);
            await watched.Indexing!;
            var model = watched.For(image);
            model.Realize();
            await WaitForMetadataAsync(() => Title(model) == "alpha");
            RewriteWithSameStamp(companion, "bravo");
            await WaitForMetadataAsync(() => Title(model) == "bravo");
            Assert(!watched.For(unseen).IsLoading, "A real FileSystemWatcher notification refreshes identical stamps without reading unshown photos");
        }

        using var explicitSignals = new MetadataDirectory(service, () => true, ui, watchChanges: false);
        explicitSignals.Open(selection);
        await explicitSignals.Indexing!;
        var current = explicitSignals.For(image);
        current.Realize();
        await WaitForMetadataAsync(() => Title(current) == "bravo");
        int warm = reads;
        RewriteWithSameStamp(companion, "delta");
        explicitSignals.CompanionWritten(image);
        await WaitForMetadataAsync(() => Title(current) == "delta");
        Assert(reads > warm, "CompanionWritten alone invalidates unchanged image and XMP stamps");

        RewriteWithSameStamp(companion, "omega");
        explicitSignals.Open(selection);
        await explicitSignals.Indexing!;
        var refreshed = explicitSignals.For(image);
        refreshed.Realize();
        await WaitForMetadataAsync(() => Title(refreshed) == "omega");
        Assert(!explicitSignals.For(unseen).IsLoading, "Manual refresh forces valid visible reads while keeping unshown metadata lazy");
    });

    /// <summary>Simulates a failed index, a notification during a blocked pass and closure during a pending pass.</summary>
    private static void CheckMetadataJournal(string root) => MetadataContext.Run(async ui =>
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "metadata-journal")).FullName;
        string a = Path.Combine(directory, "a.jpg");
        string b = Path.Combine(directory, "b.jpg");
        string xmp = a + ".xmp";
        File.WriteAllText(a, "image");
        File.WriteAllText(b, "image");
        File.WriteAllText(xmp, "avant");
        int scans = 0;
        using var blocked = new ManualResetEventSlim();
        using var replaced = new ManualResetEventSlim();
        using var closing = new ManualResetEventSlim();
        var replacingEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ImageMetadataService((_, sidecar, _) =>
            Task.FromResult(MakeMetadata(sidecar.Selected is { } file ? File.ReadAllText(file) : "none")));
        var listing = new MetadataDirectory(service, () => true, ui, watchChanges: false,
            listFiles: (_, _) =>
            {
                switch (Interlocked.Increment(ref scans))
                {
                    case 2: throw new IOException("NAS temporairement inaccessible");
                    case 3: entered.SetResult(); blocked.Wait(TimeSpan.FromSeconds(8)); break;
                    case 5: replacingEntered.SetResult(); replaced.Wait(TimeSpan.FromSeconds(8)); break;
                    case 7: finalEntered.SetResult(); closing.Wait(TimeSpan.FromSeconds(8)); break;
                }
                return [a, b, xmp];
            });
        try
        {
            listing.Open(new(directory, [a, b]));
            await listing.Indexing!;
            var model = listing.For(a);
            model.Realize();
            await WaitForMetadataAsync(() => Title(model) == "avant");
            RewriteWithSameStamp(xmp, "phase");
            listing.CompanionWritten(a);
            await listing.Indexing!;
            Assert(Title(model) == "avant" && scans == 2, "Temporary index failure keeps both the last visible result and the dirty paths");

            listing.CompanionWritten(b);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            RewriteWithSameStamp(xmp, "apres");
            listing.CompanionWritten(a);
            blocked.Set();
            await WaitForMetadataAsync(() => scans == 4 && Title(model) == "apres");
            await listing.Indexing!;
            Assert(scans == 4, "A later notification processes failed changes and a concurrent change gets one additional pass");

            RewriteWithSameStamp(xmp, "final");
            listing.CompanionWritten(a);
            await replacingEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var superseded = listing.Indexing!;
            listing.PreferencesChanged();
            var replacement = listing.Indexing!;
            replaced.Set();
            await Task.WhenAll(superseded, replacement);
            await WaitForMetadataAsync(() => Title(model) == "final");
            Assert(scans == 6, "A superseded pass leaves its unacknowledged changes for the replacement");

            listing.CompanionWritten(a);
            await finalEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var finalPass = listing.Indexing!;
            listing.Dispose();
            closing.Set();
            await finalPass;
            Assert(scans == 7 && model.Groups.Count == 0, "Closing during indexing discards results and does not schedule another pass");
        }
        finally
        {
            blocked.Set();
            replaced.Set();
            closing.Set();
            listing.Dispose();
        }
    });

    /// <summary>Reproduces an asynchronous tree request superseded by a different typed path with an access error.</summary>
    private static async Task CheckSupersededTreeFailureAsync()
    {
        const string share = @"\\NAS\Images";
        const string a = share + @"\A";
        const string b = share + @"\B";
        var slow = new TaskCompletionSource<DirectorySelection>();
        bool bAccessible = false;
        var browser = new BrowserStub((path, _) => path == a ? slow.Task :
            path.TrimEnd('\\') == b && !bAccessible ? Task.FromException<DirectorySelection>(new UnauthorizedAccessException("B")) :
            Task.FromResult(new DirectorySelection(path, [])),
            path => Task.FromResult(path == share ? new[] { a, b } : Array.Empty<string>()));
        using var session = new DirectorySession(browser);
        using var tree = new DirectoryTreeViewModel(browser, session);
        await session.SelectAsync(share);
        await tree.PendingSynchronization;
        var parent = tree.SelectedNode!;
        await parent.LoadAsync();
        var first = parent.Children.Single(node => node.Name == "A");
        var second = parent.Children.Single(node => node.Name == "B");
        first.IsSelected = true;
        await session.SelectAsync(b + "\\");
        await tree.PendingSynchronization;
        slow.TrySetResult(new(a, []));
        Assert(!first.HasAccessFailure && second.HasAccessFailure && !parent.HasAccessFailure &&
            session.Current?.Path == share && session.SelectionIssue?.Path == b + "\\",
            "A delayed tree selection cannot appropriate a typed path's error");
        bAccessible = true;
        await session.SelectAsync(b);
        await tree.PendingSynchronization;
        Assert(!second.HasAccessFailure && session.SelectionIssue is null && tree.SelectedNode == second,
            "A successful retry clears only the actual failed folder");
    }

    /// <summary>Verifies that no geographic position or altitude mixes references across sources.</summary>
    private static void CheckGpsCoherence()
    {
        var exif = new Dictionary<string, string>
        {
            ["GPSLatitude"] = "33/1,30/1,0/1", ["GPSLatitudeRef"] = "S", ["GPSAltitude"] = "36/2"
        };
        var xmp = new Dictionary<string, string>
        {
            ["GPSLatitude"] = "34,0S", ["GPSLongitude"] = "12,30E", ["GPSAltitude"] = "9/2", ["GPSAltitudeRef"] = "1"
        };
        var result = ImageMetadataReader.Consolidate(exif, xmp, new Dictionary<string, string>());
        Assert(result.Single(field => field.Key == "GPSLatitude") is
            { Value: "-33.5", Source: MetadataSource.EmbeddedExif, XmpAlternative: "-34" } &&
            result.All(field => field.Key != "GPSLongitude"),
            "Partial EXIF coordinates keep their source and are not paired with an independent XMP longitude");
        Assert(result.Single(field => field.Key == "GPSAltitude") is { Value: "18", XmpAlternative: "-4.5" } &&
            FrenchMetadataFormatter.Format(new(result, [])).SelectMany(group => group.Lines)
                .Single(line => line.Label == "Altitude").Value == "18 m",
            "An XMP below-sea-level reference applies only to its own altitude");

        foreach (var (badLat, badLong, alt, reference) in new[]
        {
            ("91", "-181", "1/0", "1"),
            ("90,1N", "180,10W", "3", "2"),
            ("48,60N", "10,0,60E", "-4", "0"),
            ("10E", "48S", "0/0", "0"),
            ("15,1/0N", "70,1/-2W", "abc", "1")
        })
        {
            var invalid = new Dictionary<string, string>
            {
                ["GPSLatitude"] = badLat, ["GPSLongitude"] = badLong, ["GPSAltitude"] = alt,
                ["GPSAltitudeRef"] = reference, ["Title"] = "Intact"
            };
            var checkedFields = ImageMetadataReader.Consolidate(new Dictionary<string, string>(), invalid, new Dictionary<string, string>());
            Assert(checkedFields.Single() is { Key: "Title", Value: "Intact" },
                "Invalid GPS metadata does not corrupt other fields");
        }

        var valid = ImageMetadataReader.Consolidate(new Dictionary<string, string>(), xmp, new Dictionary<string, string>());
        Assert(valid.Single(field => field.Key == "GPSLongitude") is { Value: "12.5", Source: MetadataSource.SidecarXmp } &&
            valid.Single(field => field.Key == "GPSAltitude").Value == "-4.5", "Complete valid XMP GPS retains sidecar provenance and signed altitude");
    }

    /// <summary>Verifies writer compatibility, visible default text and cache policy for stable warnings.</summary>
    private static async Task CheckLanguageVariantsAndWarningCacheAsync(string root)
    {
        string image = Path.Combine(root, "variantes.jpg");
        using (var tiny = new ImageMagick.MagickImage(ImageMagick.MagickColors.White, 2, 2))
            tiny.Write(image, ImageMagick.MagickFormat.Jpeg);
        string xmp = Path.ChangeExtension(image, ".xmp");
        await File.WriteAllTextAsync(xmp, """
            <r:RDF xmlns:r="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:d="http://purl.org/dc/elements/1.1/">
              <r:Description r:about="">
                <d:description><r:Alt><r:li xml:lang="fr-FR">Description localisée</r:li>
                  <r:li xml:lang="x-default">Ancienne description</r:li></r:Alt></d:description>
              </r:Description>
            </r:RDF>
            """);
        await new XmpSidecarWriter().WriteAsync(image, new PhotoText("Titre", "Dernière analyse",
            ["photo", "lumière", "nature"]), null, default);
        var recorded = await new ImageMetadataReader().ReadAsync(image, new(xmp), default);
        var field = recorded.Fields.Single(item => item.Key == "Description");
        Assert(field is { Value: "Description localisée", Language: { Language: "fr-FR", DefaultValue: "Dernière analyse" } },
            "Reanalysis preserves the preferred French translation and exposes the new default value");
        var lines = FrenchMetadataFormatter.Format(recorded).SelectMany(group => group.Lines).ToArray();
        Assert(lines.Any(line => line is { Label: "Description (fr-FR)", Value: "Description localisée" }) &&
            lines.Any(line => line is { Label: "Description (x-default)", Value: "Dernière analyse" }),
            "The consultation view identifies each language variant without switching linguistic priority");

        File.WriteAllText(xmp, "<bad");
        int reads = 0;
        var reader = new ImageMetadataReader();
        var service = new ImageMetadataService((path, sidecar, token) =>
        {
            Interlocked.Increment(ref reads);
            return reader.ReadAsync(path, sidecar, token);
        });
        var first = await service.LoadAsync(image, new(xmp), default);
        var second = await service.LoadAsync(image, new(xmp), default);
        Assert(reads == 1 && first.WarningsAreStable && second.Warnings.Any(warning => warning.Contains("XMP illisible", StringComparison.Ordinal)),
            "A malformed unchanged XMP reuses its stable warning at the next hover");
        RewriteWithSameStamp(xmp, "<z/>");
        service.Invalidate([image]);
        var repaired = await service.LoadAsync(image, new(xmp), default);
        Assert(reads == 2 && repaired.Warnings.All(warning => !warning.Contains("XMP illisible", StringComparison.Ordinal)),
            "Explicit invalidation rereads a repaired XMP even when the file stamp is unchanged");

        int transientReads = 0;
        var unavailable = new ImageMetadataService((_, _, _) =>
        {
            Interlocked.Increment(ref transientReads);
            return Task.FromResult(new ConsultedMetadata([], ["XMP verrouillé"]));
        });
        await unavailable.LoadAsync(image, new(xmp), default);
        await unavailable.LoadAsync(image, new(xmp), default);
        Assert(transientReads == 2, "A transient access warning never becomes a persistent cache entry");
    }

    /// <summary>Creates a minimal consultation result with a sidecar title.</summary>
    private static ConsultedMetadata MakeMetadata(string title) => new([new("Title", title, MetadataSource.SidecarXmp)], []);

    /// <summary>Obtains the displayed title without depending on control bindings.</summary>
    private static string? Title(ImageMetadataViewModel model) =>
        model.Groups.SelectMany(group => group.Lines).FirstOrDefault(line => line.Label == "Titre")?.Value;

    /// <summary>Rewrites a fixture while preserving exactly its observable size and write time.</summary>
    private static void RewriteWithSameStamp(string path, string value)
    {
        var before = ImageCatalog.Core.SourceStamp.Read(path);
        var time = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, value);
        File.SetLastWriteTimeUtc(path, time);
        Assert(ImageCatalog.Core.SourceStamp.Read(path) == before, "Fixture must preserve its original stamp");
    }

    /// <summary>Waits for a UI publication with a fixed deadline.</summary>
    private static async Task WaitForMetadataAsync(Func<bool> ready)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!ready()) await Task.Delay(15, limit.Token);
    }

    /// <summary>Serializes callbacks like the WPF dispatcher without requiring Windows.</summary>
    private sealed class MetadataContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = [];
        private int stopped;

        /// <inheritdoc />
        public override void Post(SendOrPostCallback d, object? state)
        {
            if (Volatile.Read(ref stopped) == 0) queue.Add((d, state));
        }

        /// <summary>Pumps one portable UI scenario until it completes or times out.</summary>
        public static void Run(Func<MetadataContext, Task> action)
        {
            var original = Current;
            var context = new MetadataContext();
            SetSynchronizationContext(context);
            try
            {
                var task = action(context);
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (!task.IsCompleted)
                {
                    var (callback, state) = context.queue.Take(limit.Token);
                    callback(state);
                }
                task.GetAwaiter().GetResult();
            }
            finally
            {
                Interlocked.Exchange(ref context.stopped, 1);
                SetSynchronizationContext(original);
            }
        }
    }
}
