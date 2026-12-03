using System.Text.Json;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.Settings;

/// <summary>Owns the active preferences and opens a dialog with an editable copy.</summary>
public sealed class SettingsViewModel : ViewModel
{
    private readonly IPreferencesStore store;

    /// <summary>Creates a preferences editor backed by the local store.</summary>
    public SettingsViewModel(IPreferencesStore store)
    {
        this.store = store;
        Edit = new(EditSettings);
    }

    public CatalogPreferences Current { get; private set; } = new();
    public string? Error { get; private set; }
    public Command Edit { get; }

    /// <summary>Loads the local preferences and exposes recoverable configuration errors.</summary>
    public async Task InitializeAsync()
    {
        try { Current = await store.LoadAsync(); }
        catch (Exception ex) when (DirectorySession.IsFileError(ex) || ex is JsonException)
        {
            Error = $"Préférences indisponibles. {ex.Message}";
            Notify(nameof(Error));
        }
    }

    /// <summary>Opens the preferences dialog and applies its result only after it has been saved.</summary>
    private void EditSettings()
    {
        var editor = new SettingsEditor(Current, store);
        var dialog = new SettingsWindow(editor) { Owner = System.Windows.Application.Current.MainWindow };
        if (dialog.ShowDialog() != true) return;
        Current = editor.CreatePreferences();
        Error = null;
        Notify(nameof(Error));
    }
}

/// <summary>Holds a draft until validation and persistence succeed.</summary>
public sealed class SettingsEditor : ViewModel
{
    private readonly IPreferencesStore store;
    private bool saving;

    /// <summary>Copies the active settings into editable fields.</summary>
    public SettingsEditor(CatalogPreferences preferences, IPreferencesStore store)
    {
        this.store = store;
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
        Save = new(SaveAsync, () => !saving);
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
    public bool DryRun { get; set; }
    public bool CanEdit => !saving;
    public string? Error { get; private set; }
    public Command Save { get; }
    public event EventHandler? Saved;

    /// <summary>Converts text fields to a validated immutable settings snapshot.</summary>
    public CatalogPreferences CreatePreferences() => new(Url.Trim(), Model.Trim(),
        Parse(Readers, "Lecteurs parallèles"), Parse(AiWorkers, "Traitements IA parallèles"),
        Parse(QueueCapacity, "Capacité de la file"), Parse(ContextWindow, "Fenêtre de contexte"),
        Parse(ContextBatchChars, "Taille des lots"), Parse(TimeoutSeconds, "Délai HTTP"),
        Naming, StatePath.Trim(), DryRun);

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
            await store.SaveAsync(CreatePreferences());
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
