using System.Diagnostics;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.People;
using ImageCatalog.Wpf.Features.Settings;

namespace ImageCatalog.Wpf.Tests;

internal static partial class Program
{
    /// <summary>Checks crop geometry independently of WPF and its agreement with oriented overlays.</summary>
    private static void CheckValidationCrops()
    {
        foreach (var width in new[] { 1920, 1440 })
        foreach (int percent in new[] { 1, 2, 5, 10 })
        {
            int height = width == 1920 ? 1440 : 1920;
            float fraction = percent / 100f;
            var groupFace = new FaceRectangle(.1f, .2f, fraction, fraction * width / height);
            var box = FaceValidationCrop.Create(groupFace, width, height, 1.8);
            int edge = int.Max(box.Width, box.Height);
            Assert(ValidationPresentation.PreferPortrait(groupFace, width, height, edge, 128, percent * 30) ==
                (percent <= 2), $"Small group face at {percent}% on {width}px uses the sharper representation.");
            Assert(!ValidationPresentation.PreferPortrait(groupFace, width, height, edge, 128, 12),
                "A tiny SQLite thumbnail cannot displace a better crop.");
        }
        var historical = new CatalogOccurrenceSummary(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null,
            false, true, null, true, new(.1f,.2f,.2f,.2f), .95f, PortraitAvailability.Stored, VerificationPending: true)
            { IsHumanConfirmed = true, HasHumanConflict = true };
        var auto = historical with { PersonId = Guid.NewGuid(), IsHumanConfirmed = false,
            AutomaticStatus = AutomaticFaceStatus.Fragile, Admission = .25, Reliable = .75, AssociationSimilarity = .85 };
        var free = auto with { IsCurrent = true, VerificationPending = false, IsIgnored = false, PersonId = null, HasEvaluation = true };
        var linked = free with { PersonId = auto.PersonId };
        bool Allows(string action, params CatalogOccurrenceSummary[] rows) =>
            PeopleActions.Allows(action, PersonState.Active, auto.PersonId, rows);
        Assert(Allows("delete") && Allows("unknown") && !Allows("visible") &&
            PeopleActions.Allows("visible", PersonState.Unknown, auto.PersonId, []) &&
            PeopleActions.Allows("delete", PersonState.Unknown, auto.PersonId, []) &&
            !PeopleActions.Allows("delete", null, null, []), "Directory actions depend on visible identity state.");
        Assert(Allows("attach", free, linked) && !Allows("create-attach", free, linked) && Allows("create-attach", free) &&
            Allows("confirm-auto", linked) && Allows("representative", linked) && Allows("review", free) &&
            !Allows("review", free, linked) && !Allows("representative", linked, linked) && !Allows("veto", free, linked),
            "Mixed and multiple selections share one assignment command and disable single-target actions.");
        Assert(!Allows("attach", historical) && !Allows("attach", free with { IsIgnored = true }) &&
            Allows("restore", free with { IsIgnored = true }) && Allows("ignore", free) &&
            !Allows("confirm-auto", linked with { IsHumanConfirmed = true, AutomaticStatus = AutomaticFaceStatus.None }),
            "Historical, ignored and confirmed rows retain their distinct actions.");
        foreach (var (sample, expectedColour) in new[]
        {
            (auto with { IsHumanAssociation = true }, "#FFFFFF"),
            (auto with { IsHumanConfirmed = true, AssociationSimilarity = null }, "#FFFFFF"),
            (auto with { IsHumanConfirmed = true }, "#FFFFFF"),
            (auto with { AnchorSimilarity = .25 }, "#FFABAB"),
            (auto with { AnchorSimilarity = .5 }, "#FFE790"),
            (auto with { AnchorSimilarity = .375 }, "#FFC99E"),
            (auto, "#F0F3F8"),
            (auto with { AnchorSimilarity = double.BitIncrement(.25) }, "#FFABAB"),
            (auto with { AnchorSimilarity = double.BitDecrement(.5) }, "#FFE790"),
            (auto with { AnchorSimilarity = double.BitDecrement(.75) }, "#D1E6A0"),
            (auto with { AnchorSimilarity = .75 }, "#D1E6A0"),
            (auto with { AnchorSimilarity = .85 }, "#D1E6A0"),
            (auto with { AnchorSimilarity = .6, Reliable = .25 }, "#F0F3F8"),
            (auto with { AnchorSimilarity = .6, AssociationSimilarity = null }, "#F0F3F8"),
            (auto with { AnchorSimilarity = .6, Admission = null }, "#F0F3F8"),
            (auto with { AnchorSimilarity = .6, AssociationSimilarity = double.NaN }, "#F0F3F8"),
            (auto with { AnchorSimilarity = double.PositiveInfinity }, "#F0F3F8"),
            (auto with { AnchorSimilarity = .6, Reliable = double.NegativeInfinity }, "#F0F3F8"),
            (auto with { AnchorSimilarity = .8, AssociationSimilarity = .25 }, "#FFABAB"),
            (auto with { AutomaticStatus = AutomaticFaceStatus.Solid }, "#F0F3F8"),
            (auto with { AutomaticStatus = AutomaticFaceStatus.Solid, AnchorSimilarity = .8 }, "#A6E5B0"),
            (auto with { AutomaticStatus = AutomaticFaceStatus.NeedsReview }, "#FFABAB"),
            (auto with { PersonId = null }, "#F0F3F8")
        }) Assert(ValidationPresentation.PortraitBackground(sample) == expectedColour, "Portrait decision colour " + expectedColour);
        Assert(ValidationPresentation.Badge(auto).Contains("Échelle indisponible") &&
            ValidationPresentation.Badge(auto with { CandidateRejected = true, UnknownOwner = true }).Contains("Candidature rejetée"),
            "Missing proof and rejected candidates are identified in text.");
        Assert(ValidationPresentation.Badge(auto with { AutomaticStatus = AutomaticFaceStatus.Founder, IncompleteCreation = true })
            .Contains("comparaison incomplète"), "An incomplete founder is distinct from an unknown identity.");
        Assert(ValidationPresentation.Badge(auto with { IncompleteCreation = true, IsHumanConfirmed = true }).Contains("validée"),
            "Historical incomplete creation remains visible after explicit validation.");
        var badge = ValidationPresentation.Badge(historical);
        Assert(new[] { "Historique", "Ignoré", "Continuité", "Conflit", "Validation humaine" }.All(badge.Contains),
            "Manual decisions do not mask technical limitations.");
        foreach (var status in new[] { AutomaticFaceStatus.Fragile, AutomaticFaceStatus.NeedsReview })
            Assert(ValidationPresentation.Badge(historical with { IsHumanConfirmed = false, AutomaticStatus = status })
                .Contains(status == AutomaticFaceStatus.Fragile ? "fragile" : "réexaminer"), "Review flags remain visible.");
        var centred = new FaceRectangle(.375f, .375f, .25f, .25f);
        Assert(FaceValidationCrop.Create(centred, 160, 80, 1) == new FaceValidationCrop(60, 30, 40, 20),
            "Factor one encloses the face without adding context.");
        Assert(FaceValidationCrop.Create(centred, 160, 80, 1.8) == new FaceValidationCrop(44, 22, 72, 36),
            "The default factor multiplies both dimensions around the centre.");
        foreach (var (w, h) in new[] { (400, 200), (200, 400), (256, 256) })
        foreach (var face in new[] { new FaceRectangle(0, 0, .125f, .125f),
            new FaceRectangle(.875f, .875f, .125f, .125f), new FaceRectangle(0, .7f, .125f, .1f),
            new FaceRectangle(.7f, 0, .1f, .125f), new FaceRectangle(.499f, .499f, .002f, .002f),
            new FaceRectangle(.025f, .025f, .95f, .95f) })
        {
            var crop = FaceValidationCrop.Create(face, w, h, 2.5);
            var extent = FaceOverlayLayout.Project(face, w, h, w, h)!.Value;
            Assert(crop.X >= 0 && crop.Y >= 0 && crop.Width > 0 && crop.Height > 0 &&
                crop.X + crop.Width <= w && crop.Y + crop.Height <= h &&
                crop.X <= extent.X && crop.Y <= extent.Y &&
                crop.X + crop.Width >= extent.X + extent.Width && crop.Y + crop.Height >= extent.Y + extent.Height,
                "The crop stays in bounds and encloses the plotted face even at an edge.");
        }

        uint[][] expected =
        [
            [1, 2, 3, 4, 5, 6], [3, 2, 1, 6, 5, 4], [6, 5, 4, 3, 2, 1], [4, 5, 6, 1, 2, 3],
            [1, 4, 2, 5, 3, 6], [4, 1, 5, 2, 6, 3], [6, 3, 5, 2, 4, 1], [3, 6, 2, 5, 1, 4]
        ];
        for (int orientation = 1; orientation <= 8; orientation++)
        {
            var (pixels, w, h) = ThumbnailOrientation.Apply([1, 2, 3, 4, 5, 6], 3, 2, orientation);
            int i = Array.IndexOf(expected[orientation - 1], 2u);
            var face = new FaceRectangle((i % w + .1f) / w, (i / w + .1f) / h, .8f / w, .8f / h);
            var crop = FaceValidationCrop.Create(face, w, h, 1);
            var projected = FaceOverlayLayout.Project(face, w, h, w, h)!.Value;
            Assert(crop is { Width: 1, Height: 1 } && pixels[crop.Y * w + crop.X] == 2 &&
                (int)projected.X == crop.X && (int)projected.Y == crop.Y,
                $"Crop and overlay use the same oriented pixel for EXIF {orientation}.");
        }
        foreach (var input in new[] { (0, 10, 1d), (10, -1, 1d), (10, 10, double.NaN), (10, 10, double.PositiveInfinity), (10, 10, 3d) })
        {
            try
            {
                _ = FaceValidationCrop.Create(centred, input.Item1, input.Item2, input.Item3);
                Assert(false, "Invalid dimensions or factor must be refused.");
            }
            catch (ArgumentOutOfRangeException) { Assert(true, "Rejected invalid crop input."); }
        }
        Assert(!FaceValidationCrop.MatchesAspect(250, 250, 400, 200) &&
            FaceValidationCrop.MatchesAspect(385, 192, 400, 200), "External crops cannot qualify by a mismatched aspect.");
    }

    /// <summary>Checks shared source versions, eviction and independent consumers.</summary>
    private static async Task CheckValidationRasterCacheAsync()
    {
        const string unc = @"\\nas\Photos\Groupe.JPG";
        Assert(ValidationPresentation.Affects(null, unc) && ValidationPresentation.Affects(unc, unc) &&
            ValidationPresentation.Affects(unc.ToUpperInvariant(), unc) == OperatingSystem.IsWindows(),
            "Global invalidation and UNC matching follow platform semantics.");
        var blocked = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        using var delayed = new SharedPeopleImageCache<string, string>(32, (_, _) =>
            ++attempts == 1 ? blocked.Task : Task.FromResult<string?>("fresh"), _ => 1);
        var obsolete = delayed.ReadAsync(unc, default);
        delayed.InvalidateWhere(path => ValidationPresentation.Affects(unc, path));
        Assert(await obsolete is null && await delayed.ReadAsync(unc, default) == "fresh",
            "A technical notification detaches an in-flight reader immediately.");
        blocked.SetResult("obsolete");
        Assert(await delayed.ReadAsync(unc, default) == "fresh" && attempts == 2, "Late pixels cannot replace a new generation.");
        int reads = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cache = new SharedPeopleImageCache<(Guid Photo, int Version, int Edge), string>(32, async (key, token) =>
        {
            Interlocked.Increment(ref reads);
            started.TrySetResult();
            await finish.Task.WaitAsync(token);
            return $"{key.Version}/{key.Edge}";
        }, _ => 18);
        var photo = Guid.NewGuid();
        var key = (photo, 1, 768);
        using var recycled = new CancellationTokenSource();
        var first = cache.ReadAsync(key, recycled.Token);
        var other = cache.ReadAsync(key, default);
        await started.Task;
        recycled.Cancel();
        try { await first; Assert(false, "A retired tile must not receive pixels."); }
        catch (OperationCanceledException) { }
        finish.SetResult();
        Assert(await other == "1/768" && reads == 1, "Two occurrences share a source decode; cancelling one preserves the other.");
        Assert(await cache.ReadAsync((photo, 2, 768), default) == "2/768" && cache.EstimatedBytes == 18 && reads == 2,
            "A new content version cannot reuse the previous raster and stays inside the LRU budget.");
        cache.InvalidateWhere(k => k.Photo == photo);
        Assert(cache.EstimatedBytes == 0 &&
            await cache.ReadAsync((photo, 2, 1280), default) == "2/1280" && reads == 3,
            "Technical invalidation and a different decode bucket request new pixels.");
    }

    /// <summary>Round-trips display preferences alongside the existing analysis and recognition settings.</summary>
    private static async Task CheckValidationPreferencesAsync(string folder)
    {
        var gate = new GatedPreferences();
        var live = new SettingsViewModel(gate, new SettingsDialogStub(editor =>
        {
            editor.Model = "dialog-model";
            editor.Save.Execute(null);
            return true;
        }));
        await live.InitializeAsync();
        live.UpdatePeopleGallery(new(TileSize: 160));
        var writing = live.SavePeopleGalleryAsync();
        await gate.Started.Task;
        live.UpdatePeopleGallery(new(TileSize: 192, CropFactor: 1.4));
        var closingPeople = live.SavePeopleGalleryAsync();
        var toggleQueued = live.ToggleFaceRegionsAsync();
        var closingMain = live.SavePeopleGalleryAsync();
        live.UpdatePeopleGallery(new(FaceValidationMode.Faces, 224, 2.2));
        Assert(!closingPeople.IsCompleted && !closingMain.IsCompleted, "Both closing paths join the outstanding save.");
        gate.Release.SetResult();
        await Task.WhenAll(writing, closingPeople, toggleQueued, closingMain);
        Assert(gate.Value == live.Current && !gate.Value.ShowFaceRegions &&
            gate.Value.PeopleGallery == new PeopleGalleryPreferences(FaceValidationMode.Faces, 224, 2.2),
            "Rapid reopening and region changes persist the latest live snapshot.");
        live.UpdatePeopleGallery(new(TileSize: 200));
        await live.Edit.ExecuteAsync();
        await live.SavePeopleGalleryAsync();
        Assert(gate.Value == live.Current && gate.Value.Model == "dialog-model" && gate.Value.PeopleGallery.TileSize == 200,
            "The dialog preserves a dirty gallery.");
        foreach (bool independent in new[] { false, true })
        {
            gate.Fail = independent;
            await live.InitializeAsync();
            var originalError = live.Error;
            gate.Fail = true;
            live.UpdatePeopleGallery(new(TileSize: independent ? 168 : 176));
            await live.SavePeopleGalleryAsync();
            Assert(live.Error?.Contains("galerie") == true, "Failed writes are reported.");
            gate.Fail = false;
            await live.SavePeopleGalleryAsync();
            Assert(gate.Value == live.Current && live.Error == originalError, "Retry clears only the gallery error.");
        }
        var store = new PreferencesStore(Path.Combine(folder, "gallery-prefs.json"));
        var recognition = new RecognitionPreferences("local-sface.onnx");
        await store.SaveAsync(new CatalogPreferences(Model: "my-ollama") { Recognition = recognition });
        var settings = new SettingsViewModel(store, new SettingsDialogStub(_ => false));
        await settings.InitializeAsync();
        Assert(settings.Current.PeopleGallery is { Mode: FaceValidationMode.Expanded, CropFactor: 1.8 },
            "Gallery defaults are available before the first change.");
        settings.UpdatePeopleGallery(new(FaceValidationMode.Photographs, 192, 2.1, OccurrenceSort.Review));
        var toggle = settings.ToggleFaceRegionsAsync();
        await settings.SavePeopleGalleryAsync();
        await toggle;
        var saved = await store.LoadAsync();
        Assert(saved.PeopleGallery == settings.Current.PeopleGallery && saved.Recognition == recognition &&
            saved.Model == "my-ollama" && !saved.ShowFaceRegions, "Gallery and region preferences preserve model and Ollama settings.");
    }

    /// <summary>Blocks the first atomic write until all competing UI changes have been submitted.</summary>
    private sealed class GatedPreferences : IPreferencesStore
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CatalogPreferences Value { get; private set; } = new();
        internal bool Fail { get; set; }

        /// <inheritdoc />
        public Task<CatalogPreferences> LoadAsync() => Fail ? throw new IOException("read") : Task.FromResult(Value);

        /// <inheritdoc />
        public async Task SaveAsync(CatalogPreferences value)
        {
            Started.TrySetResult();
            await Release.Task;
            if (Fail) throw new IOException("write");
            Value = value;
        }
    }

    /// <summary>Measures a simulated viewport using the shared raster cache and real crop arithmetic.</summary>
    private static async Task RunValidationBenchmarkAsync()
    {
        foreach (int total in new[] { 20, 100, 500 })
        {
            int decodes = 0;
            using var cache = new SharedPeopleImageCache<int, byte[]>(32L << 20, (_, _) =>
            {
                Interlocked.Increment(ref decodes);
                return Task.FromResult<byte[]?>(new byte[768 * 512 * 4]);
            }, pixels => pixels.Length);
            var timer = Stopwatch.StartNew();
            int first = int.Min(24, total);
            int visits = 0;
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            for (int offset = 0; offset < total; offset += 24)
            {
                var page = Enumerable.Range(offset, int.Min(24, total - offset)).ToArray();
                await Task.WhenAll(page.Select(id => cache.ReadAsync(id / 2, default)));
                foreach (var id in page)
                    _ = FaceValidationCrop.Create(new(.25f, .25f, .125f, .125f), 768, 512, 1.8).Width;
                visits += page.Length;
                if (offset == 0)
                    Console.WriteLine($"{total} occurrences, {first} visibles en {timer.Elapsed.TotalMilliseconds:F2} ms (simulation)");
            }
            Console.WriteLine($"{visits} demandes, {decodes} rasters simulés, {cache.EstimatedBytes} octets retenus, {GC.GetTotalAllocatedBytes(true) - allocated} octets alloués");
        }
    }
}
