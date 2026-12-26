using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImageCatalog.Core;
using ImageMagick;
using ImageCatalog.Formats;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Features.People;
using ImageCatalog.Wpf.Features.Ribbon;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Tests;

/// <summary>Exercises the desktop feature logic on platforms without a graphical runtime.</summary>
internal static partial class Program
{
    private static int assertions;

    /// <summary>Runs the feature scenarios and cleans up temporary catalog files.</summary>
    private static async Task Main(string[] args)
    {
        var root = Directory.CreateTempSubdirectory("imagecatalog-wpf-");
        try
        {
            if (args.Contains("--people-validation-benchmark", StringComparer.Ordinal))
            {
                await RunValidationBenchmarkAsync();
                return;
            }
            if (args.Contains("--face-restore-benchmark", StringComparer.Ordinal))
            {
                RunFaceRestoreBenchmark(root.FullName);
                return;
            }
            await CheckFailuresAsync();
            await ValidateDirectoryAsync(root.FullName);
            await RejectObsoleteNavigationAsync();
            await LoadTreeLazilyAsync();
            await RejectObsoleteTreeSyncAsync();
            await RefreshTreeAsync();
            await CheckCommandErrorsAsync();
            CheckCacheAndZoom();
            CheckExifOrientation();
            CheckValidationCrops();
            CheckPresentation();
            await CheckValidationRasterCacheAsync();
            await CheckValidationPreferencesAsync(root.FullName);
            CheckGalleryReflow();
            await CancelObsoleteThumbnailAsync();
            await CheckPreferencesAsync(root.FullName);
            await CheckDirectoryPromptsAsync(root.FullName);
            var batch = new SearchCampaign(new[] {"a/1.jpg", "b/2.jpg", "a/3.jpg" }.Select(path =>
                new ImageCatalog.Index.SearchTarget(Guid.NewGuid(), Guid.NewGuid(), path, default, 1)).ToArray(),
                SearchOperation.Analyze, new(), null);
            Assert(batch.Groups().Select(g => g.Length).SequenceEqual([2, 1]), "Selection defaults to distinct folder campaigns");
            Assert((batch with { CommonPrompt = "Série" }).Groups().Single().Length == 3, "Shared prompt explicitly joins folders");
            await CheckRecognitionWorkflowAsync(root.FullName);
            await CheckCatalogConnectionAsync(root.FullName);
            await CheckCommandSnapshotAsync();
            await CheckDeferredConsolidationAsync(root.FullName);
            await CheckStandaloneFacesAsync(root.FullName);
            await CheckFaceRegionsAsync(root.FullName);
            await CheckCleanupWarningAsync();
            await CheckExecutionAsync();
            await CheckAnalysisAsync(root.FullName);
            await CheckStatePathsAsync(root.FullName);
            await CheckAddressCompletionAsync();
            await CheckAutocompleteRacesAsync();
            await CheckNetworkTreeAsync();
            await CheckDiscoveryAsync();
            await CheckConcurrentSharesAsync();
            await CheckVirtualNavigationAsync();
            await CheckNodeInvalidationAsync();
            await CheckNetworkStateAsync();
            await CheckDirectoryIoLanesAsync();
            await CheckMetadataAsync(root.FullName);
            await CheckMetadataCacheAsync(root.FullName);
            await CheckCompanionNotificationsAsync(root.FullName);
            await CheckAnalysisRefreshAsync(root.FullName);
            await CheckAccessFeedbackAsync();
            await CheckStableMetadataAsync(root.FullName);
            CheckMetadataInvalidationSources(root.FullName);
            CheckMetadataJournal(root.FullName);
            await CheckSupersededTreeFailureAsync();
            CheckGpsCoherence();
            await CheckLanguageVariantsAndWarningCacheAsync(root.FullName);
            await CheckMetadataScaleAsync(root.FullName);
            CheckPeopleReadGenerations();
            await CheckDelayedNavigationAsync();
            await CheckGlobalPeopleCountsAsync();
            await CheckPortraitConsumersAsync();
            CheckPeopleNavigationAndIcons();
            await CheckPortraitInvalidationAsync();
            await ProgressiveThumbnailTests.RunAsync(root.FullName, Assert);
            if (args.Contains("--thumbnail-benchmark", StringComparer.Ordinal))
                await ProgressiveThumbnailTests.MeasureAsync();
            Console.WriteLine($"PASS : {assertions} vérifications WPF sans interface graphique.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void CheckPeopleReadGenerations()
    {
        using var session = new CancellationTokenSource();
        using var coordinator = new ImageCatalog.Wpf.Features.People.PeopleReadCoordinator();
        using var first = coordinator.Begin(session.Token);
        using var second = coordinator.Begin(session.Token);
        coordinator.Finish(first);
        Assert(first.IsCancellationRequested && coordinator.IsCurrent(second),
            "An obsolete completion cannot remove the latest people query.");
        session.Cancel();
        Assert(second.IsCancellationRequested && !coordinator.IsCurrent(second),
            "A closed catalog session cannot publish a pending page.");
        coordinator.Finish(second);
    }

    /// <summary>Forces an old page to arrive between request and publication of a new navigation.</summary>
    private static async Task CheckDelayedNavigationAsync()
    {
        using var coordinator = new PeopleReadCoordinator();
        using var first = coordinator.Begin(default);
        coordinator.Publish(first);
        using var refresh = coordinator.Begin(default);
        Assert(coordinator.SelectionIsCurrent, "Refreshing the same navigation preserves its published selection.");
        var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task PublishDelayedAsync()
        {
            await releaseOld.Task;
            coordinator.Publish(refresh);
        }
        var late = PublishDelayedAsync();
        coordinator.Navigate();
        using var current = coordinator.Begin(default);
        releaseOld.SetResult();
        await late;
        Assert(!coordinator.SelectionIsCurrent && refresh.IsCancellationRequested,
            "An old generation cannot reenable a selection while a new navigation is loading.");
        coordinator.Publish(current);
        Assert(coordinator.SelectionIsCurrent, "Only the published navigation re-enables editing.");
        coordinator.Finish(current);
    }

    /// <summary>Counts genuine calls while reusing valid counters and collapsing invalidations.</summary>
    private static async Task CheckGlobalPeopleCountsAsync()
    {
        int calls = 0;
        var counters = new PeopleCountsService<int>(() => Interlocked.Increment(ref calls));
        await counters.RefreshAsync((_, _) => { }, default);
        for (int page = 0; page < 10; page++) await counters.RefreshAsync((_, _) => { }, default);
        Assert(calls == 1 && counters.Last == 1, "Paging can reuse the last valid global counters.");
        for (int write = 0; write < 10; write++) counters.Invalidate();
        await counters.RefreshAsync((_, _) => { }, default);
        Assert(calls == 2 && counters.Last == 2, "A burst of invalidations results in one real counts query.");
    }

    /// <summary>Verifies consumer cancellation and that native work keeps its reader slot until completion.</summary>
    private static async Task CheckPortraitConsumersAsync()
    {
        using var firstConsumer = new CancellationTokenSource();
        using var lastConsumer = new CancellationTokenSource();
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        using var cache = new PortraitReadCache<string>(32 * 1024 * 1024, async (_, token) =>
        {
            int number = Interlocked.Increment(ref reads);
            if (number == 3) readAgain.TrySetResult();
            using var observer = token.Register(() => retired.TrySetResult());
            return await release.Task;
        }, value => value.Length);
        Guid firstId = Guid.NewGuid(), secondId = Guid.NewGuid();
        var first = cache.ReadAsync(firstId, firstConsumer.Token);
        var last = cache.ReadAsync(firstId, lastConsumer.Token);
        var occupied = cache.ReadAsync(secondId, default);
        firstConsumer.Cancel();
        await ExpectCancellation(first);
        Assert(reads == 2 && !retired.Task.IsCompleted, "Cancelling one observer preserves shared portrait work.");
        lastConsumer.Cancel();
        await ExpectCancellation(last);
        await retired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = cache.ReadAsync(firstId, default);
        for (int i = 0; i < 32; i++)
        {
            using var abandoned = new CancellationTokenSource();
            var pending = cache.ReadAsync(Guid.NewGuid(), abandoned.Token);
            abandoned.Cancel();
            await ExpectCancellation(pending);
        }
        Assert(!readAgain.Task.IsCompleted && reads == 2, "Abandoned requests never steal a slot from native decodes still returning.");
        release.SetResult("pixels");
        Assert(await occupied == "pixels" && await queued == "pixels" && reads == 3,
            "New generations run once a native reader slot is actually available.");
        var closedRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var closing = new PortraitReadCache<string>(1024, async (_, token) =>
        {
            using var observer = token.Register(() => closedRead.TrySetResult());
            await closedRead.Task;
            return "obsolete";
        }, value => value.Length);
        var pendingClose = closing.ReadAsync(Guid.NewGuid(), default);
        closing.Dispose();
        Assert(await pendingClose is null && closedRead.Task.IsCompleted, "Closing the cache cancels live reads and releases their consumers.");
        Assert(cache.EstimatedBytes == 12, "Only the two completed, current generations retain simulated payloads.");
        Console.WriteLine($"Portraits simulation | cancelled_consumers=34 executed_reads={reads} peak_active_reads=2 retained_bytes={cache.EstimatedBytes} cache_budget_bytes=33554432");

        static async Task ExpectCancellation(Task<string?> pending)
        {
            try { await pending; }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException("The portrait consumer should have been cancelled.");
        }
    }

    /// <summary>Verifies category presets and a distinct vector definition for every icon.</summary>
    private static void CheckPeopleNavigationAndIcons()
    {
        Assert(PeopleNavigation.ToFaces(FaceCategory.Candidates) is
            { Tab: WorkspaceTab.Faces, Category: FaceCategory.Candidates, Current: true, Ignored: false },
            "Reverse candidate lookup opens the same gallery with current, non-ignored occurrences.");
        Assert(PeopleNavigation.ToFaces(FaceCategory.Anonymous) is { Tab: WorkspaceTab.Faces, Current: true, Ignored: false } &&
            PeopleNavigation.ToFaces(FaceCategory.Ignored) is { Tab: WorkspaceTab.Faces, Current: null, Ignored: true } &&
            PeopleNavigation.ToFaces(FaceCategory.Person) is { Tab: WorkspaceTab.Faces, Current: null, Ignored: false },
            "Face navigation opens its gallery and resets review, ignored and person filters correctly.");
        var paths = Enum.GetValues<RibbonIcon>().Select(RibbonIconPaths.For).ToArray();
        Assert(paths.All(path => path.StartsWith('M')) && paths.Distinct().Count() == paths.Length,
            "Every ribbon icon has a distinct vector definition.");
    }

    /// <summary>Controls completion order to reproduce invalidation during a shared portrait read.</summary>
    private static async Task CheckPortraitInvalidationAsync()
    {
        var old = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fresh = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var id = Guid.NewGuid();
        var cache = new ImageCatalog.Wpf.Features.People.PortraitReadCache<string>(1024,
            (_, _) => ++reads == 1 ? old.Task : fresh.Task, value => value.Length);
        var first = cache.ReadAsync(id, default);
        var second = cache.ReadAsync(id, default);
        Assert(reads == 1, "Concurrent readers share one portrait decode.");
        cache.Invalidate(id);
        var third = cache.ReadAsync(id, default);
        fresh.SetResult("new");
        old.SetResult("old");
        Assert(await first is null && await second is null && await third == "new" &&
            await cache.ReadAsync(id, default) == "new" && reads == 2, "A late portrait cannot replace a fresh cache generation.");
    }

    /// <summary>Checks path validation, immediate selection, CLI filters and preservation of valid state.</summary>
    private static async Task ValidateDirectoryAsync(string root)
    {
        var series = Directory.CreateDirectory(Path.Combine(root, "photos")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(series, "sous-dossier")).FullName;
        foreach (var name in new[] { "IMG.JPG", "image.jpeg", "slide.pNg", "anim.gif", "dessin.bmp", "notes.txt" })
            await File.WriteAllTextAsync(Path.Combine(series, name), "");
        await File.WriteAllTextAsync(Path.Combine(sub, "second.jpg"), "");
        using var session = new DirectorySession(new DirectoryBrowser());
        await session.SelectAsync(series + Path.DirectorySeparatorChar);
        var current = session.Current;
        Assert(current?.Path == series && current.Files.Count == 5, "Select only compatible direct children");
        await session.SelectAsync(Path.Combine(series, "inexistant"));
        Assert(ReferenceEquals(session.Current, current) && session.Error is not null, "Keep selection on inaccessible path");
        await session.SelectAsync("  ");
        Assert(ReferenceEquals(session.Current, current) && session.Error is not null, "Reject empty paths");
        await session.SelectAsync(sub);
        Assert(session.Current?.Path == sub && session.Current.Files.Count == 1 && session.Error is null,
            "Publish a valid selection after an error");

        var cache = Directory.CreateDirectory(Path.Combine(sub, ".thumb")).FullName;
        var childCache = Directory.CreateDirectory(Path.Combine(cache, "nested")).FullName;
        await File.WriteAllTextAsync(Path.Combine(cache, "second.jpg.jpg"), "");
        await File.WriteAllTextAsync(Path.Combine(childCache, "skip.JPG"), "");
        Assert(ImageSelection.Enumerate(cache, default, recursive: true).Length == 0 &&
            ImageSelection.Enumerate(childCache, default).Length == 0, "Never select images directly inside a NAS cache");
        try
        {
            StateSession.Resolve(Path.Combine(cache, "state.json"), series, ImageSelection.ExtensionsForStateValidation);
            Assert(false, "Reject state writes into the NAS cache");
        }
        catch (ArgumentException) { }
        var filtered = ImageSelection.Enumerate(series, default, recursive: true,
            includeExtensions: "*.jpg;jpeg;png", excludeExtensions: ".png", includePattern: "*",
            excludePattern: "^image");
        Assert(filtered.Select(Path.GetFileName).SequenceEqual(["IMG.JPG", "second.jpg"]), "Retain CLI filters and recursion");
    }

    /// <summary>Simulates navigation to a second directory while a NAS call still holds the first scan.</summary>
    private static async Task RejectObsoleteNavigationAsync()
    {
        var oldScan = new TaskCompletionSource<DirectorySelection>();
        CancellationToken firstToken = default;
        var browser = new BrowserStub((path, token) =>
        {
            if (path != "old") return Task.FromResult(new DirectorySelection(path, []));
            firstToken = token;
            return oldScan.Task;
        });
        using var session = new DirectorySession(browser);
        var pending = session.SelectAsync("old");
        Assert(session.IsLoading && session.Current is null, "Expose loading without changing selection");
        await session.SelectAsync("new");
        Assert(firstToken.IsCancellationRequested, "Cancel obsolete enumeration");
        oldScan.SetResult(new("old", ["obsolete.jpg"]));
        await pending;
        Assert(session.Current?.Path == "new" && !session.IsLoading, "Discard stale result after cancellation");
    }

    /// <summary>Verifies lazy child loading and synchronization with a typed directory.</summary>
    private static async Task LoadTreeLazilyAsync()
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        string child = Path.Combine(root, "photos");
        string grandchild = Path.Combine(child, "vacances");
        var childRequests = new List<string>();
        var browser = new BrowserStub((path, _) => path == Path.Combine(child, "vers-erreur") ?
            Task.FromException<DirectorySelection>(new IOException("Accès refusé")) :
            Task.FromResult(new DirectorySelection(path, [])), path =>
        {
            childRequests.Add(path);
            return Task.FromResult(path == root ? new[] { child } : new[] { grandchild, Path.Combine(child, "vers-erreur") });
        }, [root]);
        using var session = new DirectorySession(browser);
        using var tree = new DirectoryTreeViewModel(browser, session);
        await tree.InitializeAsync();
        Assert(tree.Roots.Count == 2 && tree.ComputerRoot.Children.Count == 1 && childRequests.Count == 0, "Startup creates roots without scanning them");
        tree.ComputerRoot.Children[0].IsExpanded = true;
        await tree.ComputerRoot.Children[0].LoadAsync();
        Assert(childRequests.SequenceEqual([root]) && tree.ComputerRoot.Children[0].Children[0].FullPath == child, "Expansion scans one level");
        await session.SelectAsync(grandchild);
        Assert(childRequests.SequenceEqual([root, child]), "Typed path expands only its ancestors");
        Assert(tree.ComputerRoot.Children[0].Children[0].Children[0].IsSelected, "Typed path selects the matching tree node");
        tree.ComputerRoot.Children[0].Children[0].IsSelected = true;
        Assert(session.Current?.Path == child, "Tree selection navigates the current directory");
        var inaccessible = tree.ComputerRoot.Children[0].Children[0].Children[1];
        inaccessible.IsSelected = true;
        Assert(!inaccessible.IsSelected && tree.ComputerRoot.Children[0].Children[0].IsSelected && session.Current?.Path == child,
            "An inaccessible tree node restores the last valid selection");
    }

    /// <summary>Reproduces out-of-order scans, an older ancestry response during a newer scan, and closure.</summary>
    private static async Task RejectObsoleteTreeSyncAsync()
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        string older = Path.Combine(root, "older");
        string newer = Path.Combine(root, "newer");
        string delayed = Path.Combine(root, "delayed");
        string deepest = Path.Combine(delayed, "child");
        var oldChildren = new TaskCompletionSource<string[]>();
        var newScan = new TaskCompletionSource<DirectorySelection>();
        var supersededScan = new TaskCompletionSource<DirectorySelection>();
        var lateChildren = new TaskCompletionSource<string[]>();
        var browser = new BrowserStub((path, _) =>
        {
            if (path == newer) return newScan.Task;
            if (path == delayed) return supersededScan.Task;
            return Task.FromResult(new DirectorySelection(path, []));
        }, path => path == root ? oldChildren.Task : lateChildren.Task, [root]);
        using var session = new DirectorySession(browser);
        var tree = new DirectoryTreeViewModel(browser, session);
        await tree.InitializeAsync();

        await session.SelectAsync(older);
        var staleSync = tree.PendingSynchronization;
        var superseded = session.SelectAsync(delayed);
        var latest = session.SelectAsync(newer);
        oldChildren.SetResult([older, newer, delayed]);
        await staleSync;
        Assert(session.IsLoading && tree.ComputerRoot.Children[0].Children.All(node => !node.IsSelected),
            "An old tree response cannot select a node while a newer scan is pending");
        newScan.SetResult(new(newer, []));
        await latest;
        await tree.PendingSynchronization;
        supersededScan.SetResult(new(delayed, []));
        await superseded;
        Assert(tree.ComputerRoot.Children[0].Children.Single(node => node.IsSelected).FullPath == newer,
            "An out-of-order navigation cannot replace the latest tree selection");

        await session.SelectAsync(deepest);
        var closing = tree.PendingSynchronization;
        var closingNode = tree.ComputerRoot.Children[0].Children.Single(node => node.FullPath == delayed);
        tree.Dispose();
        lateChildren.SetResult([deepest]);
        await closing;
        Assert(closingNode.Children.All(node => node.FullPath != deepest) && !closingNode.IsSelected,
            "A closed tree ignores enumeration results returning after disposal");
    }

    /// <summary>Checks that a refresh finds added folders, removes deleted siblings, and preserves surviving nodes.</summary>
    private static async Task RefreshTreeAsync()
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        string series = Path.Combine(root, "series");
        string deleted = Path.Combine(root, "deleted");
        string added = Path.Combine(root, "added");
        string oldChild = Path.Combine(series, "before");
        string newChild = Path.Combine(series, "after");
        bool refreshed = false;
        var calls = new List<string>();
        var browser = new BrowserStub((path, _) => Task.FromResult(new DirectorySelection(path, [])), path =>
        {
            calls.Add(path);
            if (path == root) return Task.FromResult(refreshed ? new[] { added, series } : [deleted, series]);
            return Task.FromResult(refreshed ? new[] { newChild } : [oldChild]);
        }, [root]);
        using var session = new DirectorySession(browser);
        using var tree = new DirectoryTreeViewModel(browser, session);
        await tree.InitializeAsync();
        await session.SelectAsync(series);
        await tree.PendingSynchronization;
        var seriesNode = tree.ComputerRoot.Children[0].Children.Single(node => node.FullPath == series);
        seriesNode.IsExpanded = true;
        await seriesNode.LoadAsync();
        calls.Clear();
        refreshed = true;
        await session.RefreshAsync();
        await tree.PendingSynchronization;
        Assert(calls.SequenceEqual([root, series]), "Refresh reloads the series and its parent without traversing descendants");
        Assert(tree.ComputerRoot.Children[0].Children.Select(node => node.FullPath).SequenceEqual([added, series]) &&
            seriesNode.Children.Select(node => node.FullPath).SequenceEqual([newChild]),
            "Refresh adds new directories and removes absent directories");
        Assert(ReferenceEquals(tree.ComputerRoot.Children[0].Children[1], seriesNode) && seriesNode.IsExpanded && seriesNode.IsSelected,
            "Refresh preserves a surviving node's identity, selection, and expansion");
    }

    /// <summary>Exercises command errors before and after awaiting, execution gating, and cancellation.</summary>
    private static async Task CheckCommandErrorsAsync()
    {
        var errors = new RecordingErrors();
        var sync = new Command((Action)(() => throw new InvalidOperationException("synchrone")), errors: errors);
        await sync.ExecuteAsync();
        var asyncFailure = new TaskCompletionSource();
        var asynchronous = new Command(() => asyncFailure.Task, errors: errors);
        var notifications = new List<bool>();
        asynchronous.CanExecuteChanged += (_, _) => notifications.Add(asynchronous.CanExecute(null));
        var pending = asynchronous.ExecuteAsync();
        Assert(!asynchronous.CanExecute(null), "A running command is disabled");
        await asynchronous.ExecuteAsync();
        asyncFailure.SetException(new IOException("asynchrone"));
        await pending;
        Assert(errors.Messages.SequenceEqual(["synchrone", "asynchrone"]) &&
            notifications.SequenceEqual([false, true]), "Both command failures are presented once and release the execution gate");

        using var stop = new CancellationTokenSource();
        var cancellable = new Command(token => Task.Delay(Timeout.Infinite, token), errors: errors);
        var cancelled = cancellable.ExecuteAsync(stop.Token);
        stop.Cancel();
        await cancelled;
        Assert(cancellable.CanExecute(null) && errors.Messages.Count == 2, "Requested cancellation restores availability without an error");
    }

    /// <summary>Verifies LRU promotion, byte limits, replacement accounting and zoom commands.</summary>
    private static void CheckCacheAndZoom()
    {
        var cache = new BoundedLruCache<string, string>(10);
        cache.Add("a", "preview A", 4);
        cache.Add("b", "preview B", 4);
        Assert(cache.TryGet("a", out _), "Cache hit promotes entry");
        cache.Add("c", "preview C", 4);
        Assert(!cache.TryGet("b", out _) && cache.TryGet("a", out _), "Evict the least recent entry by byte budget");
        cache.Add("oversize", "large preview", 11);
        Assert(!cache.TryGet("oversize", out _) && cache.TryGet("c", out _), "Skip oversized entries without disturbing cache");
        cache.Add("a", "updated A", 10);
        Assert(cache.TryGet("a", out var value) && value == "updated A" && !cache.TryGet("c", out _),
            "Replacement updates byte accounting");

        var zoom = new GalleryZoom();
        Assert(zoom.Percent == GalleryZoom.Default, "Default zoom");
        zoom.Percent = 999;
        zoom.ZoomIn.Execute(null);
        Assert(zoom.Percent == GalleryZoom.Maximum && !zoom.ZoomIn.CanExecute(null), "Upper zoom bound and command");
        zoom.Percent = -99;
        Assert(zoom.Percent == GalleryZoom.Minimum && !zoom.ZoomOut.CanExecute(null), "Lower zoom bound and command");
        zoom.ZoomIn.Execute(null);
        Assert(zoom.Percent == GalleryZoom.Minimum + 10 && zoom.ZoomOut.CanExecute(null), "Zoom commands share current value");
    }

    /// <summary>Checks EXIF extraction and pixel placement for all eight orientations on a non-square image.</summary>
    private static void CheckExifOrientation()
    {
        uint[][] expected =
        [
            [1, 2, 3, 4, 5, 6], [3, 2, 1, 6, 5, 4], [6, 5, 4, 3, 2, 1], [4, 5, 6, 1, 2, 3],
            [1, 4, 2, 5, 3, 6], [4, 1, 5, 2, 6, 3], [6, 3, 5, 2, 4, 1], [3, 6, 2, 5, 1, 4]
        ];
        for (byte orientation = 1; orientation <= 8; orientation++)
        {
            // A minimal JPEG metadata stream with one little-endian SHORT in IFD0.
            byte[] jpeg =
            [
                0xff, 0xd8, 0xff, 0xe1, 0, 34, 69, 120, 105, 102, 0, 0,
                73, 73, 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0,
                1, 0, 0, 0, orientation, 0, 0, 0, 0, 0, 0, 0, 0xff, 0xd9
            ];
            using var stream = new MemoryStream(jpeg);
            int metadata = PhotoOrientation.Read(stream, ".JPG");
            Assert(metadata == orientation && stream.Position == 0, $"Read EXIF orientation {orientation} without consuming the stream");
            var (pixels, width, height) = ThumbnailOrientation.Apply([1, 2, 3, 4, 5, 6], 3, 2, metadata);
            Assert(width == (orientation < 5 ? 3 : 2) && height == (orientation < 5 ? 2 : 3)
                && pixels.SequenceEqual(expected[orientation - 1]), $"Apply EXIF orientation {orientation} to every pixel");
        }
        using var png = new MemoryStream();
        using (var raw = new MemoryStream())
        using (var photo = new MagickImage(MagickColors.White, 3, 2))
        {
            photo.Write(raw, MagickFormat.Png);
            var untagged = raw.ToArray();
            // The first 33 bytes comprise the signature and IHDR. Insert a valid eXIf chunk with its CRC.
            png.Write(untagged.AsSpan(0, 33));
            ReadOnlySpan<byte> exifChunk =
            [
                0, 0, 0, 26, 101, 88, 73, 102, 73, 73, 42, 0, 8, 0, 0, 0, 1,
                0, 18, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0, 183, 72, 17, 41
            ];
            png.Write(exifChunk);
            png.Write(untagged.AsSpan(33));
        }
        png.Position = 0;
        Assert(PhotoOrientation.Read(png, ".png") == 6 && png.Position == 0,
            "PNG EXIF metadata supplies the orientation without consuming the stream");
        using var invalid = new MemoryStream([0xff, 0xd8, 0xff]);
        Assert(PhotoOrientation.Read(invalid, ".jpg") == 1 && invalid.Position == 0,
            "Corrupt EXIF falls back to unchanged pixels and restores the stream");
    }

    /// <summary>Verifies the portable reflow anchor and byte accounting for a large simulated gallery.</summary>
    private static void CheckGalleryReflow()
    {
        var anchor = GalleryScrollAnchor.Capture(1275, 2500, 25, 4);
        Assert(anchor.ImageIndex == 48 && anchor.Restore(7500, 50, 2) == 3712.5,
            "Reflow keeps the same visible image and fractional row offset");

        const int images = 10_000;
        const int imageBytes = 384 * 384 * 4;
        const int budget = 64 * 1024 * 1024;
        var cache = new BoundedLruCache<int, string>(budget);
        for (int i = 0; i < images; i++) cache.Add(i, "simulated thumbnail", imageBytes);
        Assert(Enumerable.Range(0, images).Count(i => cache.TryGet(i, out _)) == budget / imageBytes,
            "A 10,000-image cache simulation retains only the rasters that fit the byte budget");
        Assert(cache.TryGet(images - 1, out _) && !cache.TryGet(0, out _), "Large galleries retain the latest cache entries");
    }

    /// <summary>Verifies that released tiles cancel their old request and cannot publish stale pixels.</summary>
    private static async Task CancelObsoleteThumbnailAsync()
    {
        var old = new TaskCompletionSource<string>();
        var newPreview = new TaskCompletionSource<string>();
        var requested = 0;
        CancellationToken oldToken = default;
        var loader = new ThumbnailStub(token =>
        {
            if (++requested == 1)
            {
                oldToken = token;
                return old.Task;
            }
            return newPreview.Task;
        });
        var tile = new ImageThumbnailViewModel<string>("photo.jpg", loader);
        var obsolete = tile.LoadAsync();
        tile.Release();
        Assert(oldToken.IsCancellationRequested && tile.Preview is null, "Releasing a tile cancels its request");
        var current = tile.LoadAsync();
        newPreview.SetResult("pixels récents");
        await current;
        old.SetResult("pixels obsolètes");
        await obsolete;
        Assert(tile.Preview == "pixels récents", "A recycled tile ignores stale decoded pixels");
        tile.Release();
        Assert(tile.Preview is null, "Released tiles drop their pixel references");

        var overlap = new ImageThumbnailViewModel<string>("zoom.jpg",
            new ThumbnailStub(_ => Task.FromResult("pixels")));
        overlap.Realize();
        overlap.Realize();
        overlap.Unrealize();
        Assert(overlap.Preview == "pixels", "A recycled row cannot release pixels still realized in the new layout");
        overlap.Unrealize();
        Assert(overlap.Preview is null, "The last recycled container releases its pixels");
        overlap.Retire();
        overlap.Realize();
        Assert(overlap.Preview is null, "An old directory's container cannot restart decoding");

        var corrupt = new ImageThumbnailViewModel<string>("invalide.jpg",
            new ThumbnailStub(_ => Task.FromException<string>(new InvalidDataException("Codec"))));
        await corrupt.LoadAsync();
        Assert(corrupt.Preview is null && corrupt.Hint.Contains("Codec", StringComparison.Ordinal),
            "Corrupt images retain the placeholder and display the decode error");
    }

    /// <summary>Exercises folder isolation, reload, explicit clearing and the pre-analysis save.</summary>
    private static async Task CheckDirectoryPromptsAsync(string root)
    {
        string a = Directory.CreateDirectory(Path.Combine(root, "prompt-a")).FullName;
        string b = Directory.CreateDirectory(Path.Combine(root, "prompt-b")).FullName;
        var editor = new ImageCatalog.Wpf.Features.PromptEditor.PromptEditorViewModel();
        const string text = "Randonnée à vélo\nDeuxième ligne";
        await editor.SelectAsync(a);
        editor.Instruction = text;
        await editor.SelectAsync(b);
        Assert(File.ReadAllText(Path.Combine(a, "prompt.md")) == text && editor.Instruction == "", "Leaving a folder saves its exact multiline prompt");
        await editor.SelectAsync(a);
        Assert(editor.Instruction == text && !File.Exists(Path.Combine(b, "prompt.md")), "Returning loads the prompt without creating an untouched empty file");
        editor.Instruction = "";
        using var session = new DirectorySession(new BrowserStub((path, _) =>
            Task.FromResult(new DirectorySelection(path, ["photo.jpg"]))));
        await session.SelectAsync(a);
        using var analysis = new AnalysisViewModel(session, () => new CatalogPreferences(), () => editor.Instruction, new CleanupWarningRunner("test"));
        analysis.SavePrompt = editor.SaveAsync;
        await analysis.Analyze.ExecuteAsync();
        Assert(File.ReadAllText(Path.Combine(a, "prompt.md")) == "", "Analysis saves an explicitly cleared prompt");
        await Task.WhenAll(editor.SelectAsync(b), editor.SelectAsync(null));
        Assert(!editor.CanEdit && editor.Instruction == "", "Late reads cannot restore a previous folder prompt");
        File.WriteAllText(Path.Combine(a, "prompt.md"), "Lac");
        File.WriteAllText(Path.Combine(b, "prompt.md"), "Forêt");
        var store = ImageCatalog.Index.CatalogStore.Create(Path.Combine(root, "selection.imc"));
        var options = new CatalogPreferences(DryRun: true) { ActiveCatalog = store, ActiveCatalogPath = store.Path };
        var targets = new[] { a, b }.Select(folder => new ImageCatalog.Index.SearchTarget(Guid.NewGuid(), Guid.NewGuid(),
            Path.Combine(folder, "photo.jpg"), default, 1)).ToArray();
        var job = new SearchCampaign(targets, SearchOperation.Analyze, options, null);
        var capture = new SelectionRunner();
        using var model = new AnalysisViewModel(session, () => options, () => "unused", capture);
        model.SavePrompt = (_, _) => throw new InvalidOperationException("Unexpected prompt write");
        await model.RunSelectionAsync(job);
        Assert(capture.Requests.Select(r => r.Instruction).SequenceEqual(["Lac", "Forêt"]) &&
            capture.Requests.All(r => !r.Force && r.Files.Count == 1), "Incremental jobs use each directory instruction");
        await model.RunSelectionAsync(job with { CommonPrompt = "Voyage", Operation = SearchOperation.Consolidate });
        Assert(capture.Requests.Count == 3 && capture.Requests.Last() is { ConsolidateOnly: true, Files.Count: 2, Instruction: "Voyage" }
            && File.ReadAllText(Path.Combine(a, "prompt.md")) == "Lac" && File.ReadAllText(Path.Combine(b, "prompt.md")) == "Forêt",
            "A voluntary series uses one request and preserves folder prompts");
        var blocker = new BlockingRunner();
        using var stopped = new AnalysisViewModel(session, () => options, () => "", blocker);
        var task = stopped.RunSelectionAsync(job with { CommonPrompt = "Voyage" });
        await stopped.StopAsync();
        await task;
        Assert(blocker.Token.IsCancellationRequested && stopped.State == ExecutionState.Cancelled && !stopped.IsRunning,
            "Stopping a search campaign awaits the active pipeline and releases the workspace");
    }

    /// <summary>Captures the actual chat request and returns a valid streamed response.</summary>
    private sealed class PromptHandler : HttpMessageHandler
    {
        public List<string> Messages { get; } = [];
        public List<(string Model, string Think, bool Image)> Calls { get; } = [];

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Messages.Add(json.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!);
            Calls.Add((json.RootElement.GetProperty("model").GetString()!, json.RootElement.GetProperty("think").GetRawText(),
                json.RootElement.GetProperty("messages")[0].GetProperty("images").ValueKind == JsonValueKind.Array));
            var content = Messages[^1].Contains("OBSERVATIONS JSON") ? """{"context":"Montagne"}""" :
                """{"title":"Sommet","description":"Une montagne enneigée.","keywords":["sommet","neige","montagne"]}""";
            return new HttpResponseMessage
            {
                Content = new StringContent(JsonSerializer.Serialize(new { done = true, message = new { content } }))
            };
        }
    }

    /// <summary>Checks that each phase receives its own introduction and the folder context.</summary>
    private static async Task CheckOllamaMessages()
    {
        var handler = new PromptHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new ImageCatalog.Ollama.OllamaClient(http, "vision",
            prompts: new() { Analysis = "Photo", Synthesis = "Lot", Revision = "Relecture" });
        var references = new PersonReferences(10, 10, [], []);
        await client.AnalyzeReferencedAsync([], references, "Dossier", default);
        await client.SummarizeReferencesAsync(["{}"], "Dossier", false, default);
        await client.ReviseReferencesAsync(new PhotoText("Sommet", "Une montagne enneigée.", ["sommet", "neige", "montagne"]),
            references, "Montagne", "Dossier", default);
        Assert(handler.Messages.Select(text => text.Split('\n')[0].Trim()).SequenceEqual(["Photo", "Lot", "Relecture"]) &&
            handler.Messages.All(text => text.Contains("Dossier") && text.Contains("JSON")),
            "Each phase retains its folder context and JSON contract");
    }

    /// <summary>Simulates a server behind a path prefix with multiple installed tags.</summary>
    private sealed class TagsHandler : HttpMessageHandler
    {
        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert(request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/proxy/api/tags",
                "Discovery respects the configured Ollama path");
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent("""{"models":[{"name":"z:7b"},{"model":"a:1"},{"name":"z:7b"}]}""")
            });
        }
    }

    /// <summary>Checks settings defaults, round-trip persistence and rejection of an invalid edit.</summary>
    private static async Task CheckPreferencesAsync(string root)
    {
        var store = new PreferencesStore(Path.Combine(root, "settings", "preferences.json"));
        var defaults = await store.LoadAsync();
        Assert(defaults == new CatalogPreferences() && defaults.Readers == new RunSettings().Readers,
            "Missing settings use CLI and pipeline defaults");
        Assert(defaults.GenerationLimit == 2048, "Historical output token budget by default");
        using var http = new HttpClient(new TagsHandler()) { BaseAddress = new Uri("http://localhost/proxy/") };
        Assert(defaults.Think == "false" && !defaults.ShowThinking, "Legacy settings disable thinking and display");
        Assert(defaults.AutoConsolidate && defaults.ConsolidationModel == "" && defaults.ConsolidationThink == "",
            "Legacy settings reuse the visual model for consolidation");
        var separate = new SettingsEditor(defaults, store) { AutoConsolidate = false, ConsolidationModel = "texte", ConsolidationThink = "high" };
        await store.SaveAsync(separate.CreatePreferences());
        Assert(await store.LoadAsync() == (defaults with { AutoConsolidate = false, ConsolidationModel = "texte", ConsolidationThink = "high" }),
            "The text model, its level and automatic mode survive restart independently");
        var levelEditor = new SettingsEditor(defaults, store) { Think = "high", ShowThinking = true };
        await store.SaveAsync(levelEditor.CreatePreferences());
        var visibility = new SettingsViewModel(store, new SettingsDialogStub(_ => false));
        await visibility.InitializeAsync();
        Assert(visibility.Current is { Think: "high", ShowThinking: true }, "Independent thinking preferences survive restart");
        await visibility.SetThinkingVisibilityAsync(false);
        Assert(await store.LoadAsync() == (defaults with { Think = "high" }), "Hiding the trace preserves the requested level");
        await CheckOllamaMessages();
        var tags = await ImageCatalog.Ollama.OllamaModels.ListAsync(http, default);
        Assert(tags.SequenceEqual(["a:1", "z:7b"]), "Discovery preserves version tags and removes duplicates");
        var draft = new SettingsEditor(defaults, store)
        {
            Model = tags[1], AnalysisPrompt = "Analyse", SynthesisPrompt = "Lot", RevisionPrompt = "Révision"
        };
        draft.ResetPrompt(nameof(draft.SynthesisPrompt));
        var custom = draft.CreatePreferences();
        await store.SaveAsync(custom);
        Assert(await store.LoadAsync() == custom && custom.Model == "z:7b" &&
            custom.Prompts == (defaults.Prompts with { Analysis = "Analyse", Revision = "Révision" }),
            "The selected tag and independent prompts survive save and reset");
        Assert(new ImageCatalog.Ollama.OllamaClient(http, custom.Model, prompts: custom.Prompts).PromptKey != null &&
            new ImageCatalog.Ollama.OllamaClient(http, custom.Model, prompts: defaults.Prompts).PromptKey == null,
            "Custom prompts invalidate reuse while default prompts retain historical keys");
        draft.SynthesisPrompt = "Autre synthèse";
        draft.ResetAllPrompts();
        Assert(draft.CreatePreferences() == (custom with { Prompts = defaults.Prompts }) &&
            await store.LoadAsync() == custom, "Reset all restores the three original prompts only in the draft");
        var changed = defaults with { DryRun = true, GenerationLimit = 4096, ContextWindow = 8192, Naming = "append" };
        await store.SaveAsync(changed);
        Assert(await store.LoadAsync() == changed, "User preferences round trip");
        try
        {
            await store.SaveAsync(changed with { QueueCapacity = 0 });
            throw new InvalidOperationException("Invalid queue was accepted");
        }
        catch (ArgumentOutOfRangeException) { }
        Assert(await store.LoadAsync() == changed, "Invalid edits preserve the previous settings file");
        foreach (var invalid in new[] { 0, -2 })
        {
            try { (changed with { GenerationLimit = invalid }).Validate(); throw new Exception("Invalid generation budget accepted"); }
            catch (ArgumentOutOfRangeException) { Assert(true, "Invalid generation budget rejected"); }
        }
        var cancelled = new SettingsViewModel(store, new SettingsDialogStub(editor =>
        {
            editor.Model = "annulé";
            return false;
        }));
        await cancelled.InitializeAsync();
        await cancelled.Edit.ExecuteAsync();
        Assert(cancelled.Current == changed, "Closing the dialog discards the edited draft");
        // A synchronous store allows this fake to emulate the modal return after the save completes.
        var memory = new ImmediatePreferencesStore(changed);
        var accepted = new SettingsViewModel(memory, new SettingsDialogStub(editor =>
        {
            editor.Model = "modèle-test";
            editor.GenerationLimit = "-1";
            editor.Save.Execute(null);
            return true;
        }));
        await accepted.InitializeAsync();
        await accepted.Edit.ExecuteAsync();
        Assert(accepted.Current.Model == "modèle-test" && accepted.Current.GenerationLimit == -1 && (await memory.LoadAsync()) == accepted.Current,
            "The ViewModel applies the persisted settings returned through the dialog contract");

    }

    /// <summary>Checks launch availability, immutable capture, and cooperative cancellation using a fake runner.</summary>
    private static async Task CheckCommandSnapshotAsync()
    {
        using var directory = new DirectorySession(new BrowserStub((path, _) =>
            Task.FromResult(new DirectorySelection(path, path == "empty" ? [] : ["first.jpg"]))));
        var runner = new BlockingRunner();
        var instruction = "Première consigne";
        var preferences = new CatalogPreferences();
        using var model = new AnalysisViewModel(directory, () => preferences, () => instruction, runner);
        Assert(!model.Analyze.CanExecute(null) && !model.Cancel.CanExecute(null), "No commands without a directory");
        await directory.SelectAsync("empty");
        Assert(!model.Analyze.CanExecute(null), "Disable on empty selection");
        await directory.SelectAsync("with-images");
        Assert(model.Analyze.CanExecute(null) && model.Reanalyze.CanExecute(null), "Enable both analysis modes");
        model.Reanalyze.Execute(null);
        instruction = "Consigne modifiée";
        preferences = preferences with { Model = "autre-modèle" };
        await directory.SelectAsync("empty");
        Assert(runner.Request is { Force: true, Instruction: "Première consigne", Directory: "with-images" } snapshot &&
            snapshot.Files.SequenceEqual(["first.jpg"]) && snapshot.Preferences.Model == AnalysisDefaults.Model, "Capture inputs at launch");
        Assert(model.Cancel.CanExecute(null) && !model.Analyze.CanExecute(null) && !model.Reanalyze.CanExecute(null),
            "Block overlapping runs while enabling cancellation");
        await model.StopAsync();
        Assert(runner.Token.IsCancellationRequested && model.Message?.Contains("annulée", StringComparison.Ordinal) == true &&
            !model.Cancel.CanExecute(null), "Propagate cancellation and release the run");
    }

    /// <summary>Runs the desktop commands with separate visual and text-only wire settings.</summary>
    private static async Task CheckDeferredConsolidationAsync(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "deferred")).FullName;
        using (var image = new MagickImage(MagickColors.Gray, 128, 128))
            await image.WriteAsync(Path.Combine(folder, "blank.png"));
        using var directory = new DirectorySession(new DirectoryBrowser());
        await directory.SelectAsync(folder);
        var settings = new CatalogPreferences(Model: "vision") { AutoConsolidate = false,
            ConsolidationModel = "texte", ConsolidationThink = "high" };
        List<PromptHandler> handlers = [];
        using var model = new AnalysisViewModel(directory, () => settings, () => "", new AnalysisRunner(() =>
        {
            var handler = new PromptHandler();
            handlers.Add(handler);
            return handler;
        }));
        await model.Analyze.ExecuteAsync();
        Assert(model.Error == null && handlers.Single().Calls.SequenceEqual([("vision", "false", true)]),
            "Desktop analysis can stop before consolidation");
        settings = settings with { DetectFaces = true, ForceFaceDetection = true };
        await model.Consolidate.ExecuteAsync();
        Assert(model.Error == null && handlers.Count == 2 && handlers.Last().Calls.Count == 2 &&
            handlers.Last().Calls.All(c => c == ("texte", "\"high\"", false)), $"Standalone consolidation uses the text profile. {model.Error}");
    }

    /// <summary>Runs standalone desktop detection with deliberately unusable semantic preferences.</summary>
    private static async Task CheckStandaloneFacesAsync(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "standalone-faces")).FullName;
        var path = Path.Combine(folder, "blank.png");
        using (var image = new MagickImage(MagickColors.Gray, 128, 128))
            await image.WriteAsync(path);
        using var directory = new DirectorySession(new DirectoryBrowser());
        await directory.SelectAsync(folder);
        using var model = new AnalysisViewModel(directory,
            () => new CatalogPreferences(Url: "invalide", Model: "", StatePath: ""), () => "", new AnalysisRunner());
        await model.DetectFaces.ExecuteAsync();
        Assert(model.Error is null && model.Progress is { Phase: AnalysisPhase.Complete, Faces: 0, FaceErrors: 0 } &&
            Directory.GetFiles(folder).SequenceEqual([path]), "Desktop standalone detection bypasses Ollama and semantic artifacts");
    }

    /// <summary>Checks that a cleanup warning is presented after successful writes.</summary>
    private static async Task CheckCleanupWarningAsync()
    {
        using var directory = new DirectorySession(new BrowserStub((path, _) =>
            Task.FromResult(new DirectorySelection(path, ["first.jpg"]))));
        await directory.SelectAsync("with-images");
        const string warning = "Écritures XMP terminées. Nettoyage de l’état incomplet.";
        using var model = new AnalysisViewModel(directory, () => new CatalogPreferences(), () => "",
            new CleanupWarningRunner(warning));
        await model.Analyze.ExecuteAsync();
        Assert(model.Message == warning && model.Error is null &&
            model.State == ExecutionState.Warning && model.Progress is { Phase: AnalysisPhase.Complete, Percent: 100 },
            "A cleanup warning does not turn successful XMP writes into an analysis failure");
    }

    /// <summary>Publishes the structured result of successful writes with unsuccessful cleanup.</summary>
    private sealed class CleanupWarningRunner(string warning) : IAnalysisRunner
    {
        /// <inheritdoc />
        public Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
            Action<string> diagnostic, CancellationToken token)
        {
            progress.Report(new(AnalysisPhase.Complete, 1, 1, 1, null, 100, Outcome: new(false, warning)));
            return Task.CompletedTask;
        }
    }

    /// <summary>Exercises the real pipeline with simulated image adapters and AI.</summary>
    private static async Task CheckAnalysisAsync(string root)
    {
        var path = Path.Combine(root, "source.jpg");
        await File.WriteAllTextAsync(path, "original");
        var image = new TestImage(path);
        var ai = new TestIntelligence();
        var runner = new LegacyFixture(image, ai);
        var prefs = new CatalogPreferences(StatePath: Path.Combine(root, "run.json"), DryRun: true);
        var request = new AnalysisRequest(root, [path], "Consigne", prefs, false);
        var progress = new ProgressLog();
        string? stateFile = null;
        await runner.RunAsync(request, progress, state => stateFile = state, _ => { }, default);
        Assert(stateFile == prefs.StatePath && File.Exists(stateFile) && image.Writes == 0, "Dry run saves state without XMP");
        Assert(ai.Analyses == 1 && ai.Syntheses == 1 && ai.Revisions == 1, "First run executes all AI phases");
        Assert(ai.Instruction?.StartsWith("Consigne", StringComparison.Ordinal) == true, "Pass instruction to pipeline");
        Assert(progress.Updates.Any(update => update.Phase == AnalysisPhase.Summarize && update.IsIndeterminate),
            "Fresh summary is indeterminate");
        CheckProgress(progress.Updates);

        var previous = await File.ReadAllTextAsync(prefs.StatePath);
        progress.Updates.Clear();
        var writing = request with { Preferences = prefs with { DryRun = false } };
        await runner.RunAsync(writing, progress, _ => { }, _ => { }, default);
        Assert(ai.Analyses == 1 && ai.Syntheses == 1 && ai.Revisions == 1 && image.Writes == 1,
            "Resume reuses cached AI results when switching to writes");
        Assert(progress.Updates.Any(update => update.Phase == AnalysisPhase.Analyze && update.Completed == 1) &&
            progress.Updates.Any(update => update.Phase == AnalysisPhase.Revise && update.Completed == 1),
            "Cached results count towards progress");
        CheckProgress(progress.Updates);

        Assert(!File.Exists(prefs.StatePath), "Successful real run removes the simulated state after writing");
        await File.WriteAllTextAsync(prefs.StatePath, previous);
        await runner.RunAsync(writing with { Force = true }, new ProgressLog(), state => stateFile = state, _ => { }, default);
        Assert(ai.Analyses == 2 && ai.Revisions == 2 && image.Writes == 2, "Force performs new AI analysis and writes");
        using var replaced = JsonDocument.Parse(await File.ReadAllTextAsync(prefs.StatePath));
        using var originalState = JsonDocument.Parse(previous);
        Assert(stateFile is not null && stateFile != prefs.StatePath && !File.Exists(stateFile) &&
            replaced.RootElement.GetProperty("Lifecycle").GetInt32() == (int)RunLifecycle.Superseded &&
            replaced.RootElement.GetProperty("Photos").GetRawText() == originalState.RootElement.GetProperty("Photos").GetRawText() &&
            replaced.RootElement.GetProperty("ConfigurationKey").GetString() == originalState.RootElement.GetProperty("ConfigurationKey").GetString(),
            "Force preserves previous results in place and marks them as superseded");
        Assert(await File.ReadAllTextAsync(path) == "original", "Runner preserves source files");

        var url = prefs.Validate();
        var oldPayload = JsonSerializer.Serialize(new
        {
            Version = 1, Directory = root, prefs.Model, Url = url.AbsoluteUri, request.Instruction,
            prefs.ContextBatchChars, prefs.ContextWindow, prefs.Naming,
            IncludeExtensions = ImageSelection.SupportedExtensions, ExcludeExtensions = "", IncludePattern = "*",
            ExcludePattern = "", Recursive = false
        });
        var oldKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(oldPayload)));
        using var parsedState = JsonDocument.Parse(previous);
        var actualKey = parsedState.RootElement.GetProperty("ConfigurationKey").GetString();
        Assert(actualKey == oldKey, "Preserve the version-one CLI checkpoint key");

        using var cancel = new CancellationTokenSource();
        var cancelled = new ProgressLog(p =>
        {
            if (p.Phase == AnalysisPhase.Analyze && p.Completed == 1) cancel.Cancel();
        });
        try
        {
            await runner.RunAsync(writing with { Force = true }, cancelled, state => stateFile = state, _ => { }, cancel.Token);
            throw new InvalidOperationException("Cancellation was ignored");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Assert(File.Exists(stateFile) && image.Writes == 2 && cancelled.Updates.All(update => update.Percent < 100),
            "Cancellation leaves checkpoints and never reports completion or writes XMP");

        var interrupted = stateFile;
        var restarted = new LegacyFixture(image, ai);
        var analysesBeforeResume = ai.Analyses;
        await restarted.RunAsync(writing, new ProgressLog(), state => stateFile = state, _ => { }, default);
        Assert(stateFile == interrupted && ai.Analyses == analysesBeforeResume && image.Writes == 3,
            "Restart resumes the latest interrupted generation and reuses its checkpoint");
        var second = Directory.CreateDirectory(Path.Combine(root, "second-series")).FullName;
        await restarted.RunAsync(request with { Directory = second }, new ProgressLog(), state => stateFile = state, _ => { }, default);
        Assert(stateFile != interrupted && stateFile != prefs.StatePath && ai.Analyses == analysesBeforeResume + 1,
            "A different series sharing an absolute state preference gets a separate state");
        await restarted.RunAsync(request with { Instruction = "Nouvelle consigne" }, new ProgressLog(),
            state => stateFile = state, _ => { }, default);
        Assert(stateFile != interrupted && ai.Analyses == analysesBeforeResume + 2,
            "An incompatible configuration does not reuse the active generation");

        const string legacyBase = "legacy-state.json";
        var legacy = Path.Combine(root, $"legacy-state.reanalyse-20261203-090000-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(legacy, previous);
        int beforeLegacy = ai.Analyses;
        await restarted.RunAsync(request with { Preferences = prefs with { StatePath = legacyBase } }, new ProgressLog(),
            state => stateFile = state, _ => { }, default);
        Assert(stateFile == legacy && ai.Analyses == beforeLegacy, "A compatible reanalysis from before the update is resumed");


    }

    /// <summary>Exercises the historical lease format with synthetic providers, never a production command.</summary>
    private sealed class LegacyFixture(IImageFileFactory factory, ICheckpointFixture ai)
    {
        /// <summary>Creates historical checkpoints for compatibility and file lifetime assertions.</summary>
        public async Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> opened,
            Action<string> diagnostic, CancellationToken token)
        {
            var preferences = request.Preferences;
            var url = preferences.Validate();
            var key = RunConfigurationKey.Create(request.Directory, preferences.Model, url, request.Instruction,
                preferences.ContextBatchChars, preferences.ContextWindow, preferences.Naming, ImageSelection.SupportedExtensions);
            var path = StateSession.Resolve(preferences.StatePath, request.Directory, ImageSelection.ExtensionsForStateValidation);
            using var session = await StateSession.OpenActiveAsync(path, key, request.Force, factory, request.Files,
                ImageSelection.ExtensionsForStateValidation, token);
            opened(session.Path);
            var completion = await session.ExecuteAsync(new CatalogPipeline(factory, ai, diagnostic), request.Files,
                preferences.PipelineSettings(request.Instruction), preferences.DryRun, token, progress);
            progress.Report(new(AnalysisPhase.Complete, 1, 1, 1, null, 100, Outcome: completion));
        }
    }

    /// <summary>Checks protected artifact paths, configuration validation, and lock release.</summary>
    private static async Task CheckStatePathsAsync(string root)
    {
        var path = Path.Combine(root, "safe.json");
        var extensions = ImageSelection.ExtensionsForStateValidation;
        var source = Path.Combine(root, "source.jpg");
        var factory = new TestImage(source);
        foreach (var name in new[] { "other.JPG", "other.XmP", "another.lock" })
        {
            try
            {
                StateSession.Resolve(name, root, extensions);
                throw new InvalidOperationException("Reserved state name accepted");
            }
            catch (ArgumentException) { }
        }
        Assert(StateSession.Resolve("safe.json", root, extensions) == path, "Relative state path resolves against the series");
        try
        {
            using var invalid = await StateSession.OpenAsync(path, "key", factory, [path + ".lock"], extensions, default);
            throw new InvalidOperationException("Lock collision accepted");
        }
        catch (ArgumentException) { }
        Assert(!File.Exists(path + ".lock"), "Lock colliding with an input is rejected before opening");

        var lease = await StateSession.OpenAsync(path, "key", factory, [source], extensions, default);
        using (lease)
        {
            await lease.Store.SaveAsync(lease.State, default);
            try
            {
                using var second = await StateSession.OpenAsync(path, "key", factory, [source], extensions, default);
                throw new InvalidOperationException("Concurrent state lease accepted");
            }
            catch (IOException) { }
        }
        try
        {
            using var incompatible = await StateSession.OpenAsync(path, "foreign", factory, [source], extensions, default);
            throw new InvalidOperationException("Incompatible state accepted");
        }
        catch (StateConfigurationMismatchException) { }
        using var reopened = await StateSession.OpenAsync(path, "key", factory, [source], extensions, default);
        Assert(reopened.State.ConfigurationKey == "key", "A failed open releases its lease and preserves the state");
    }

    /// <summary>Checks ordered progress and reserves 100 percent for successful completion.</summary>
    private static void CheckProgress(List<AnalysisProgress> updates)
    {
        var values = updates.Select(update => update.Percent).ToArray();
        Assert(values.First() == 0 && values.Last() == 100 && values.SequenceEqual(values.Order()) &&
            values[..^1].All(value => value >= 0 && value <= 99), "Monotone, bounded progress");
    }

    /// <summary>Records a passing assertion or terminates the executable with a failed invariant.</summary>
    private static void Assert(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        assertions++;
    }

    /// <summary>Supplies deterministic directory responses without filesystem delays.</summary>
    private sealed class BrowserStub(Func<string, CancellationToken, Task<DirectorySelection>> scan,
        Func<string, Task<string[]>>? children = null, string[]? roots = null) : IDirectoryBrowser
    {
        /// <inheritdoc />
        public Task<DirectorySelection> ScanAsync(string path, CancellationToken token) => scan(path, token);
        /// <inheritdoc />
        public Task<string[]> ChildrenAsync(string path, CancellationToken token) => children!(path);
        /// <inheritdoc />
        public Task<string[]> RootsAsync() => Task.FromResult(roots ?? []);
    }

    /// <summary>Simulates thumbnail decoding and controlled completion.</summary>
    private sealed class ThumbnailStub(Func<CancellationToken, Task<string>> load) : IThumbnailLoader<string>
    {
        /// <inheritdoc />
        public Task<string> LoadAsync(string path, CancellationToken token) => load(token);
    }

    /// <summary>Emulates a modal dialog returning a controlled outcome.</summary>
    private sealed class SettingsDialogStub(Func<SettingsEditor, bool> edit) : ISettingsDialog
    {
        /// <inheritdoc />
        public bool Edit(SettingsEditor editor) => edit(editor);
    }

    /// <summary>Persists editor preferences synchronously in memory for modal dialog tests.</summary>
    private sealed class ImmediatePreferencesStore(CatalogPreferences current) : IPreferencesStore
    {
        /// <inheritdoc />
        public Task<CatalogPreferences> LoadAsync() => Task.FromResult(current);

        /// <inheritdoc />
        public Task SaveAsync(CatalogPreferences preferences)
        {
            current = preferences;
            return Task.CompletedTask;
        }
    }

    /// <summary>Records errors delivered to the presentation boundary.</summary>
    private sealed class RecordingErrors : IErrorPresenter
    {
        public List<string> Messages { get; } = [];

        /// <inheritdoc />
        public void Show(Exception error) => Messages.Add(error.Message);
    }

    /// <summary>Records folder and series boundaries without performing inference.</summary>
    private sealed class SelectionRunner : IAnalysisRunner
    {
        internal List<AnalysisRequest> Requests { get; } = [];

        /// <inheritdoc />
        public Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
            Action<string> diagnostic, CancellationToken token)
        {
            Requests.Add(request);
            return Task.CompletedTask;
        }
    }

    /// <summary>Records the captured request and waits until cancellation.</summary>
    private sealed class BlockingRunner : IAnalysisRunner
    {
        public AnalysisRequest? Request { get; private set; }
        public CancellationToken Token { get; private set; }

        /// <inheritdoc />
        public Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
            Action<string> diagnostic, CancellationToken token)
        {
            Request = request;
            Token = token;
            return Task.Delay(Timeout.Infinite, token);
        }
    }

    /// <summary>Collects serialized progress updates for assertions.</summary>
    private sealed class ProgressLog(Action<AnalysisProgress>? onUpdate = null) : IProgress<AnalysisProgress>
    {
        public List<AnalysisProgress> Updates { get; } = [];

        /// <inheritdoc />
        public void Report(AnalysisProgress update)
        {
            Updates.Add(update);
            onUpdate?.Invoke(update);
        }
    }

    /// <summary>Simulates image operations while leaving the source intact.</summary>
    private sealed class TestImage(string path) : IImageFile, IImageFileFactory
    {
        public string Path { get; } = path;
        public int Writes { get; private set; }

        /// <inheritdoc />
        public IImageFile Open(string path) => this;
        /// <inheritdoc />
        public string SidecarPath(string path) => System.IO.Path.ChangeExtension(path, ".xmp");
        /// <inheritdoc />
        public Task<byte[]> OpenPreviewAsync(CancellationToken ct) => Task.FromResult<byte[]>([1]);
        /// <inheritdoc />
        public Task<ExifData> ReadExifAsync(CancellationToken ct) => Task.FromResult(new ExifData());
        /// <inheritdoc />
        public Task WriteMetadataAsync(PhotoText text, ExifData? exif, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Writes++;
            return Task.CompletedTask;
        }
    }

    /// <summary>Produces valid workflow responses without accessing Ollama.</summary>
    private sealed class TestIntelligence : ICheckpointFixture
    {
        public string? Instruction { get; private set; }
        public int Analyses { get; private set; }
        public int Syntheses { get; private set; }
        public int Revisions { get; private set; }

        /// <inheritdoc />
        public Task<PhotoText> AnalyzeAsync(byte[] preview, string instruction, CancellationToken ct)
        {
            Instruction = instruction;
            Analyses++;
            return Task.FromResult(ValidPhoto());
        }

        /// <inheritdoc />
        public Task<string> SummarizeAsync(IReadOnlyList<string> observations, string instruction, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Syntheses++;
            return Task.FromResult("Contexte");
        }

        /// <inheritdoc />
        public Task<PhotoText> ReviseAsync(PhotoText original, string context, string instruction, CancellationToken ct)
        {
            Revisions++;
            return Task.FromResult(ValidPhoto());
        }

        /// <summary>Returns a fresh result with valid title, description and keywords.</summary>
        private static PhotoText ValidPhoto() => new("Titre", "Description", ["arbre", "ciel", "lac"]);
    }
}
