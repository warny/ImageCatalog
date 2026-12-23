using System.Globalization;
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
    private bool writing;

    /// <summary>Creates a preferences editor backed by the local store.</summary>
    public SettingsViewModel(IPreferencesStore store, ISettingsDialog dialog, IErrorPresenter? errors = null)
    {
        this.store = store;
        this.dialog = dialog;
        this.errors = errors;
        Edit = new(EditSettings, () => !writing && presentationWrite is null, errors);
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
    public Task ToggleFaceRegionsAsync() => SavePresentationAsync(null);

    /// <summary>Persists visibility without changing the configuration of a running campaign.</summary>
    public Task SetThinkingVisibilityAsync(bool visible) => SavePresentationAsync(visible);

    /// <summary>Serializes presentation writes with other preference changes.</summary>
    private async Task SavePresentationAsync(bool? thinking)
    {
        if (writing && galleryWrite is null && presentationWrite is null) return;
        var previous = presentationWrite ?? galleryWrite;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        presentationWrite = finished.Task;
        if (previous is not null) await previous;
        writing = true;
        Edit.Refresh();
        var updated = thinking is bool visible ? Current with { ShowThinking = visible }
            : Current with { ShowFaceRegions = !Current.ShowFaceRegions };
        try
        {
            await store.SaveAsync(updated);
            SetCurrent(Current with { ShowFaceRegions = updated.ShowFaceRegions, ShowThinking = updated.ShowThinking });
        }
        finally
        {
            writing = false;
            if (presentationWrite == finished.Task) presentationWrite = null;
            finished.SetResult();
            Edit.Refresh();
            if (galleryDirty) UiTasks.Start(SavePeopleGalleryAsync, errors);
        }
    }

    private string? galleryError;
    private bool galleryDirty;
    private Task? galleryWrite;
    private Task? presentationWrite;

    /// <summary>Updates the live gallery settings, including when a preferences write is in flight.</summary>
    internal void UpdatePeopleGallery(PeopleGalleryPreferences value)
    {
        if (Current.PeopleGallery == value) return;
        galleryDirty = true;
        SetCurrent(Current with { PeopleGallery = value });
    }

    /// <summary>Saves the latest gallery snapshot after slider changes settle or the window closes.</summary>
    internal async Task SavePeopleGalleryAsync()
    {
        while (presentationWrite is { } presentation) await presentation;
        if (galleryWrite is { } pending)
        {
            await pending;
            return;
        }
        if (!galleryDirty || writing) return;
        writing = true;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        galleryWrite = finished.Task;
        Edit.Refresh();
        try
        {
            while (galleryDirty)
            {
                galleryDirty = false;
                await store.SaveAsync(Current);
            }
            if (galleryError is not null)
            {
                galleryError = null;
                Notify(nameof(Error));
            }
        }
        catch (Exception ex) when (DirectorySession.IsFileError(ex))
        {
            galleryDirty = true;
            ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, "Enregistrement de la galerie");
            galleryError = $"Préférences de galerie non enregistrées. {ex.Message}";
            Notify(nameof(Error));
        }
        finally
        {
            writing = false;
            galleryWrite = null;
            finished.SetResult();
            Edit.Refresh();
        }
    }

    private string? settingsError;
    public string? Error => galleryError ?? settingsError;
    public Command Edit { get; }

    /// <summary>Loads the local preferences and exposes recoverable configuration errors.</summary>
    public async Task InitializeAsync()
    {
        try { SetCurrent(await store.LoadAsync()); }
        catch (Exception ex) when (DirectorySession.IsFileError(ex) || ex is JsonException)
        {
            ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, "Lecture des préférences");
            settingsError = $"Préférences indisponibles. {ex.Message}";
            Notify(nameof(Error));
        }
    }

    /// <summary>Opens the preferences dialog and applies its result only after it has been saved.</summary>
    private void EditSettings()
    {
        writing = true;
        Edit.Refresh();
        try
        {
            var initial = Current;
            var editor = new SettingsEditor(initial, store, errors);
            if (!dialog.Edit(editor) || editor.SavedPreferences is not { } saved) return;
            SetCurrent(saved with
            {
                DetectFaces = saved.DetectFaces == initial.DetectFaces ? Current.DetectFaces : saved.DetectFaces,
                PeopleGallery = Current.PeopleGallery
            });
            settingsError = null;
            Notify(nameof(Error));
        }
        finally
        {
            writing = false;
            Edit.Refresh();
            if (galleryDirty) UiTasks.Start(SavePeopleGalleryAsync, errors);
        }
    }
}

/// <summary>Holds a draft until validation and persistence succeed.</summary>
public sealed class SettingsEditor : ViewModel
{
    private readonly IPreferencesStore store;
    private bool saving;
    private readonly CatalogPreferences initial;
    private static readonly CultureInfo NumericCulture = CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Copies the active settings into editable fields.</summary>
    public SettingsEditor(CatalogPreferences preferences, IPreferencesStore store, IErrorPresenter? errors = null)
    {
        this.store = store;
        initial = preferences;
        SFaceModelPath = preferences.Recognition.ModelPath ?? "";
        AdmissionThreshold = preferences.Recognition.AdmissionThreshold.ToString(NumericCulture);
        ReliableReferenceThreshold = preferences.Recognition.ReliableReferenceThreshold.ToString(NumericCulture);
        MinimumCandidateMargin = preferences.Recognition.MinimumCandidateMargin.ToString(NumericCulture);
        AllowNewPeopleWithoutReferences = preferences.Recognition.AllowNewPeopleWithoutReferences;
        url = preferences.Url;
        Model = preferences.Model;
        Think = preferences.Think;
        AutoConsolidate = preferences.AutoConsolidate;
        ConsolidationModel = preferences.ConsolidationModel ?? "";
        ConsolidationThink = preferences.ConsolidationThink ?? "";
        ShowThinking = preferences.ShowThinking;
        AnalysisPrompt = preferences.Prompts.Analysis;
        SynthesisPrompt = preferences.Prompts.Synthesis;
        RevisionPrompt = preferences.Prompts.Revision;
        Readers = preferences.Readers.ToString();
        AiWorkers = preferences.AiWorkers.ToString();
        QueueCapacity = preferences.QueueCapacity.ToString();
        GenerationLimit = preferences.GenerationLimit.ToString();
        ContextWindow = preferences.ContextWindow.ToString();
        ContextBatchChars = preferences.ContextBatchChars.ToString();
        TimeoutSeconds = preferences.TimeoutSeconds.ToString();
        Naming = preferences.Naming;
        StatePath = preferences.StatePath;
        DryRun = preferences.DryRun;
        DetectFaces = preferences.DetectFaces;
        nameChoice = preferences.SendReferenceNames == true ? preferences.EffectiveNames : preferences.SendReferenceNames;
        var enrichment = preferences.Enrichment;
        TitleMode = (int)enrichment.Title;
        DescriptionMode = (int)enrichment.Description;
        KeywordsMode = enrichment.Keywords == ImageCatalog.Formats.EditorialMode.Merge ? 2 : (int)enrichment.Keywords;
        TechnicalMode = (int)enrichment.Technical;
        FolderDepth = enrichment.FolderDepth;
        UseTitle = enrichment.UseTitle;
        UseDescription = enrichment.UseDescription;
        UseKeywords = enrichment.UseKeywords;
        FileName = enrichment.FileName;
        Exif = enrichment.Exif;
        Iptc = enrichment.Iptc;
        Embedded = enrichment.Embedded;
        Location = enrichment.Location;
        Collective = enrichment.Collective;
        AdoptEdits = enrichment.AdoptEdits;
        SaveFaceCache = preferences.SaveFaceCache;
        ForceFaceDetection = preferences.ForceFaceDetection;
        Save = new(SaveAsync, () => !saving, errors);
    }

    public string SFaceModelPath { get; set; }
    public string AdmissionThreshold { get; set; }
    public string ReliableReferenceThreshold { get; set; }
    public string MinimumCandidateMargin { get; set; }
    public bool AllowNewPeopleWithoutReferences { get; set; }

    /// <summary>Updates the draft after a native model selection.</summary>
    public void SelectSFaceModel(string path)
    {
        SFaceModelPath = path;
        Notify(nameof(SFaceModelPath));
    }

    private string url;
    private bool? nameChoice;
    public string Url
    {
        get => url;
        set
        {
            if (url == value) return;
            url = value;
            if (nameChoice == true) nameChoice = null;
            Notify(nameof(SendReferenceNames));
            Notify(nameof(Disclosure));
        }
    }
    public string AnalysisPrompt { get; set; }
    public string SynthesisPrompt { get; set; }
    public string RevisionPrompt { get; set; }

    /// <summary>Restores the original instructions for every phase in the current draft.</summary>
    public void ResetAllPrompts()
    {
        ResetPrompt(nameof(AnalysisPrompt));
        ResetPrompt(nameof(SynthesisPrompt));
        ResetPrompt(nameof(RevisionPrompt));
    }

    /// <summary>Restores only the requested draft, leaving persisted preferences untouched.</summary>
    public void ResetPrompt(string property)
    {
        var defaults = new ImageCatalog.Ollama.OllamaPrompts();
        switch (property)
        {
            case nameof(AnalysisPrompt): AnalysisPrompt = defaults.Analysis; break;
            case nameof(SynthesisPrompt): SynthesisPrompt = defaults.Synthesis; break;
            case nameof(RevisionPrompt): RevisionPrompt = defaults.Revision; break;
            default: throw new ArgumentException(nameof(property));
        }
        Notify(property);
    }

    public string Think { get; set; }
    public bool AutoConsolidate { get; set; }
    public string ConsolidationModel { get; set; }
    public string ConsolidationThink { get; set; }
    public bool ShowThinking { get; set; }
    public string Model { get; set; }
    public string Readers { get; set; }
    public string AiWorkers { get; set; }
    public string QueueCapacity { get; set; }
    public string GenerationLimit { get; set; }
    public string ContextWindow { get; set; }
    public string ContextBatchChars { get; set; }
    public string TimeoutSeconds { get; set; }
    public string Naming { get; set; }
    public string StatePath { get; set; }
    private bool detectFaces, saveFaceCache, forceFaceDetection, dryRun;
    public bool DetectFaces { get => detectFaces; set => SetFlag(ref detectFaces, value); }
    public int TitleMode { get; set; }
    public int DescriptionMode { get; set; }
    public int KeywordsMode { get; set; }
    public int TechnicalMode { get; set; }
    public int FolderDepth { get; set; }
    public bool SendReferenceNames
    {
        get => nameChoice ?? ImageCatalog.Core.AnalysisDefaults.LocalNames(Url);
        set { nameChoice = value; Notify(nameof(Disclosure)); }
    }
    public string Disclosure => (SendReferenceNames ? "Noms transmis" : "Alias seuls") +
        (nameChoice == null ? " · automatique selon l’adresse" : " · choix enregistré");
    public bool UseTitle { get; set; }
    public bool UseDescription { get; set; }
    public bool UseKeywords { get; set; }
    public bool FileName { get; set; }
    public bool Exif { get; set; }
    public bool Iptc { get; set; }
    public bool Embedded { get; set; }
    public bool Location { get; set; }
    public bool Collective { get; set; }
    public bool AdoptEdits { get; set; }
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
    public CatalogPreferences CreatePreferences() => initial with
    {
        AutoConsolidate = AutoConsolidate, ConsolidationModel = ConsolidationModel.Trim(),
        ConsolidationThink = ConsolidationThink, Think = Think, ShowThinking = ShowThinking,
        Prompts = new() { Analysis = AnalysisPrompt, Synthesis = SynthesisPrompt, Revision = RevisionPrompt },
        Url = Url.Trim(), Model = Model.Trim(), Readers = Parse(Readers, "Lecteurs parallèles"),
        AiWorkers = Parse(AiWorkers, "Traitements IA parallèles"), QueueCapacity = Parse(QueueCapacity, "Capacité de la file"),
        GenerationLimit = Parse(GenerationLimit, "Limite de réponse"),
        ContextWindow = Parse(ContextWindow, "Fenêtre de contexte"), ContextBatchChars = Parse(ContextBatchChars, "Taille des lots"),
        TimeoutSeconds = Parse(TimeoutSeconds, "Délai HTTP"), Naming = Naming, StatePath = StatePath.Trim(), DryRun = DryRun,
        DetectFaces = DetectFaces, SaveFaceCache = SaveFaceCache, ForceFaceDetection = ForceFaceDetection,
        SendReferenceNames = nameChoice, AuthorizedNamesUrl = nameChoice == true ? Url.Trim() : null,
        Enrichment = new((ImageCatalog.Formats.EditorialMode)TitleMode, (ImageCatalog.Formats.EditorialMode)DescriptionMode,
            KeywordsMode == 2 ? ImageCatalog.Formats.EditorialMode.Merge : (ImageCatalog.Formats.EditorialMode)KeywordsMode,
            (ImageCatalog.Formats.Metadata.RestoreMode)TechnicalMode, UseTitle, UseDescription, UseKeywords, FileName,
            FolderDepth, Exif, Iptc, Embedded, Location, Collective, AdoptEdits),
        Recognition = new(string.IsNullOrWhiteSpace(SFaceModelPath) ? null : SFaceModelPath.Trim(),
            ParseThreshold(AdmissionThreshold, "Admission"), ParseThreshold(ReliableReferenceThreshold, "Référence fiable"),
            ParseThreshold(MinimumCandidateMargin, "Marge minimale"), AllowNewPeopleWithoutReferences)
    };

    /// <summary>Reads French decimals and permits invariant decimal input from copied policies.</summary>
    private static double ParseThreshold(string text, string label) =>
        (double.TryParse(text, NumberStyles.Float, NumericCulture, out var value) ||
         double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) && double.IsFinite(value)
            ? value : throw new ArgumentException($"{label} doit être un nombre fini.");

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
            preferences.Validate();
            await store.SaveAsync(preferences);
            SavedPreferences = preferences;
            Saved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is ArgumentException || DirectorySession.IsFileError(ex))
        {
            ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, "Paramètres");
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
