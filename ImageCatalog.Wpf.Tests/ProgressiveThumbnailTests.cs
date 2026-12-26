using System.Diagnostics;
using System.Runtime.InteropServices;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Providers;

namespace ImageCatalog.Wpf.Tests;

/// <summary>Exercises provider ordering, shared requests and NAS file resolution without Windows.</summary>
internal static class ProgressiveThumbnailTests
{
    /// <summary>Runs filesystem and scheduling regressions through the portable thumbnail pipeline.</summary>
    internal static async Task RunAsync(string root, Action<bool, string> assert)
    {
        var offline = new ProgressiveThumbnailService<string>(
            new Provider((request, _) => Result(request, "cache", ThumbnailSource.WindowsCache)),
            new Provider((_, _) => throw new Exception("Original decode")),
            readStamp: _ => throw new Exception("Original probe"));
        assert(await offline.CachedAsync("offline.jpg", default) == "cache", "R8 offline previews never probe or decode the original");
        CheckNas(root, assert);
        CheckCrossDirectoryPreviews(root, assert);
        await CheckSharingAsync(assert);
        await CheckFallbackAsync(assert);
        await CheckStampAsync(assert);
        await CheckCancellationAsync(assert);
        await CheckTimeoutsAsync(assert);
        await CheckStampLanesAsync(assert);
        await CheckProgressiveFreshnessAsync(assert);
        await CheckSharedSourceChangeAsync(assert);
        await CheckExplicitRefreshAsync(root, assert);
        await CheckConfigurationAsync(root, assert);
        await CheckIndexInvalidationAsync(root, assert);
        await CheckLateRefreshAsync(root, assert);
        await CheckOriginalLanesAsync(assert);
        await CheckClassificationAsync(assert);
        await CheckWindowsReevaluationAsync(assert);
        CheckCalculatedNames(assert);
        await CheckIndexWorkLimitAsync(assert);
    }

    /// <summary>Checks directory scoping and bounded index reuse with identical filenames.</summary>
    private static void CheckCrossDirectoryPreviews(string root, Action<bool, string> assert)
    {
        using var provider = new CrossDirectoryThumbnailProvider<string>(ThumbnailProvidersConfiguration.Default.SubDirectories[0],
            (stream, _, request, stamp, _) =>
            {
                using var reader = new StreamReader(stream);
                return Result(request, reader.ReadToEnd(), ThumbnailSource.SubDirectoryCache) with { ExternalStamp = stamp };
            });
        ThumbnailRequest Create(int index)
        {
            string folder = Path.Combine(root, "cross-directory-preview", index.ToString());
            string thumbnails = Directory.CreateDirectory(Path.Combine(folder, ".thumb")).FullName;
            string original = Path.Combine(folder, "Café.JPG");
            File.WriteAllText(original, "original");
            File.SetLastWriteTimeUtc(original, DateTime.UtcNow.AddMinutes(-2));
            File.WriteAllText(Path.Combine(thumbnails, "Café.JPG.jpg"), $"preview {index}");
            return new(original, SourceStamp.Read(original));
        }
        var first = Create(0);
        var second = Create(1);
        var observed = provider.Read(first, default);
        assert(observed?.Pixels == "preview 0" && provider.Read(second, default)?.Pixels == "preview 1" &&
            provider.IsCurrent(observed), "Identical names resolve within their own catalog photograph folders");
        foreach (var index in Enumerable.Range(2, 12)) provider.Read(Create(index), default);
        assert(!provider.IsCurrent(observed!) && provider.Read(first, default)?.Pixels == "preview 0",
            "The least-recent directory index can be replaced without serving previews from other folders");
    }

    /// <summary>Checks exact names, case collisions, staleness and bounded read-only disk access.</summary>
    private static void CheckNas(string root, Action<bool, string> assert)
    {
        string[] names = ["DSC08344.JPG.jpg", "dsc08344.jpg.jpg", "école été.jpeg.jpg", "photo.png.jpg", "photo.jpeg.jpg"];
        var index = new SubDirectoryThumbnailIndex(names, ThumbnailProvidersConfiguration.Default.SubDirectories[0],
            ["DSC08344.JPG", "ÉCOLE ÉTÉ.JPEG", "photo.png", "photo.jpeg"]);
        assert(index.Find("DSC08344.JPG") == names[0] && index.Find("Dsc08344.JPG") is null,
            "An exact NAS name wins and an ambiguous case-insensitive name misses");
        assert(index.Find("ÉCOLE ÉTÉ.JPEG") == names[2] && index.Find("photo.png") == names[3] &&
            index.Find("photo.jpeg") == names[4] && index.Find("photo.JPG") is null,
            "The complete Unicode filename and extension are used without guessing");

        var directory = Directory.CreateDirectory(Path.Combine(root, "thumb-provider")).FullName;
        var file = Path.Combine(directory, "DSC08344.JPG");
        File.WriteAllText(file, "original");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-2));
        var request = new ThumbnailRequest(file, SourceStamp.Read(file));
        /// <summary>Builds a provider with a text decoder to inspect the exact bytes selected.</summary>
        SubDirectoryThumbnailProvider<string> CreateProvider() => new(directory, ThumbnailProvidersConfiguration.Default.SubDirectories[0], (stream, _, request, stamp, _) =>
        {
            using var reader = new StreamReader(stream);
            return Result(request, reader.ReadToEnd(), ThumbnailSource.SubDirectoryCache) with { ExternalStamp = stamp };
        });
        using (var absent = CreateProvider())
            assert(absent.Read(request, default) is null, "Missing NAS directory is a cache miss");
        var blocked = Path.Combine(directory, ".thumb");
        File.WriteAllText(blocked, "not a directory");
        using (var inaccessible = CreateProvider())
            assert(inaccessible.Read(request, default) is null, "An unusable NAS directory is a cache miss");
        File.Delete(blocked);
        var thumb = Directory.CreateDirectory(Path.Combine(directory, ".thumb")).FullName;
        var entry = Path.Combine(thumb, "DSC08344.JPG.jpg");
        File.WriteAllText(entry, "preview");
        File.SetLastWriteTimeUtc(entry, DateTime.UtcNow.AddMinutes(-4));
        using (var stale = CreateProvider())
            assert(stale.Read(request, default) is null, "A thumbnail older than the original is skipped");
        File.SetLastWriteTimeUtc(entry, DateTime.UtcNow);
        using var provider = CreateProvider();
        var result = provider.Read(request, default);
        assert(result?.Pixels == "preview" && provider.IsCurrent(result) && File.ReadAllText(file) == "original" &&
            File.ReadAllText(entry) == "preview", "The NAS provider reads only the observed companion");
        File.WriteAllText(entry, "different preview");
        assert(!provider.IsCurrent(result!), "A changed NAS file invalidates its cached preview");
        File.Delete(entry);
        var unicode = Path.Combine(thumb, "café.JPG.jpg");
        File.WriteAllText(unicode, "unicode");
        using var refreshed = CreateProvider();
        assert(refreshed.Read(request with { Path = Path.Combine(directory, "café.JPG") }, default)?.Pixels == "unicode",
            "A new index recognizes the Unicode companion on disk");
    }

    /// <summary>Proves that fast previews remain available when both original slots are busy.</summary>
    private static async Task CheckSharingAsync(Action<bool, string> assert)
    {
        using var release = new ManualResetEventSlim();
        using var started = new SemaphoreSlim(0);
        int originals = 0, nasCalls = 0;
        var original = new Provider((request, _) =>
        {
            Interlocked.Increment(ref originals);
            started.Release();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return Result(request, "final", ThumbnailSource.Original);
        });
        var service = Service(new Provider((_, _) => throw new InvalidOperationException()), original);
        await service.SetSubDirectoryProviders([new Provider((request, _) =>
        {
            Interlocked.Increment(ref nasCalls);
            return Result(request, "nas", ThumbnailSource.SubDirectoryCache);
        })]);

        await using var a = service.StreamAsync("a", default).GetAsyncEnumerator();
        await using var same = service.StreamAsync("a", default).GetAsyncEnumerator();
        await using var b = service.StreamAsync("b", default).GetAsyncEnumerator();
        await using var c = service.StreamAsync("c", default).GetAsyncEnumerator();
        assert(await a.MoveNextAsync() && await same.MoveNextAsync() && await b.MoveNextAsync() &&
            a.Current.Quality == ThumbnailQuality.Preview && originals == 0,
            "NAS previews are published before work on the original begins");
        var finalA = a.MoveNextAsync().AsTask();
        var finalSame = same.MoveNextAsync().AsTask();
        var finalB = b.MoveNextAsync().AsTask();
        try
        {
            if (!await started.WaitAsync(TimeSpan.FromSeconds(5)) || !await started.WaitAsync(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Original decoder did not start.");
            assert(await c.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)) &&
                c.Current.Pixels == "nas" && nasCalls == 3 && originals == 2,
                "Fast previews are independent of busy originals and identical requests share both stages");
        }
        finally { release.Set(); }
        assert(await finalA && await finalSame && await finalB && a.Current.Quality == ThumbnailQuality.Final,
            "The original replaces the preview for each subscriber");
        assert(await service.LoadAsync("a", default) == "final" && nasCalls == 3 && originals == 2,
            "A final memory hit bypasses both external caches and original decoding");
    }

    /// <summary>Exercises COM misses and failures, retained previews, and memory eviction.</summary>
    private static async Task CheckFallbackAsync(Action<bool, string> assert)
    {
        int windows = 0, original = 0;
        var service = Service(new Provider((request, _) =>
        {
            windows++;
            if (request.Path == "com") throw new COMException("Simulated");
            return request.Path == "miss" ? null : Result(request, "win", ThumbnailSource.WindowsCache);
        }), new Provider((request, _) =>
        {
            original++;
            if (request.Path == "broken") throw new InvalidDataException("Simulated");
            return Result(request, "final", ThumbnailSource.Original);
        }), capacity: 4);
        await service.SetSubDirectoryProviders([new Provider((_, _) => throw new InvalidDataException("Simulated corrupt external JPEG"))]);
        using var tile = new TileLease(new ImageThumbnailViewModel<string>("broken", service));
        await tile.Model.LoadAsync();
        assert(tile.Model.Preview == "win", "Failed original improvement preserves a usable provisional preview");
        using var recycled = new TileLease(new ImageThumbnailViewModel<string>("broken", service));
        await recycled.Model.LoadAsync();
        assert(recycled.Model.Preview == "win" && windows == 1 && original == 2,
            "A memory preview retains its source and still attempts improvement");
        assert(await service.LoadAsync("com", default) == "final" && await service.LoadAsync("miss", default) == "final",
            "A COM failure and a Windows cache miss both fall back to the original");
        await service.LoadAsync("com", default);
        assert(windows == 4 && original == 5, "The single shared budget evicts the least recently used thumbnail");
    }

    /// <summary>Confirms a final cache entry is invalidated when the original stamp changes.</summary>
    private static async Task CheckStampAsync(Action<bool, string> assert)
    {
        long version = 1;
        int reads = 0;
        var service = new ProgressiveThumbnailService<string>(new Provider((_, _) => null), new Provider((request, _) =>
        {
            Interlocked.Increment(ref reads);
            return Result(request, request.Stamp.ModifiedTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ThumbnailSource.Original);
        }), readStamp: _ => new SourceStamp(1, Interlocked.Read(ref version)));
        var initial = await service.LoadAsync("photo", default);
        var reused = await service.LoadAsync("photo", default);
        Interlocked.Increment(ref version);
        var changed = await service.LoadAsync("photo", default);
        assert(initial == "1" && reused == "1" && changed == "2" && reads == 2,
            "The original stamp invalidates even a final cached raster");
    }

    /// <summary>Checks that recycling never releases a non-interruptible decode slot prematurely.</summary>
    private static async Task CheckCancellationAsync(Action<bool, string> assert)
    {
        using var started = new SemaphoreSlim(0);
        using var release = new ManualResetEventSlim();
        var service = Service(new Provider((_, _) => null), new Provider((request, _) =>
        {
            started.Release();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return Result(request, request.Path, ThumbnailSource.Original);
        }));
        using var cancel = new CancellationTokenSource();
        var a = service.LoadAsync("old-a", cancel.Token);
        var b = service.LoadAsync("old-b", cancel.Token);
        if (!await started.WaitAsync(TimeSpan.FromSeconds(5)) || !await started.WaitAsync(TimeSpan.FromSeconds(5)))
            throw new TimeoutException("Expected two original decoders.");
        cancel.Cancel();
        await service.SetSubDirectoryProviders([new Provider((request, _) => Result(request, "new NAS", ThumbnailSource.SubDirectoryCache))]);
        await using var c = service.StreamAsync("new", default).GetAsyncEnumerator();
        try
        {
            assert(await c.MoveNextAsync() && c.Current.Pixels == "new NAS",
                "Changing folders permits the new provisional thumbnail while obsolete work remains blocked");
            var final = c.MoveNextAsync().AsTask();
            assert(!await started.WaitAsync(TimeSpan.FromMilliseconds(100)) && !final.IsCompleted,
                "Canceled native operations retain their original slots until returning");
            release.Set();
            assert(await final && c.Current.Pixels == "new", "Only the new folder's final result is published");
        }
        finally { release.Set(); }
        foreach (var task in (Task<string>[])[a, b])
        {
            try { await task; assert(false, "Old requests must be canceled"); }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>Checks that hung providers retain their worker but no longer block a visible result.</summary>
    private static async Task CheckTimeoutsAsync(Action<bool, string> assert)
    {
        foreach (var (subBlocked, windowsBlocked) in (ValueTuple<bool, bool>[])[(true, false), (false, true), (true, true)])
        {
            using var release = new ManualResetEventSlim();
            int active = 0;
            var watch = Stopwatch.StartNew();
            var service = new ProgressiveThumbnailService<string>(
                new Provider((request, _) => windowsBlocked ? Block(request) : Result(request, "windows", ThumbnailSource.WindowsCache)),
                new Provider((request, _) => Result(request, "original", ThumbnailSource.Original)),
                readStamp: _ => new(1, 1), previewTimeout: TimeSpan.FromMilliseconds(100));
            await service.SetSubDirectoryProviders(subBlocked ? [new Provider((request, _) => Block(request))] : []);
            try
            {
                await using var old = service.StreamAsync("old", default).GetAsyncEnumerator();
                assert(await old.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)) &&
                    old.Current.Pixels == (windowsBlocked ? "original" : "windows"),
                    "The visible request falls back past blocked providers");
                var firstMs = watch.Elapsed.TotalMilliseconds;
                bool finalNeeded = !windowsBlocked;
                if (finalNeeded) assert(await old.MoveNextAsync() && old.Current.Pixels == "original",
                    "Windows preview is followed by the original");
                await service.SetSubDirectoryProviders([]);
                assert(active == (subBlocked && windowsBlocked ? 2 : 1),
                    "Changing folders leaves exactly the actual noninterruptible operations active");
                Console.WriteLine(FormattableString.Invariant(
                    $"J1 simulation | blocked_cache={subBlocked} blocked_windows={windowsBlocked} fallback_ms={firstMs:F1} active_after_navigation={active}"));
                release.Set();
                await WaitUntilAsync(() => Volatile.Read(ref active) == 0);
                assert(await service.LoadAsync("new", default) == "original",
                    "Late provider exits cannot publish in the new scope");
            }
            finally
            {
                release.Set();
                await WaitUntilAsync(() => Volatile.Read(ref active) == 0);
            }

            /// <summary>Models a synchronous cache call that ignores cancellation and can fault late.</summary>
            ThumbnailResult<string> Block(ThumbnailRequest request)
            {
                Interlocked.Increment(ref active);
                try
                {
                    if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException(request.Path);
                    throw new COMException("Late cache failure.");
                }
                finally { Interlocked.Decrement(ref active); }
            }
        }
    }

    /// <summary>Saturates the network stamp lane and verifies that a local request can still render.</summary>
    private static async Task CheckStampLanesAsync(Action<bool, string> assert)
    {
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        int entered = 0, active = 0;
        var service = new ProgressiveThumbnailService<string>(new Provider((_, _) => null),
            new Provider((request, _) => Result(request, request.Path, ThumbnailSource.Original)),
            readStamp: path =>
            {
                if (!path.StartsWith("remote", StringComparison.Ordinal)) return new(1, 1);
                Interlocked.Increment(ref active);
                Interlocked.Increment(ref entered);
                try
                {
                    if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException(path);
                    return new(1, 1);
                }
                finally { Interlocked.Decrement(ref active); }
            }, isRemote: path => path.StartsWith("remote", StringComparison.Ordinal));
        var pending = Enumerable.Range(0, 4).Select(i => service.LoadAsync($"remote-{i}", cancel.Token)).ToArray();
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref entered) == 2);
            cancel.Cancel();
            await service.SetSubDirectoryProviders([]);
            assert(await service.LoadAsync("local", default).WaitAsync(TimeSpan.FromSeconds(5)) == "local" &&
                active == 2 && entered == 2, "Two saturated network stamps leave the local stamp lane free");
            Console.WriteLine($"J1 simulation | remote_stamps_active_after_cancellation={active} local_result=1");
            foreach (var task in pending)
            {
                try { await task; assert(false, "Old stamp request must be canceled"); }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            release.Set();
            await WaitUntilAsync(() => Volatile.Read(ref active) == 0);
        }
    }

    /// <summary>Tests a source changing both before and after the first progressive publication.</summary>
    private static async Task CheckProgressiveFreshnessAsync(Action<bool, string> assert)
    {
        foreach (bool changeInPreview in (bool[])[true, false])
        {
            long version = 1;
            var service = new ProgressiveThumbnailService<string>(new Provider((_, _) => null),
                new Provider((request, _) =>
                {
                    if (!changeInPreview && request.Stamp.ModifiedTicks == 1)
                    {
                        Interlocked.Increment(ref version);
                        throw new InvalidDataException("Old decode failed.");
                    }
                    return Result(request, "final", ThumbnailSource.Original);
                }), readStamp: _ => new(1, Interlocked.Read(ref version)), previewTimeout: TimeSpan.FromSeconds(2));
            await service.SetSubDirectoryProviders([new Provider((request, _) =>
            {
                if (changeInPreview && request.Stamp.ModifiedTicks == 1) Interlocked.Increment(ref version);
                return Result(request, $"preview-{request.Stamp.ModifiedTicks}", ThumbnailSource.SubDirectoryCache);
            })]);
            using var tile = new TileLease(new ImageThumbnailViewModel<string>("original", service));
            var updates = new List<string?>();
            tile.Model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(tile.Model.Preview)) updates.Add(tile.Model.Preview);
            };
            await tile.Model.LoadAsync();
            assert(tile.Model.Preview == "final" && updates.Contains("preview-2") &&
                (changeInPreview ? !updates.Contains("preview-1") : updates.IndexOf(null) > updates.IndexOf("preview-1")),
                "A confirmed source change suppresses or clears stale pixels and retries once");
        }
    }

    /// <summary>Ensures a retry cannot rejoin a stale shared flight while another subscriber still holds it.</summary>
    private static async Task CheckSharedSourceChangeAsync(Action<bool, string> assert)
    {
        long version = 1;
        var service = new ProgressiveThumbnailService<string>(new Provider((_, _) => null),
            new Provider((request, _) =>
            {
                if (request.Stamp.ModifiedTicks == 1) Interlocked.Increment(ref version);
                return Result(request, $"original-{request.Stamp.ModifiedTicks}", ThumbnailSource.Original);
            }), readStamp: _ => new(1, Interlocked.Read(ref version)));
        await service.SetSubDirectoryProviders([new Provider((request, _) =>
            Result(request, "external", ThumbnailSource.SubDirectoryCache))]);
        await using var a = service.StreamAsync("shared-original", default).GetAsyncEnumerator();
        await using var b = service.StreamAsync("shared-original", default).GetAsyncEnumerator();
        assert(await a.MoveNextAsync() && await b.MoveNextAsync(), "Both subscribers acquire the same source generation");
        try { await a.MoveNextAsync(); assert(false, "First subscriber should see the confirmed source change"); }
        catch (ThumbnailSourceChangedException) { }
        assert(await service.LoadAsync("shared-original", default) == "original-2",
            "A new subscriber avoids the stale flight still held by the second subscriber");
        try { await b.MoveNextAsync(); assert(false, "Second subscriber should see the same source change"); }
        catch (ThumbnailSourceChangedException) { }
    }

    /// <summary>Verifies explicit refresh with identical stamps and retains the other folder's final raster.</summary>
    private static async Task CheckExplicitRefreshAsync(string root, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "thumb-refresh")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "thumb-other")).FullName;
        var path = Path.Combine(folder, "file.jpg");
        var otherPath = Path.Combine(other, "file.jpg");
        File.WriteAllText(path, "old");
        File.WriteAllText(otherPath, "outside");
        var service = new ProgressiveThumbnailService<string>(new Provider((_, _) => null),
            new Provider((request, _) => Result(request, File.ReadAllText(request.Path), ThumbnailSource.Original)));
        await service.LoadAsync(path, default);
        await service.LoadAsync(otherPath, default);
        var originalStamp = SourceStamp.Read(path);
        var otherStamp = File.GetLastWriteTimeUtc(otherPath);
        File.WriteAllText(path, "new");
        File.WriteAllText(otherPath, "updated");
        File.SetLastWriteTimeUtc(path, new(originalStamp.ModifiedTicks, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(otherPath, otherStamp);
        assert(SourceStamp.Read(path) == originalStamp && await service.LoadAsync(path, default) == "old",
            "A normal return reuses a final raster with an identical stamp");
        await service.SetSubDirectoryProviders([], folder);
        assert(await service.LoadAsync(path, default) == "new" && await service.LoadAsync(otherPath, default) == "outside",
            "Explicit refresh renews only the target folder despite identical stamps");
    }

    /// <summary>Checks immutable configuration, naming collisions and its shared selection policy.</summary>
    private static async Task CheckConfigurationAsync(string root, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "thumbnail-configuration")).FullName;
        var path = Path.Combine(folder, "custom.json");
        var standard = ThumbnailProvidersConfiguration.Load(path);
        assert(standard.SubDirectories.Single() == new ThumbnailSubDirectory(".thumb", "{FileName}.jpg"),
            "The missing configuration resolves to the shipped Lightcraft convention");
        foreach (var json in (string[])[
            """{"SubDirectories":[{"Name":"../a","FileNamePattern":"{FileName}.jpg"}]}""",
            """{"SubDirectories":[{"Name":"C:\\bad","FileNamePattern":"{FileName}.jpg"}]}""",
            """{"SubDirectories":[{"Name":"cache","FileNamePattern":"{unknown}.jpg"}]}""",
            """{"SubDirectories":[{"Name":"cache","FileNamePattern":"../{FileName}"}]}""",
            """{"SubDirectories":[{"Name":"cache","FileNamePattern":"{FileName}"},{"Name":"CACHE","FileNamePattern":"{FileName}"}]}""",
            """{"SubDirectories":[{"Name":"..","FileNamePattern":"{FileName}"}]}"""])
        {
            await File.WriteAllTextAsync(path, json);
            try { _ = ThumbnailProvidersConfiguration.Load(path); assert(false, "Invalid configuration accepted"); }
            catch (InvalidDataException ex) { assert(ex.Message.Contains(path), "The configuration diagnostic includes its location"); }
        }

        await File.WriteAllTextAsync(path, """
            {"SubDirectories":[{"Name":"first","FileNamePattern":"{FileNameWithoutExtension}{Extension}.jpg"},
             {"Name":"second","FileNamePattern":"{FileName}.jpg"}]}
            """);
        var config = ThumbnailProvidersConfiguration.Load(path);
        assert(config.SubDirectories[0].ResolveFileName("été.JPG") == "été.JPG.jpg" &&
            config.SubDirectories[1].ResolveFileName("été.jpeg") == "été.jpeg.jpg",
            "All substitution tokens preserve case, extensions and Unicode");
        var top = Directory.CreateDirectory(Path.Combine(folder, "first", "below")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(folder, "series", "second", "below")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(folder, "first-originals")).FullName;
        foreach (var dir in (string[])[top, nested, sibling]) File.WriteAllText(Path.Combine(dir, "image.JPG"), "x");
        assert(ImageCatalog.Formats.ImageSelection.Enumerate(folder, default, recursive: true,
            thumbnailProviders: config).SequenceEqual([Path.Combine(sibling, "image.JPG")]),
            "Recursive selection excludes whole configured segments at every depth");
        var browser = new ImageCatalog.Wpf.Features.DirectoryNavigation.DirectoryBrowser(config);
        assert((await browser.ScanAsync(top, default)).Files.Count == 0,
            "Desktop and CLI selection share the same configured exclusion");

        var original = Path.Combine(folder, "été.JPG");
        File.WriteAllText(original, "original");
        File.SetLastWriteTimeUtc(original, DateTime.UtcNow.AddMinutes(-1));
        var first = Path.Combine(folder, "first", "été.JPG.jpg");
        var second = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "second")).FullName, "été.JPG.jpg");
        File.WriteAllText(first, "bad");
        File.WriteAllText(second, "usable");
        var service = new ProgressiveThumbnailService<string>(new Provider((_, _) => null),
            new Provider((request, _) => Result(request, "original", ThumbnailSource.Original)),
            previewTimeout: TimeSpan.FromSeconds(2));
        await service.SetSubDirectoryProviders(config.SubDirectories.Select(definition =>
            new SubDirectoryThumbnailProvider<string>(folder, definition, (stream, _, request, _, _) =>
            {
                using var reader = new StreamReader(stream);
                var pixels = reader.ReadToEnd();
                if (pixels == "bad") throw new InvalidDataException("Broken first companion.");
                return Result(request, pixels, ThumbnailSource.SubDirectoryCache);
            }, [original])).ToArray());
        try
        {
            await using var requests = service.StreamAsync(original, default).GetAsyncEnumerator();
            assert(await requests.MoveNextAsync() && requests.Current.Pixels == "usable" &&
                requests.Current.ExternalPath == second && File.ReadAllText(first) == "bad",
                "A failed first configured provider falls back to the next without modifying either cache");
        }
        finally { await service.SetSubDirectoryProviders([]); }

        var standardRule = standard.SubDirectories[0];
        var distinct = new SubDirectoryThumbnailIndex(["DSC08344.JPG.jpg"], standardRule, ["DSC08344.JPG", "dsc08344.jpg"]);
        assert(distinct.Find("DSC08344.JPG") == "DSC08344.JPG.jpg" && distinct.Find("dsc08344.jpg") is null,
            "A thumbnail owned by one original cannot fall back to another original distinguished by case");
        var exact = new SubDirectoryThumbnailIndex(["DSC08344.JPG.jpg", "dsc08344.jpg.jpg"], standardRule,
            ["DSC08344.JPG", "dsc08344.jpg"]);
        assert(exact.Find("dsc08344.jpg") == "dsc08344.jpg.jpg", "Each case-distinct original keeps its exact thumbnail");
        var conflated = new SubDirectoryThumbnailIndex(["photo.jpg"], new("preview", "{FileNameWithoutExtension}.jpg"),
            ["photo.jpeg", "photo.png"]);
        assert(conflated.Find("photo.jpeg") is null && conflated.Find("photo.png") is null,
            "A configured rule cannot assign one exact thumbnail to two originals with different extensions");
    }

    /// <summary>Exercises cache creation, same-stamp rewrites, concurrent notifications and recreation.</summary>
    private static async Task CheckIndexInvalidationAsync(string root, Action<bool, string> assert)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "thumb-invalidation")).FullName;
        var path = Path.Combine(folder, "NAME.JPG");
        File.WriteAllText(path, "original");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-2));
        var request = new ThumbnailRequest(path, SourceStamp.Read(path));
        var rule = ThumbnailProvidersConfiguration.Default.SubDirectories[0];
        using var provider = new SubDirectoryThumbnailProvider<string>(folder, rule, (stream, _, request, _, _) =>
        {
            using var reader = new StreamReader(stream);
            return Result(request, reader.ReadToEnd(), ThumbnailSource.SubDirectoryCache);
        }, [path]);
        assert(provider.Read(request, default) is null, "A missing configured cache is initially a normal miss");

        var cacheFolder = Directory.CreateDirectory(Path.Combine(folder, rule.Name)).FullName;
        var fallback = Path.Combine(cacheFolder, "name.jpg.jpg");
        File.WriteAllText(fallback, "old");
        ThumbnailResult<string>? found = null;
        await WaitUntilAsync(() => (found = provider.Read(request, default))?.Pixels == "old");
        var old = found!;
        var stamp = SourceStamp.Read(fallback);
        File.WriteAllText(fallback, "new");
        File.SetLastWriteTimeUtc(fallback, new(stamp.ModifiedTicks, DateTimeKind.Utc));
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(provider.Invalidate)));
        await WaitUntilAsync(() => (found = provider.Read(request, default))?.Pixels == "new");
        assert(SourceStamp.Read(fallback) == stamp && !provider.IsCurrent(old) && found!.ExternalRevision != old.ExternalRevision,
            "Concurrent invalidations expire pixels even when the external stamp is identical");

        var exact = Path.Combine(cacheFolder, "NAME.JPG.jpg");
        if (!OperatingSystem.IsWindows())
        {
            File.WriteAllText(exact, "exact");
            provider.Invalidate();
            var previous = found!;
            await WaitUntilAsync(() => (found = provider.Read(request, default))?.ExternalPath == exact);
            assert(!provider.IsCurrent(previous), "The resolved path must still identify the cached bitmap");
        }

        Directory.Delete(cacheFolder, recursive: true);
        provider.Invalidate();
        assert(provider.Read(request, default) is null, "Deleting the cache returns a miss");
        Directory.CreateDirectory(cacheFolder);
        File.WriteAllText(exact, "recreated");
        await WaitUntilAsync(() => (found = provider.Read(request, default))?.Pixels == "recreated");
        assert(found!.ExternalPath == exact && File.ReadAllText(path) == "original",
            "A recreated directory is indexed again without changing the original");
    }

    /// <summary>Ensures a decode started before refresh cannot reinsert its obsolete pixels.</summary>
    private static async Task CheckLateRefreshAsync(string root, Action<bool, string> assert)
    {
        var folder = Path.Combine(root, "late-refresh");
        var path = Path.Combine(folder, "source.JPG");
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int reads = 0, finished = 0;
        var service = new ProgressiveThumbnailService<string>(new Provider((_, _) => null),
            new Provider((request, _) =>
            {
                if (Interlocked.Increment(ref reads) != 1) return Result(request, "new", ThumbnailSource.Original);
                started.Set();
                try
                {
                    if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
                    return Result(request, "old", ThumbnailSource.Original);
                }
                finally { Interlocked.Increment(ref finished); }
            }), readStamp: _ => new(1, 1));
        var old = service.LoadAsync(path, default);
        try
        {
            if (!started.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Old decode never started.");
            await service.SetSubDirectoryProviders([], folder);
            assert(await service.LoadAsync(path, default) == "new", "New scope can publish while the old decode finishes");
            try { await old; assert(false, "Old subscriber must be canceled"); }
            catch (OperationCanceledException) { }
            release.Set();
            await WaitUntilAsync(() => Volatile.Read(ref finished) == 1);
            assert(await service.LoadAsync(path, default) == "new" && reads == 2,
                "The old request cannot repopulate the invalidated cache");
        }
        finally
        {
            release.Set();
            await WaitUntilAsync(() => Volatile.Read(ref finished) == 1);
        }
    }

    /// <summary>Checks that canceled network decodes keep their slots without delaying a local original.</summary>
    private static async Task CheckOriginalLanesAsync(Action<bool, string> assert)
    {
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        int entered = 0, active = 0;
        var service = new ProgressiveThumbnailService<string>(new Provider((_, _) => null),
            new Provider((request, _) =>
            {
                if (!request.Path.StartsWith("remote", StringComparison.Ordinal))
                    return Result(request, request.Path, ThumbnailSource.Original);
                var number = Interlocked.Increment(ref entered);
                if (number <= 2)
                {
                    Interlocked.Increment(ref active);
                    try
                    {
                        if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException(request.Path);
                        return Result(request, "obsolete", ThumbnailSource.Original);
                    }
                    finally { Interlocked.Decrement(ref active); }
                }
                return Result(request, "fresh", ThumbnailSource.Original);
            }), readStamp: _ => new(1, 1), isRemote: path => path.StartsWith("remote", StringComparison.Ordinal));
        var pending = Enumerable.Range(0, 3).Select(i => service.LoadAsync($"remote-{i}", cancel.Token)).ToArray();
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref active) == 2);
            cancel.Cancel();
            await service.SetSubDirectoryProviders([]);
            var watch = Stopwatch.StartNew();
            assert(await service.LoadAsync("local-original", default).WaitAsync(TimeSpan.FromSeconds(4)) == "local-original" &&
                active == 2 && entered == 2, "A local original renders while both network decode slots stay occupied");
            Console.WriteLine(FormattableString.Invariant(
                $"K1 simulation | local_final_ms={watch.Elapsed.TotalMilliseconds:F1} network_decodes_active={active}"));
            foreach (var task in pending)
            {
                try { await task; assert(false, "Old requests must not publish after navigation"); }
                catch (OperationCanceledException) { }
            }
            release.Set();
            await WaitUntilAsync(() => Volatile.Read(ref active) == 0);
            assert(await service.LoadAsync("remote-0", default) == "fresh" && entered == 3,
                "Late network results never repopulate the memory cache");
        }
        finally
        {
            release.Set();
            await WaitUntilAsync(() => Volatile.Read(ref active) == 0);
        }
    }

    /// <summary>Verifies that a potentially blocking drive classifier is bounded and asynchronous.</summary>
    private static async Task CheckClassificationAsync(Action<bool, string> assert)
    {
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        int entered = 0;
        var lanes = new ImageCatalog.Wpf.Features.DirectoryNavigation.DirectoryIoLanes(_ =>
        {
            Interlocked.Increment(ref entered);
            if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
            return true;
        }, 2, 2);
        // Keep the call's synchronous prefix distinct from its returned task.
        var returned = new TaskCompletionSource<Task<int>[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = Task.Run(() => returned.SetResult(Enumerable.Range(0, 4)
            .Select(i => lanes.RunAsync($"mapped-{i}", () => i, cancel.Token)).ToArray()));
        try
        {
            var pending = await returned.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await WaitUntilAsync(() => Volatile.Read(ref entered) == 2);
            cancel.Cancel();
            release.Set();
            try { await Task.WhenAll(pending); }
            catch (OperationCanceledException) { }
            assert(entered == 2, "Only two classifications run and the caller returns without waiting for either");
        }
        finally
        {
            release.Set();
            await caller;
        }
    }

    /// <summary>Rechecks a preferred provider after publishing a cached Windows preview without delay.</summary>
    private static async Task CheckWindowsReevaluationAsync(Action<bool, string> assert)
    {
        using var release = new ManualResetEventSlim();
        int available = 0, windowsReads = 0;
        var service = new ProgressiveThumbnailService<string>(new Provider((request, _) =>
        {
            windowsReads++;
            return Result(request, "windows", ThumbnailSource.WindowsCache);
        }), new Provider((_, _) => throw new InvalidDataException("Original unavailable.")),
            readStamp: _ => new(1, 1), previewTimeout: TimeSpan.FromSeconds(3));
        await service.SetSubDirectoryProviders([new Provider((request, _) =>
        {
            if (Volatile.Read(ref available) == 0) return null;
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return Result(request, "external", ThumbnailSource.SubDirectoryCache);
        })]);
        using var first = new TileLease(new ImageThumbnailViewModel<string>("original", service));
        await first.Model.LoadAsync();
        assert(first.Model.Preview == "windows", "The initially missing preferred provider falls back to Windows");
        Interlocked.Exchange(ref available, 1);

        await using var retry = service.StreamAsync("original", default).GetAsyncEnumerator();
        try
        {
            assert(await retry.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1)) && retry.Current.Pixels == "windows",
                "The memory preview publishes without waiting for a preferred provider");
            var improving = retry.MoveNextAsync().AsTask();
            release.Set();
            assert(await improving && retry.Current.Pixels == "external" && windowsReads == 1,
                "A newly available preferred preview can improve the cached Windows raster");
        }
        finally { release.Set(); }
    }

    /// <summary>Validates actual substitutions rather than accepting a matching invalid filesystem entry.</summary>
    private static void CheckCalculatedNames(Action<bool, string> assert)
    {
        string[] originals = [".profil", "été{Extension}", "portrait", "CON.JPG", ".jpg"];
        var defaultRule = ThumbnailProvidersConfiguration.Default.SubDirectories[0];
        var standard = new SubDirectoryThumbnailIndex([".profil.jpg", "été{Extension}.jpg", "portrait.jpg"],
            defaultRule, originals);
        assert(standard.Find(".profil") == ".profil.jpg" && standard.Find("été{Extension}") == "été{Extension}.jpg" &&
            standard.Find("portrait") == "portrait.jpg", "Dot-leading, literal braces, Unicode and extensionless names work");
        var stem = new SubDirectoryThumbnailIndex(["CON", "portrait"], new("preview", "{FileNameWithoutExtension}"), originals);
        assert(stem.Find("CON.JPG") is null && stem.Find(".jpg") is null && stem.Find("portrait") == "portrait",
            "Actual reserved or empty names are rejected and a normal stem still matches");
        var extension = new ThumbnailSubDirectory("preview", "{Extension}");
        assert(extension.ResolveSafeFileName("portrait") is null &&
            new ThumbnailSubDirectory("preview", "{FileNameWithoutExtension}.").ResolveSafeFileName("portrait.JPG") is null,
            "An absent extension or a trailing dot cannot become a cache lookup");
    }

    /// <summary>Verifies successive invalidation scopes share the same two subdirectory worker slots.</summary>
    private static async Task CheckIndexWorkLimitAsync(Action<bool, string> assert)
    {
        using var release = new ManualResetEventSlim();
        int entered = 0, active = 0;
        var provider = new Provider((_, _) =>
        {
            Interlocked.Increment(ref entered);
            Interlocked.Increment(ref active);
            try
            {
                if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
                return null;
            }
            finally { Interlocked.Decrement(ref active); }
        });
        var service = new ProgressiveThumbnailService<string>(new Provider((_, _) => null),
            new Provider((request, _) => Result(request, "final", ThumbnailSource.Original)),
            readStamp: _ => new(1, 1), previewTimeout: TimeSpan.FromMilliseconds(200));
        await service.SetSubDirectoryProviders([provider]);
        var old = Task.WhenAll(service.LoadAsync("a", default), service.LoadAsync("b", default));
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref active) == 2);
            await old;
            for (int i = 0; i < 3; i++)
            {
                await service.SetSubDirectoryProviders([provider]);
                assert(await service.LoadAsync($"new-{i}", default) == "final" && entered == 2 && active == 2,
                    "Repeated index scopes cannot create a third active subdirectory operation");
            }
        }
        finally
        {
            release.Set();
            await WaitUntilAsync(() => Volatile.Read(ref active) == 0);
        }
    }

    /// <summary>Awaits worker evidence rather than relying on a fixed sleep.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    /// <summary>Measures a simulated first screen using independent read sizes and representative operation delays.</summary>
    internal static async Task MeasureAsync()
    {
        const int screen = 24;
        var paths = Enumerable.Range(0, 500).Select(i => $"IMG_{i:D4}.JPG").ToArray();
        foreach (bool progressive in (bool[])[false, true])
        {
            int nasReads = 0, reads = 0, active = 0, peak = 0;
            var original = new Provider((request, _) =>
            {
                lock (requestLock)
                {
                    reads++;
                    peak = int.Max(peak, ++active);
                }
                Thread.Sleep(35);
                lock (requestLock) active--;
                return Result(request, "final", ThumbnailSource.Original) with { Bytes = 384 * 256 * 4 };
            });
            var service = Service(new Provider((_, _) => null), original, capacity: 64L * 1024 * 1024);
            if (progressive)
                await service.SetSubDirectoryProviders([new Provider((request, _) =>
                {
                    Interlocked.Increment(ref nasReads);
                    Thread.Sleep(3);
                    return Result(request, "nas", ThumbnailSource.SubDirectoryCache);
                })]);
            var watch = Stopwatch.StartNew();
            var firstSeen = new double[screen];
            var previewSeen = new double[screen];
            await Task.WhenAll(Enumerable.Range(0, screen).Select(async i =>
            {
                await foreach (var result in service.StreamAsync(paths[i], default))
                {
                    if (firstSeen[i] == 0) firstSeen[i] = watch.Elapsed.TotalMilliseconds;
                    if (result.Quality == ThumbnailQuality.Preview) previewSeen[i] = watch.Elapsed.TotalMilliseconds;
                }
            }));
            Console.WriteLine(FormattableString.Invariant(
                $"I12 simulation | progressive={progressive} first_ms={firstSeen.Min():F1} first_screen_ms={firstSeen.Max():F1} preview_screen_ms={previewSeen.Max():F1} final_ms={watch.Elapsed.TotalMilliseconds:F1} originals={reads} nas={nasReads} original_peak={peak} modeled_bytes={reads * 13212058L + nasReads * 16179L} final_pixel_bytes={screen * 384 * 256 * 4}"));
        }
    }

    private static readonly object requestLock = new();

    /// <summary>Creates a service over stable simulated source stamps.</summary>
    private static ProgressiveThumbnailService<string> Service(Provider windows, Provider original, long capacity = 64) =>
        new(windows, original, capacity, _ => new SourceStamp(1, 1));

    /// <summary>Creates a small synthetic thumbnail with explicit provenance.</summary>
    private static ThumbnailResult<string> Result(ThumbnailRequest request, string pixels, ThumbnailSource source) =>
        new(request, pixels, 1, 1, 4, source, source == ThumbnailSource.Original ? ThumbnailQuality.Final : ThumbnailQuality.Preview);

    /// <summary>Supplies a deterministic provider operation.</summary>
    private sealed class Provider(Func<ThumbnailRequest, CancellationToken, ThumbnailResult<string>?> read) : IThumbnailProvider<string>
    {
        /// <inheritdoc />
        public ThumbnailResult<string>? Read(ThumbnailRequest request, CancellationToken token) => read(request, token);
    }

    /// <summary>Releases a portable tile at the end of the assertion scope.</summary>
    private sealed class TileLease(ImageThumbnailViewModel<string> model) : IDisposable
    {
        public ImageThumbnailViewModel<string> Model => model;
        /// <inheritdoc />
        public void Dispose() => model.Retire();
    }
}
