using System.Text.Json;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.Settings;

/// <summary>Displays an editable settings draft and returns whether it was saved.</summary>
public interface ISettingsDialog
{
    /// <summary>Shows the modal editor for the supplied draft.</summary>
    bool Edit(SettingsEditor editor);
}

/// <summary>Owns the active preferences and opens a dialog with an editable copy.</summary>
public sealed class SettingsViewModel : ViewModel
{
    private readonly IPreferencesStore store;
    private readonly ISettingsDialog dialog;
    private readonly IErrorPresenter? errors;

    /// <summary>Creates a preferences editor backed by the local store.</summary>
    public SettingsViewModel(IPreferencesStore store, ISettingsDialog dialog, IErrorPresenter? errors = null)
    {
        this.store = store;
        this.dialog = dialog;
        this.errors = errors;
        Edit = new(EditSettings, errors: errors);
    }

    public CatalogPreferences Current { get; private set; } = new();
    public bool DetectFaces
    {
        get => Current.DetectFaces;
        set
        {
            if (Current.DetectFaces == value) return;
            SetCurrent(Current with { DetectFaces = value });
        }
    }

    /// <summary>Publishes the effective settings and face option from the same snapshot.</summary>
    private void SetCurrent(CatalogPreferences settings)
    {
        bool facesChanged = Current.DetectFaces != settings.DetectFaces;
        Current = settings;
        if (facesChanged) Notify(nameof(DetectFaces));
        Notify(nameof(Current));
    }

    /// <summary>Saves the presentation toggle independently of the face detection options.</summary>
    public async Task ToggleFaceRegionsAsync()
    {
        var updated = Current with { ShowFaceRegions = !Current.ShowFaceRegions };
        await store.SaveAsync(updated);
        SetCurrent(updated);
    }

    public string? Error { get; private set; }
    public Command Edit { get; }

    /// <summary>Loads the local preferences and exposes recoverable configuration errors.</summary>
    public async Task InitializeAsync()
    {
        try { SetCurrent(await store.LoadAsync()); }
        catch (Exception ex) when (DirectorySession.IsFileError(ex) || ex is JsonException)
        {
            Error = $"Préférences indisponibles. {ex.Message}";
            Notify(nameof(Error));
        }
    }

    /// <summary>Opens the preferences dialog and applies its result only after it has been saved.</summary>
    private void EditSettings()
    {
        var initial = Current;
        var editor = new SettingsEditor(initial, store, errors);
        if (!dialog.Edit(editor) || editor.SavedPreferences is not { } saved) return;
        SetCurrent(saved.DetectFaces == initial.DetectFaces ? saved with { DetectFaces = Current.DetectFaces } : saved);
        Error = null;
        Notify(nameof(Error));
    }
}

/// <summary>Holds a draft until validation and persistence succeed.</summary>
public sealed class SettingsEditor : ViewModel
{
    private readonly IPreferencesStore store;
    private bool saving;
    private readonly bool showFaceRegions;

    /// <summary>Copies the active settings into editable fields.</summary>
    public SettingsEditor(CatalogPreferences preferences, IPreferencesStore store, IErrorPresenter? errors = null)
    {
        this.store = store;
        showFaceRegions = preferences.ShowFaceRegions;
        Url = preferences.Url;
        Model = preferences.Model;
        Readers = preferences.Readers.ToString();
        AiWorkers = preferences.AiWorkers.ToString();
        QueueCapacity = preferences.QueueCapacity.ToString();
        ContextWindow = preferences.ContextWindow.ToString();
        ContextBatchChars = preferences.ContextBatchChars.ToString();
        TimeoutSeconds = preferences.TimeoutSeconds.ToString();
        Naming = preferences.Naming;
        StatePath = preferences.StatePath;
        DryRun = preferences.DryRun;
        DetectFaces = preferences.DetectFaces;
        SaveFaceCache = preferences.SaveFaceCache;
        ForceFaceDetection = preferences.ForceFaceDetection;
        Save = new(SaveAsync, () => !saving, errors);
    }

    public string Url { get; set; }
    public string Model { get; set; }
    public string Readers { get; set; }
    public string AiWorkers { get; set; }
    public string QueueCapacity { get; set; }
    public string ContextWindow { get; set; }
    public string ContextBatchChars { get; set; }
    public string TimeoutSeconds { get; set; }
    public string Naming { get; set; }
    public string StatePath { get; set; }
    private bool detectFaces, saveFaceCache, forceFaceDetection, dryRun;
    public bool DetectFaces { get => detectFaces; set => SetFlag(ref detectFaces, value); }
    public bool SaveFaceCache { get => saveFaceCache; set => SetFlag(ref saveFaceCache, value); }
    public bool ForceFaceDetection { get => forceFaceDetection; set => SetFlag(ref forceFaceDetection, value); }
    public bool DryRun { get => dryRun; set => SetFlag(ref dryRun, value); }

    /// <summary>Reports a changed checkbox in the settings draft.</summary>
    private void SetFlag(ref bool field, bool value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (field == value) return;
        field = value;
        Notify(name);
    }

    public bool CanEdit => !saving;
    public string? Error { get; private set; }
    public Command Save { get; }
    public event EventHandler? Saved;
    public CatalogPreferences? SavedPreferences { get; private set; }

    /// <summary>Converts text fields to a validated immutable settings snapshot.</summary>
    public CatalogPreferences CreatePreferences() => new(Url.Trim(), Model.Trim(),
        Parse(Readers, "Lecteurs parallèles"), Parse(AiWorkers, "Traitements IA parallèles"),
        Parse(QueueCapacity, "Capacité de la file"), Parse(ContextWindow, "Fenêtre de contexte"),
        Parse(ContextBatchChars, "Taille des lots"), Parse(TimeoutSeconds, "Délai HTTP"),
        Naming, StatePath.Trim(), DryRun, DetectFaces, SaveFaceCache, ForceFaceDetection, ShowFaceRegions: showFaceRegions);

    /// <summary>Converts an integer field or identifies the invalid field.</summary>
    private static int Parse(string value, string label) =>
        int.TryParse(value, out var number) ? number : throw new ArgumentException($"{label} doit être un nombre entier.");

    /// <summary>Saves the draft and keeps the editor open for validation or access errors.</summary>
    private async Task SaveAsync()
    {
        saving = true;
        Notify(nameof(CanEdit));
        Save.Refresh();
        try
        {
            var preferences = CreatePreferences();
            await store.SaveAsync(preferences);
            SavedPreferences = preferences;
            Saved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (DirectorySession.IsFileError(ex))
        {
            Error = ex.Message;
            Notify(nameof(Error));
        }
        finally
        {
            saving = false;
            Notify(nameof(CanEdit));
            Save.Refresh();
        }
    }
}
