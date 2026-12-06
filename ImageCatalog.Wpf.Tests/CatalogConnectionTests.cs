using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Features.Settings;

namespace ImageCatalog.Wpf.Tests;

internal static partial class Program
{
    /// <summary>Exercises the connection states, option bindings and analysis snapshots without WPF dialogs.</summary>
    private static async Task CheckCatalogConnectionAsync(string folder)
    {
        string first = CatalogStore.Create(Path.Combine(folder, "first-catalog")).Path;
        string missing = Path.Combine(folder, "missing.imc");
        string invalid = Path.Combine(folder, "invalid.imc");
        File.WriteAllText(invalid, "foreign file");
        var initial = new CatalogPreferences(DryRun: true, SaveFaceCache: true, ForceFaceDetection: true);
        var settings = new SettingsViewModel(new ImmediatePreferencesStore(initial), new SettingsDialogStub(_ => false));
        await settings.InitializeAsync();

        var location = new MemoryCatalogLocation();
        var connection = new CatalogConnectionViewModel(location, settings);
        var states = new List<CatalogConnectionState>();
        connection.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(connection.State)) states.Add(connection.State);
        };
        bool FacesEnabled() => settings.DetectFaces && connection.UseInAnalysis && connection.IndexFaces;

        await connection.InitializeAsync();
        Assert(states.SequenceEqual([CatalogConnectionState.Validating, CatalogConnectionState.Unconfigured]) &&
            !connection.IsConnected && connection.CapturePreferences().ActiveCatalogPath is null,
            "An absent configuration enters validation then remains disconnected");
        location.Path = missing;
        await connection.InitializeAsync();
        Assert(connection.State == CatalogConnectionState.Unavailable && connection.Status.Contains("indisponible") &&
            !connection.UseInAnalysis && !File.Exists(missing) && location.Path == missing,
            "An inaccessible startup catalog is reported without silently replacing it");
        settings.DetectFaces = true;
        Assert(connection.CapturePreferences() is { DetectFaces: true, ActiveCatalogPath: null },
            "Face detection remains independent of catalog availability");
        settings.DetectFaces = false;

        location.Path = first;
        var optionChanges = new List<string?>();
        connection.PropertyChanged += (_, args) => optionChanges.Add(args.PropertyName);
        settings.PropertyChanged += (_, args) => optionChanges.Add(args.PropertyName);
        await connection.InitializeAsync();
        Assert(connection.State == CatalogConnectionState.Connected && FacesEnabled() && location.Writes == 0 &&
            optionChanges.Contains(nameof(settings.DetectFaces)) && optionChanges.Contains(nameof(connection.UseInAnalysis)) &&
            optionChanges.Contains(nameof(connection.IndexFaces)), "Validated startup enables and notifies all three options");
        Assert(connection.CapturePreferences() is { DryRun: true, SaveFaceCache: true, ForceFaceDetection: true },
            "Connecting does not change dry-run, force or face-cache settings");

        var snapshot = connection.CapturePreferences();
        settings.DetectFaces = connection.UseInAnalysis = connection.IndexFaces = false;
        using var directory = new DirectorySession(new BrowserStub((path, _) =>
            Task.FromResult(new DirectorySelection(path, []))));
        await directory.SelectAsync("another folder");
        Assert(connection.CapturePreferences() is { DetectFaces: false, ActiveCatalogPath: null } && !connection.IndexFaces &&
            snapshot.DetectFaces && snapshot.ActiveCatalogPath == first,
            "Manual changes and navigation leave the previous run snapshot intact");
        await connection.SelectAsync(null, create: true);
        Assert(connection.ActivePath == first && !FacesEnabled() && location.Writes == 0,
            "Cancelling selection leaves the connection and choices intact");
        await connection.SelectAsync(invalid, create: false);
        Assert(connection.ActivePath == first && connection.State == CatalogConnectionState.Connected &&
            connection.Status.Contains("refusé") && location.Path == first && location.Writes == 0 &&
            !settings.DetectFaces && !connection.IndexFaces && !connection.UseInAnalysis,
            "Failing to switch leaves the prior active connection and manual choices intact");

        var second = Path.Combine(folder, "second-catalog");
        await connection.SelectAsync(second, create: true);
        Assert(connection.ActivePath == second + ".imc" && FacesEnabled() && location.Writes == 1,
            "Creating a catalog connects it and enables the options");
        settings.DetectFaces = connection.UseInAnalysis = connection.IndexFaces = false;
        await connection.SelectAsync(first, create: false);
        Assert(connection.ActivePath == first && FacesEnabled() && location.Writes == 2,
            "Opening another valid catalog enables the options again");
        connection.ReportUnavailable(new CatalogConnectionException(connection.ActivePath!, new IOException("inaccessible")));
        Assert(!connection.IsConnected && connection.State == CatalogConnectionState.Unavailable && settings.DetectFaces &&
            !connection.UseInAnalysis && location.Path == first,
            "A failed worker recheck disconnects the catalog while preserving independent detection");
    }

    /// <summary>Records registry-equivalent reads and writes for connection tests.</summary>
    private sealed class MemoryCatalogLocation : ICatalogLocation
    {
        public string? Path { get; set; }
        public int Writes { get; private set; }

        /// <inheritdoc />
        public string? GetPath() => Path;

        /// <inheritdoc />
        public void SetPath(string path)
        {
            Path = path;
            Writes++;
        }
    }
}
