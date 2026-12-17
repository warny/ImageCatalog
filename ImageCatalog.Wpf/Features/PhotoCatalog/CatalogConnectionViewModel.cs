using System.IO;
using System.Security;
using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Infrastructure;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Wpf.Features.PhotoCatalog;

/// <summary>Describes the status of the configured catalog or a candidate being validated.</summary>
public enum CatalogConnectionState { Unconfigured, Validating, Connected, Unavailable }

/// <summary>Identifies a failed connection check for the catalog captured by an operation.</summary>
internal sealed class CatalogConnectionException(string path, Exception cause, CatalogStore? expectedStore = null) :
    IOException($"Catalogue indisponible : {path}. {cause.Message}", cause)
{
    public string CatalogPath { get; } = path;
    public CatalogStore? ExpectedStore { get; } = expectedStore;
}

/// <summary>Owns the active catalog and options shared by the toolbar and new analysis requests.</summary>
public sealed class CatalogConnectionViewModel(ICatalogLocation location, SettingsViewModel settings) : ViewModel
{
    private readonly CatalogSelection selection = new(location);
    private string? configuredPath;
    private bool useInAnalysis;
    private bool indexFaces;
    private long generation;
    internal FaceCatalogContext? FaceCatalog { get; private set; }

    public SettingsViewModel Settings { get; } = settings;
    public CatalogConnectionState State { get; private set; }
    public bool IsValidating => State == CatalogConnectionState.Validating;
    public bool IsConnected => ActivePath is not null;
    public string? ActivePath { get; private set; }
    public string Caption => ActivePath is null ? "Catalogue" : "Catalogue · " + Path.GetFileName(ActivePath);
    public string Hint => ActivePath ?? configuredPath ?? "Choisir ou créer un catalogue";
    public string Status { get; private set; } = "Aucun catalogue configuré";
    public bool UseInAnalysis
    {
        get => useInAnalysis;
        set
        {
            bool enabled = value && IsConnected;
            if (useInAnalysis == enabled) return;
            useInAnalysis = enabled;
            Notify();
        }
    }
    public bool IndexFaces
    {
        get => indexFaces;
        set
        {
            if (indexFaces == value) return;
            indexFaces = value;
            Notify();
        }
    }

    /// <summary>Checks the persisted path without changing it or creating any database.</summary>
    public Task InitializeAsync() => ValidateAsync(null, create: false, startup: true);

    /// <summary>Validates an explicit selection, preserving the active catalog on cancellation or failure.</summary>
    public Task SelectAsync(string? path, bool create) =>
        path is null ? Task.CompletedTask : ValidateAsync(path, create, startup: false);

    /// <summary>Captures the current choices together for a new analysis.</summary>
    public CatalogPreferences CapturePreferences(string? root = null) => Settings.Current with
    {
        ActiveCatalogPath = UseInAnalysis ? ActivePath : null,
        ActiveCatalog = UseInAnalysis ? FaceCatalog?.Store : null,
        ActiveStorageRoot = root
    };

    /// <summary>Records a failed recheck of the active database without disabling standalone face detection.</summary>
    internal void ReportUnavailable(CatalogConnectionException error)
    {
        if (!string.Equals(ActivePath, error.CatalogPath, StringComparison.Ordinal) ||
            (error.ExpectedStore is not null && FaceCatalog?.Store != error.ExpectedStore)) return;
        ActivePath = null;
        FaceCatalog = null;
        Notify(nameof(FaceCatalog));
        UseInAnalysis = false;
        if (!IsValidating) SetState(CatalogConnectionState.Unavailable, error.Message);
    }

    /// <summary>Revalidates the database captured by a worker before using it.</summary>
    internal static CatalogStore OpenForOperation(string path, bool migrate = true)
    {
        try { return CatalogStore.Open(path, migrate: migrate); }
        catch (Exception ex) when (IsConnectionError(ex)) { throw new CatalogConnectionException(path, ex); }
    }

    /// <summary>Performs registry and SQLite access off the dispatcher and publishes its result.</summary>
    private async Task ValidateAsync(string? candidate, bool create, bool startup)
    {
        if (IsValidating) return;
        var previous = State;
        SetState(CatalogConnectionState.Validating, "Validation du catalogue…");
        try
        {
            var result = await Task.Run(() =>
            {
                if (!startup) return selection.Select(candidate, create);
                candidate = selection.GetConfiguredPath();
                return string.IsNullOrWhiteSpace(candidate) ? null : CatalogStore.Open(candidate);
            });
            if (result is null)
            {
                SetState(CatalogConnectionState.Unconfigured, "Aucun catalogue configuré");
                return;
            }

            ActivePath = configuredPath = result.Path;
            FaceCatalog = new(result, ++generation);
            Notify(nameof(FaceCatalog));
            Settings.DetectFaces = true;
            IndexFaces = true;
            UseInAnalysis = true;
            SetState(CatalogConnectionState.Connected, $"Catalogue connecté · SQLite v{CatalogStore.SchemaVersion}");
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            if (!IsConnected) configuredPath = startup ? candidate : configuredPath;
            var state = IsConnected ? CatalogConnectionState.Connected :
                startup || configuredPath is not null ? CatalogConnectionState.Unavailable : previous;
            ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, "Connexion SQLite", candidate);
            SetState(state, $"Catalogue {(IsConnected ? "sélectionné refusé" : "indisponible")} : {ex.Message}");
        }
    }

    /// <summary>Identifies expected path, permission and database failures while connecting.</summary>
    internal static bool IsConnectionError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException or ArgumentException or SqliteException;

    /// <summary>Publishes the connection state, path and diagnostic to the toolbar.</summary>
    private void SetState(CatalogConnectionState state, string status)
    {
        State = state;
        Status = status;
        Notify(nameof(State));
        Notify(nameof(Status));
        Notify(nameof(IsValidating));
        Notify(nameof(IsConnected));
        Notify(nameof(ActivePath));
        Notify(nameof(Caption));
        Notify(nameof(Hint));
    }
}
