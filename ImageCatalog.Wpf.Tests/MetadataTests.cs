using System.Diagnostics;
using System.Globalization;
using System.Xml;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.ImageMetadata;
using ImageMagick;

namespace ImageCatalog.Wpf.Tests;

/// <summary>Verifies metadata resolution, display, concurrency and directory feedback on portable .NET.</summary>
internal static partial class Program
{
    /// <summary>Holds the index worker across a repeat, failure, replacement and navigation.</summary>
    private static async Task CheckFencesAsync(string root)
    {
        var local = new CatalogPreferences();
        var editor = new SettingsEditor(local, new ImmediatePreferencesStore(local));
        Assert(editor.SendReferenceNames && AnalysisDefaults.LocalNames("http://[::1]:11434") &&
            !AnalysisDefaults.LocalNames("http://localhost.example") && !AnalysisDefaults.LocalNames("http://192.168.1.1"),
            "Only explicit loopback defaults to names");
        editor.Url = "http://192.168.1.1";
        Assert(!editor.SendReferenceNames, "Private network needs authorization");
        editor.SendReferenceNames = true;
        var granted = editor.CreatePreferences();
        Assert(granted.EffectiveNames && !(granted with { Url = "https://example.org" }).EffectiveNames &&
            !(local with { SendReferenceNames = false }).EffectiveNames, "Explicit preference scoped to the endpoint");
        var started = Enumerable.Range(0, 5).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var releases = Enumerable.Range(0, 5).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        int calls = -1;
        using var index = new MetadataDirectory(new ImageMetadataService((_, _, _) => throw new Exception()), () => true,
            new MetadataContext(), listFiles: (_, token) =>
            {
                int n = Interlocked.Increment(ref calls);
                started[n].SetResult();
                releases[n].Task.WaitAsync(TimeSpan.FromSeconds(10), token).GetAwaiter().GetResult();
                if (n == 1) throw new IOException("index unavailable");
                return [];
            }, watchChanges: false);
        var path = Path.Combine(root, "fence.jpg");
        index.Open(new(root, [path]));
        await started[0].Task.WaitAsync(TimeSpan.FromSeconds(5));
        var first = index.WaitForCurrentAsync();
        index.CompanionWritten(path);
        var second = index.WaitForCurrentAsync();
        releases[0].SetResult();
        await started[1].Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(await first && !second.IsCompleted, "Newer refresh waits for its own pass without blocking older tickets");
        releases[1].SetResult();
        Assert(!await second.WaitAsync(TimeSpan.FromSeconds(5)), "Required repeat failure propagated");
        index.PreferencesChanged();
        await started[2].Task.WaitAsync(TimeSpan.FromSeconds(5));
        var replaced = index.WaitForCurrentAsync();
        index.PreferencesChanged();
        await started[3].Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(!replaced.IsCompleted, "Replacement inherits previous waiters");
        releases[3].SetResult();
        Assert(await replaced.WaitAsync(TimeSpan.FromSeconds(5)), "Replacement applied");
        index.PreferencesChanged();
        await started[4].Task.WaitAsync(TimeSpan.FromSeconds(5));
        var navigation = index.WaitForCurrentAsync();
        index.Open(null);
        Assert(await navigation.WaitAsync(TimeSpan.FromSeconds(5)), "Navigation releases obsolete waiters");
    }

    /// <summary>Exercises writer interoperability, third-party RDF, hostile XML and companion collisions.</summary>
    private static async Task CheckMetadataAsync(string root)
    {
        var people = FrenchMetadataFormatter.Format(new([
            new("People", "Ada", MetadataSource.SidecarXmp), new("NamedRegions", "Ada (ImageCatalog)", MetadataSource.SidecarXmp)
        ], [])).SelectMany(g => g.Lines).ToArray();
        Assert(people.Any(l => l.Label == "Personnes dans l’image") && people.Any(l => l.Label == "Régions faciales nommées"),
            "The consultation view distinguishes IPTC membership from named MWG regions");
        string photo = Path.Combine(root, "lecture.jpg");
        using (var image = new MagickImage(MagickColors.White, 60, 40))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Make, "Caméra");
            exif.SetValue(ExifTag.FocalLength, new Rational(50, 1));
            image.SetProfile(exif);
            image.Write(photo, MagickFormat.Jpeg);
        }
        var original = await File.ReadAllBytesAsync(photo);
        string stem = Path.ChangeExtension(photo, ".xmp");
        string append = photo + ".xmp";
        var writer = new XmpSidecarWriter();
        await writer.WriteAsync(photo, new PhotoText("Titre natif", "Description", ["chat", "paysage", "portrait"]), null, default);
        var reader = new XmpSidecarReader();
        var own = await reader.ReadAsync(stem, Path.GetFileName(photo), default);
        Assert(own.Fields["Title"] == "Titre natif" && own.Fields["Keywords"].Split('\n').Length == 3,
            "The consultation reader accepts ImageCatalog's output");
        string longTitlePhoto = Path.Combine(root, "lecture-titres.jpg");
        File.Copy(photo, longTitlePhoto);
        await CheckDisplayedTitleLengthsAsync(longTitlePhoto, Path.ChangeExtension(longTitlePhoto, ".xmp"), writer);
        await File.WriteAllTextAsync(append, """
          <r:RDF xmlns:r="http://www.w3.org/1999/02/22-rdf-syntax-ns#"
                 xmlns:d="http://purl.org/dc/elements/1.1/" xmlns:e="http://ns.adobe.com/exif/1.0/"
                 xmlns:p="http://ns.adobe.com/xap/1.0/">
            <r:Description r:about="" e:FocalLength="100/2" p:Rating="4" e:GPSLatitude="48,30N">
              <d:title><r:Alt><r:li xml:lang="en">English</r:li><r:li xml:lang="x-default">Default</r:li>
                <r:li xml:lang="fr-BE">Belgique</r:li><r:li xml:lang="fr-FR">Français</r:li></r:Alt></d:title>
              <d:description><r:Alt><r:li xml:lang="en">Desc.</r:li><r:li xml:lang="x-default">Description par défaut</r:li></r:Alt></d:description>
              <d:creator><r:Seq><r:li>Ana</r:li><r:li>Jo</r:li></r:Seq></d:creator>
            </r:Description>
            <r:Description r:about="" e:FocalLength="200/4" e:PixelXDimension="60" e:PixelYDimension="40">
              <d:subject><r:Bag><r:li>Chat</r:li><r:li>chat</r:li><r:li>A</r:li><r:li>B</r:li>
                <r:li>C</r:li><r:li>D</r:li><r:li>E</r:li><r:li>F</r:li><r:li>G</r:li><r:li>H</r:li><r:li>I</r:li></r:Bag></d:subject>
            </r:Description>
            <r:Description r:about="another.jpg" d:rights="Unrelated copyright"/>
          </r:RDF>
          """);
        var thirdParty = await reader.ReadAsync(append, Path.GetFileName(photo), default);
        Assert(thirdParty.Fields["Title"] == "Français" && thirdParty.Fields["Description"] == "Description par défaut" &&
            thirdParty.Fields["Author"] == "Ana\nJo", "Third-party RDF accepts renamed prefixes, languages and sequences");
        Assert(thirdParty.Fields["Keywords"].Split('\n').Length == 10 && !thirdParty.Fields.ContainsKey("Copyright") &&
            thirdParty.Warnings.Count == 1, "Third-party keywords bypass AI limits, and foreign subjects stay isolated");

        var snapshot = XmpSidecarResolver.Index([photo], [stem, append, stem + ".bak", stem + ".tmp", "state.json"], true);
        Assert(snapshot[photo] == new XmpCompanion(append, stem), "Both naming modes resolve with configured preference");
        Assert(XmpSidecarResolver.Index([photo], [append], false)[photo] == new XmpCompanion(append),
            "The only existing companion is used even when writing uses the other convention");
        Assert(XmpSidecarResolver.Index([photo], [stem], true)[photo] == new XmpCompanion(stem), "Stem works independently of preference");
        Assert(!XmpSidecarResolver.Index([photo], [stem + ".bak", append + ".tmp"], false)[photo].Exists,
            "Backups and temporary files cannot create a presence indicator");
        string competing = Path.ChangeExtension(photo, ".png");
        var collision = XmpSidecarResolver.Index([photo, competing], [stem, append], false);
        Assert(collision[photo] == new XmpCompanion(append, Ambiguous: stem) &&
            collision[competing] == new XmpCompanion(null, Ambiguous: stem), "Shared stem is never attributed arbitrarily");

        var embedded = new Dictionary<string, string> { ["FocalLength"] = "50 mm", ["Aperture"] = "f/2.8", ["Iso"] = "400",
            ["GPSLatitude"] = "48.5", ["ExposureTime"] = "1/250" };
        var sidecar = new Dictionary<string, string> { ["FocalLength"] = "50/1", ["Aperture"] = "28/10", ["Iso"] = "800",
            ["GPSLatitude"] = "48,30N", ["ExposureTime"] = " " };
        var fields = ImageMetadataReader.Consolidate(embedded, sidecar,
            new Dictionary<string, string> { ["Dimensions"] = "6000x4000", ["Bytes"] = "13107200" });
        Assert(fields.Single(field => field.Key == "FocalLength").XmpAlternative is null &&
            fields.Single(field => field.Key == "GPSLatitude").XmpAlternative is null, "Equivalent numerics, units and GPS formats collapse");
        Assert(fields.Single(field => field.Key == "Iso") is { Value: "400", Source: MetadataSource.EmbeddedExif, XmpAlternative: "800" },
            "A technical contradiction preserves EXIF precedence and XMP provenance");
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var formatter = FrenchMetadataFormatter.Format(new(fields, [])).SelectMany(group => group.Lines).ToArray();
            Assert(formatter.Any(line => line.Value == "f/2,8") && formatter.Any(line => line.Value == "12,5 Mio") &&
                formatter.Any(line => line.Value == "1/250 s"), "French formatting does not depend on OS culture");
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }

        var consultation = new ImageMetadataReader();
        var combined = await consultation.ReadAsync(photo, snapshot[photo], default);
        Assert(combined.Fields.Any(field => field is { Key: "Title", Source: MetadataSource.SidecarXmp }) &&
            combined.Fields.Any(field => field is { Key: "Make", Source: MetadataSource.EmbeddedExif }) &&
            combined.Fields.Any(field => field is { Key: "Dimensions", Value: "60x40", Source: MetadataSource.File }) &&
            combined.Fields.All(field => field.Key != "DeclaredWidth"), "Physical headers, EXIF and XMP remain distinct and equivalent dimensions collapse");

        foreach (var invalid in new[] { "<truncated>", "<!DOCTYPE x [<!ENTITY x SYSTEM 'file:///forbidden'>]><x>&x;</x>",
                    "<x>" + new string('a', XmpSidecarReader.MaximumCharacters) + "</x>" })
        {
            await File.WriteAllTextAsync(append, invalid);
            try { await reader.ReadAsync(append, null, default); throw new InvalidOperationException("Invalid XMP accepted"); }
            catch (Exception ex) when (ex is XmlException or InvalidDataException) { }
            var partial = await consultation.ReadAsync(photo, new(append), default);
            Assert(partial.Warnings.Count > 0 && partial.Fields.Any(field => field.Key == "Make"),
                "Malformed, DTD and over-limit XML cannot erase embedded metadata");
        }
        File.Delete(append);
        var deleted = await consultation.ReadAsync(photo, new(append), default);
        Assert(deleted.Warnings.Count > 0 && deleted.Fields.Any(field => field.Key == "Make"), "A missing companion after indexing preserves EXIF");
        byte[] after = await File.ReadAllBytesAsync(photo);
        Assert(original.SequenceEqual(after), "Consultation never modifies any bytes in the original");
    }

    /// <summary>Checks that the XMP reader and the WPF metadata rows preserve long Unicode titles.</summary>
    private static async Task CheckDisplayedTitleLengthsAsync(string photo, string sidecar, XmpSidecarWriter writer)
    {
        const string unicode = "Été 漢字 🐈 e\u0301";
        foreach (int length in (int[])[79, 80, 81, 256, 1024])
        {
            string title = unicode + new string('x', length - unicode.Length);
            await writer.WriteAsync(photo, new PhotoText(title, "Description", ["chat", "paysage", "portrait"]), null, default);
            var metadata = await new ImageMetadataReader().ReadAsync(photo, new(sidecar), default);
            var row = FrenchMetadataFormatter.Format(metadata).SelectMany(group => group.Lines)
                .Single(line => line.Label is "Titre" or "Titre (x-default)");
            Assert(row.Value == title, $"The WPF metadata row preserves all {length} title characters");
        }
    }

    /// <summary>Checks stamp invalidation, deduplication, eviction, and late responses from recycled visuals.</summary>
    private static async Task CheckMetadataCacheAsync(string root)
    {
        string image = Path.Combine(root, "cache.jpg");
        var sidecar = image + ".xmp";
        await File.WriteAllTextAsync(image, "image");
        int reads = 0;
        var cache = new ImageMetadataService((_, _, _) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(new ConsultedMetadata([new("Title", "Example", MetadataSource.SidecarXmp)], []));
        }, capacity: 1000);
        await Task.WhenAll(cache.LoadAsync(image, new(null), default), cache.LoadAsync(image, new(null), default));
        Assert(reads == 1, "Simultaneous requests for one photo share a cached read");
        await File.WriteAllTextAsync(sidecar, "xmp");
        await cache.LoadAsync(image, new(sidecar), default);
        await File.AppendAllTextAsync(sidecar, " updated");
        await cache.LoadAsync(image, new(sidecar), default);
        File.Delete(sidecar);
        await cache.LoadAsync(image, new(null), default);
        Assert(reads == 4, "Creating, modifying, and removing XMP invalidates the key");
        await File.AppendAllTextAsync(image, " updated");
        await cache.LoadAsync(image, new(null), default);
        Assert(reads == 5, "An updated original invalidates results with no companion");
        string second = Path.Combine(root, "cache2.jpg");
        await File.WriteAllTextAsync(second, "image");
        await cache.LoadAsync(second, new(null), default);
        await cache.LoadAsync(image, new(null), default);
        Assert(reads == 7, "Byte budget evicts the least recently used entry");

        var old = new TaskCompletionSource<ConsultedMetadata>();
        var fresh = new TaskCompletionSource<ConsultedMetadata>();
        var model = new ImageMetadataViewModel(image, new MetadataStub((_, companion, _) =>
            companion.Exists ? fresh.Task : old.Task));
        model.Realize();
        model.SetCompanion(new(sidecar), refresh: true);
        fresh.SetResult(new([new("Title", "Nouveau", MetadataSource.SidecarXmp)], []));
        old.SetResult(new([new("Title", "Obsolète", MetadataSource.SidecarXmp)], []));
        await Task.Yield();
        Assert(model.HasXmp && model.Groups.Single().Lines.Single().Value == "Nouveau",
            "A superseded read cannot replace a new companion's data");
        model.Unrealize();
        Assert(model.Groups.Count == 0 && !model.IsLoading, "Recycled metadata controls release their results");
        model.Retire();

        string preference = Path.Combine(root, "test-view-mode.txt");
        var mode = new ImageViewModeViewModel(preference);
        await mode.ShowDetails.ExecuteAsync();
        var restored = new ImageViewModeViewModel(preference);
        await restored.InitializeAsync();
        Assert(restored.IsDetailed, "The detail mode is restored from user preferences");
    }

    /// <summary>Checks that structured write notifications contain every completed companion, excluding simulation.</summary>
    private static async Task CheckCompanionNotificationsAsync(string root)
    {
        string left = Path.Combine(root, "notice-left.jpg");
        string right = Path.Combine(root, "notice-right.jpg");
        string[] paths = [left, right];
        foreach (var path in paths) await File.WriteAllTextAsync(path, "foto");
        using var session = new DirectorySession(new BrowserStub((path, _) =>
            Task.FromResult(new DirectorySelection(path, paths))));
        await session.SelectAsync(root);
        var preferences = new CatalogPreferences(StatePath: Path.Combine(root, "notifications.json"), DryRun: true);
        using var model = new AnalysisViewModel(session, () => preferences, () => "", new WriteNotificationRunner());
        var reports = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.CompanionWritten += path =>
        {
            reports.Enqueue(path);
            if (reports.Count == 2) completed.TrySetResult();
        };
        await model.Analyze.ExecuteAsync();
        Assert(reports.IsEmpty && paths.All(path => !File.Exists(path + ".xmp")), "Simulation neither writes companions nor publishes notifications");
        preferences = preferences with { DryRun = false };
        await model.Reanalyze.ExecuteAsync();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(reports.Order(StringComparer.Ordinal).SequenceEqual(paths) &&
            XmpSidecarResolver.Index(paths, Directory.EnumerateFiles(root), true).Values.All(companion => companion.Exists),
            "Each successful write in a rapid batch refreshes companion presence without waiting for display throttling");
    }

    /// <summary>Exercises the post-run file rescan and the metadata refresh without a file watcher.</summary>
    private static async Task CheckAnalysisRefreshAsync(string root)
    {
        await CheckFencesAsync(root);
        var folder = Directory.CreateDirectory(Path.Combine(root, "post-analysis")).FullName;
        var kept = Path.Combine(folder, "kept.jpg");
        var removed = Path.Combine(folder, "removed.jpg");
        var added = Path.Combine(folder, "added.jpg");
        foreach (var path in (string[])[kept, removed]) File.WriteAllText(path, "photo");
        File.WriteAllText(kept + ".xmp", "alpha");
        using var session = new DirectorySession(new DirectoryBrowser());
        using var metadata = new MetadataDirectory(new ImageMetadataService((_, sidecar, _) =>
            Task.FromResult(MakeMetadata(File.ReadAllText(sidecar.Selected!)))), () => true,
            new MetadataContext(), watchChanges: false);
        DirectorySelection? shown = null;
        session.Changed += (_, _) =>
        {
            if (ReferenceEquals(shown, session.Current)) return;
            shown = session.Current;
            metadata.Open(shown);
        };
        await session.SelectAsync(folder);
        await metadata.Indexing!;
        Assert(shown!.Files.Contains(removed), "The initial visible selection includes the photo to be removed");

        var before = metadata.For(kept);
        before.Realize();
        await WaitForMetadataAsync(() => Title(before) == "alpha");

        using var model = new AnalysisViewModel(session, () => new CatalogPreferences(), () => "",
            new CallbackAnalysisRunner(() =>
            {
                RewriteWithSameStamp(kept + ".xmp", "bravo");
                File.Delete(removed);
                File.WriteAllText(added, "photo");
                File.WriteAllText(added + ".xmp", "new metadata");
                return Task.CompletedTask;
            }));
        await model.Analyze.ExecuteAsync();
        await metadata.Indexing!;
        Assert(shown!.Files.SequenceEqual([added, kept]) && session.IsRefresh,
            "Successful analysis rescans the displayed folder and publishes the new file list");
        var item = metadata.For(kept);
        item.Realize();
        var newItem = metadata.For(added);
        newItem.Realize();
        await WaitForMetadataAsync(() => Title(item) == "bravo" && Title(newItem) == "new metadata");
        Assert(Title(item) == "bravo" && Title(newItem) == "new metadata",
            "The rescan discovers new and changed XMPs without watcher or write notifications");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deferred = new AnalysisViewModel(session, () => new CatalogPreferences(), () => "",
            new CallbackAnalysisRunner(() => { started.SetResult(); return finish.Task; }));
        var analysis = deferred.Analyze.ExecuteAsync();
        await started.Task;
        await session.SelectAsync(root);
        var selection = session.Current;
        long generation = session.Generation;
        finish.SetResult();
        await analysis;
        Assert(ReferenceEquals(selection, session.Current) && generation == session.Generation,
            "Completing analysis never rescans or replaces a different active folder");
    }

    /// <summary>Completes analysis through a controlled callback without sending file notifications.</summary>
    private sealed class CallbackAnalysisRunner(Func<Task> run) : IAnalysisRunner
    {
        /// <inheritdoc />
        public Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
            Action<string> diagnostic, CancellationToken token) => run();
    }

    /// <summary>Simulates successful writes and feeds structured progress into the real presentation adapter.</summary>
    private sealed class WriteNotificationRunner : IAnalysisRunner
    {
        /// <inheritdoc />
        public async Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
            Action<string> diagnostic, CancellationToken token)
        {
            if (request.Preferences.DryRun) return;
            progress.Report(new(AnalysisPhase.Write, request.Files.Count, 0, request.Files.Count, null, 0));
            int completed = 0;
            foreach (var path in request.Files)
            {
                await File.WriteAllTextAsync(path + ".xmp", "<xmp/>", token);
                progress.Report(new(AnalysisPhase.Write, request.Files.Count, ++completed, request.Files.Count, path, 90, FileChanged: true));
            }
        }
    }

    /// <summary>Exercises ordinary selection and listing failures without a modal presenter.</summary>
    private static async Task CheckAccessFeedbackAsync()
    {
        const string share = @"\\NAS\Photos";
        const string denied = share + @"\Archive";
        bool accessible = false;
        bool canExpand = false;
        var browser = new BrowserStub((path, _) => path == denied && !accessible
            ? Task.FromException<DirectorySelection>(new UnauthorizedAccessException("Accès refusé"))
            : Task.FromResult(new DirectorySelection(path, [path + @"\Photo.jpg"])),
            path => path == denied && !canExpand ? Task.FromException<string[]>(new IOException("SMB indisponible"))
                : Task.FromResult<string[]>(path == share ? [denied] : []));
        using var session = new DirectorySession(browser);
        using var tree = new DirectoryTreeViewModel(browser, session);
        await session.SelectAsync(share);
        await tree.PendingSynchronization;
        var parent = tree.SelectedNode!;
        await parent.LoadAsync();
        var node = parent.Children.Single();
        await session.SelectAsync(denied);
        await tree.PendingSynchronization;
        Assert(session.Current?.Path == share && session.SelectionIssue is { Path: denied, Origin: NavigationIssueOrigin.Selection } &&
            node.HasAccessFailure && !parent.HasAccessFailure, "A typed access failure preserves the previous gallery and marks only its node");
        node.IsSelected = true;
        await tree.PendingSynchronization;
        Assert(node.AccessState == DirectoryAccessState.AccessFailed && !node.IsSelected, "The same error from the tree restores the previous selection");
        await node.LoadAsync();
        Assert(session.ExpansionIssue is { Path: denied, Origin: NavigationIssueOrigin.Children } && node.ChildrenError is not null,
            "An inaccessible expansion is reported separately from selection");
        var delayed = new TaskCompletionSource<DirectorySelection>();
        using var isolated = new DirectorySession(new BrowserStub((path, _) => path == denied ? delayed.Task :
            Task.FromResult(new DirectorySelection(path, []))));
        using var isolatedTree = new DirectoryTreeViewModel(browser, isolated);
        var pendingFailed = isolated.SelectAsync(denied);
        await isolated.SelectAsync(share);
        await isolatedTree.PendingSynchronization;
        delayed.SetException(new IOException("Ancienne erreur réseau"));
        await pendingFailed;
        Assert(isolated.SelectionIssue is null && isolatedTree.SelectedNode is { HasAccessFailure: false },
            "A canceled access failure cannot color a node or replace newer navigation feedback");
        accessible = true;
        canExpand = true;
        node.IsSelected = true;
        await tree.PendingSynchronization;
        await node.LoadAsync(refresh: true);
        Assert(session.Current?.Path == denied && session.SelectionIssue is null && session.ExpansionIssue is null &&
            node.AccessState == DirectoryAccessState.Accessible && !node.HasAccessFailure, "A successful retry clears both errors");
    }

    /// <summary>Measures a real 5,000-file index with a simulated visible window and real header/XMP reads.</summary>
    private static async Task CheckMetadataScaleAsync(string root)
    {
        const int fileCount = 5000;
        const int visible = 24;
        string folder = Directory.CreateDirectory(Path.Combine(root, "scale")).FullName;
        byte[] jpeg;
        using (var image = new MagickImage(MagickColors.Gold, 32, 24)) jpeg = image.ToByteArray(MagickFormat.Jpeg);
        var images = new string[fileCount];
        for (int i = 0; i < images.Length; i++)
        {
            images[i] = Path.Combine(folder, $"{i:D5}.jpg");
            File.WriteAllBytes(images[i], jpeg);
            if (i % 4 == 0)
                File.WriteAllText(images[i] + ".xmp", """
                  <r:RDF xmlns:r="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:d="http://purl.org/dc/elements/1.1/">
                    <r:Description r:about="" d:title="Échantillon"/>
                  </r:RDF>
                  """);
        }
        int exif = 0, xmp = 0, running = 0, peak = 0;
        var reader = new ImageMetadataReader();
        var service = new ImageMetadataService(async (path, companion, token) =>
        {
            Interlocked.Increment(ref exif);
            if (companion.Exists) Interlocked.Increment(ref xmp);
            int concurrency = Interlocked.Increment(ref running);
            if (concurrency == 2) Interlocked.Exchange(ref peak, 2);
            else Interlocked.CompareExchange(ref peak, 1, 0);
            try { return await reader.ReadAsync(path, companion, token); }
            finally { Interlocked.Decrement(ref running); }
        });
        var beforeFiles = GC.GetTotalAllocatedBytes(precise: true);
        var start = Stopwatch.StartNew();
        var index = XmpSidecarResolver.Index(images, Directory.EnumerateFiles(folder), true);
        var indexMs = start.ElapsedMilliseconds;
        Assert(exif == 0 && xmp == 0 && index.Values.Count(companion => companion.Exists) == 1250,
            "A large directory index requires no metadata reads");
        var allocations = GC.GetTotalAllocatedBytes(precise: true) - beforeFiles;
        long beforeVisible = GC.GetTotalMemory(forceFullCollection: true);
        await Task.WhenAll(images.Take(visible).Select(path => service.LoadAsync(path, index[path], default)));
        await Task.WhenAll(images.Take(visible).Select(path => service.LoadAsync(path, index[path], default)));
        long retained = GC.GetTotalMemory(forceFullCollection: true) - beforeVisible;
        Assert(exif == visible && xmp == 6 && running == 0 && peak <= 2,
            "The simulated viewport loads only its visible metadata once, with bounded parallelism");
        Console.WriteLine($"Métadonnées, cas Linux : {fileCount} JPEG, index {indexMs} ms / {allocations} octets alloués ; " +
            $"{visible} lignes simulées, {exif} lectures image, {xmp} XMP, pic {peak}, delta managé {retained} octets.");
    }

    /// <summary>Supplies controlled asynchronous metadata responses.</summary>
    private sealed class MetadataStub(Func<string, XmpCompanion, CancellationToken, Task<ConsultedMetadata>> load)
        : IImageMetadataService
    {
        /// <inheritdoc />
        public void Invalidate(IEnumerable<string> imagePaths) { }

        /// <inheritdoc />
        public Task<ConsultedMetadata> LoadAsync(string path, XmpCompanion companion, CancellationToken token) =>
            load(path, companion, token);
    }
}
