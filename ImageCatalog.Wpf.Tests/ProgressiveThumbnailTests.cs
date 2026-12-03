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
        CheckNas(root, assert);
        await CheckSharingAsync(assert);
        await CheckFallbackAsync(assert);
        await CheckStampAsync(assert);
        await CheckCancellationAsync(assert);
    }

    /// <summary>Checks exact names, case collisions, staleness and bounded read-only disk access.</summary>
    private static void CheckNas(string root, Action<bool, string> assert)
    {
        string[] names = ["DSC08344.JPG.jpg", "dsc08344.jpg.jpg", "école été.jpeg.jpg", "photo.png.jpg", "photo.jpeg.jpg"];
        var index = new NasThumbnailIndex(names);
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
        NasThumbnailProvider<string> CreateProvider() => new(directory, (stream, request, stamp, _) =>
        {
            using var reader = new StreamReader(stream);
            return Result(request, reader.ReadToEnd(), ThumbnailSource.NasCache) with { ExternalStamp = stamp };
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
        service.SetNasProvider(new Provider((request, _) =>
        {
            Interlocked.Increment(ref nasCalls);
            return Result(request, "nas", ThumbnailSource.NasCache);
        }));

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
        service.SetNasProvider(new Provider((_, _) => throw new InvalidDataException("Simulated corrupt NAS JPEG")));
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
        service.SetNasProvider(new Provider((request, _) => Result(request, "new NAS", ThumbnailSource.NasCache)));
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
                service.SetNasProvider(new Provider((request, _) =>
                {
                    Interlocked.Increment(ref nasReads);
                    Thread.Sleep(3);
                    return Result(request, "nas", ThumbnailSource.NasCache);
                }));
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
