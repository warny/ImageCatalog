using System.ComponentModel;
using System.IO;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.Settings;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.StatusBar;

/// <summary>Presents gallery and analysis status from their respective owners.</summary>
public sealed class StatusBarViewModel : ViewModel, IDisposable
{
    private readonly AnalysisViewModel analysis;
    private readonly ImageGalleryViewModel gallery;
    private readonly SettingsViewModel settings;
    private readonly DirectorySession? directory;

    /// <summary>Subscribes to gallery, analysis, and preferences notifications.</summary>
    public StatusBarViewModel(AnalysisViewModel analysis, ImageGalleryViewModel gallery, SettingsViewModel settings, DirectorySession? directory = null)
    {
        this.analysis = analysis;
        this.gallery = gallery;
        this.settings = settings;
        this.directory = directory;
        if (directory is not null) directory.IssuesChanged += OnNavigationIssuesChanged;
        gallery.PropertyChanged += OnGalleryChanged;
        analysis.PropertyChanged += OnAnalysisChanged;
        settings.PropertyChanged += OnSettingsChanged;
    }

    public bool ShowThinking
    {
        get => settings.Current.ShowThinking;
        set => UiTasks.Start(() => settings.SetThinkingVisibilityAsync(value), null);
    }

    public GalleryZoom Zoom => gallery.Zoom;
    public string ImageCount => gallery.IsLoading ? $"{ImageCountLabel} · Ouverture…" : ImageCountLabel;
    public ImageCatalog.Ollama.Conversation History => analysis.History;
    public string RunColor => analysis.State switch
    {
        ExecutionState.Success => "#287A46", ExecutionState.Warning => "#B65E00",
        ExecutionState.Failed => "#BD3232", ExecutionState.Cancelled => "#72777E",
        ExecutionState.Idle => "#98A2AC", _ => "#3877B3"
    };
    public string RunLabel => (analysis.Simulation ? "Simulation · " : "") + (analysis.State switch
    {
        ExecutionState.Success => "Succès", ExecutionState.Warning => "Avec avertissements",
        ExecutionState.Failed => "Échec", ExecutionState.Cancelled => "Annulé",
        ExecutionState.Idle => "Inactif", ExecutionState.Finalizing => "Finalisation", _ => "En cours"
    });
    public int Percent => analysis.State == ExecutionState.Success ? 100 : analysis.Progress?.Percent ?? 0;
    public bool IsIndeterminate => analysis.IsRunning && (analysis.Progress?.IsIndeterminate ?? true);
    public string? StatePath => analysis.StatePath;
    public bool HasFailure => analysis.Failure != null;
    public FailureDetails? Failure => analysis.Failure;
    public string? Error => analysis.Error ?? settings.Error;
    public string? NavigationError => directory?.SelectionIssue?.Summary is { } selection
        ? directory.ExpansionIssue?.Summary is { } expansion ? selection + "\n" + expansion : selection
        : directory?.ExpansionIssue?.Summary;
    public string? RunDirectory => analysis.RunDirectory;
    public string? CurrentFile => analysis.Progress?.File;

    public string? Status
    {
        get
        {
            if (analysis.State == ExecutionState.Finalizing) return "Finalisation du traitement…";
            if (!analysis.IsRunning || analysis.Progress is not { } progress || !analysis.Cancel.CanExecute(null))
                return analysis.Message;
            if (progress is { IsResuming: true, Phase: AnalysisPhase.Write })
                return $"Reprise du traitement précédent — {progress.ReusedWrites} écritures sur {progress.ImageCount} vérifiées";
            string phase = PhaseLabel(progress.Phase);
            if (progress.IsResuming) phase = $"Reprise du traitement précédent — {phase}";
            string count = progress.WorkItems > 0 ? $" · {progress.Completed}/{progress.WorkItems}" :
                $" · {progress.ImageCount} images";
            return $"{phase}{count} · {Path.GetFileName(Path.TrimEndingDirectorySeparator(analysis.RunDirectory!)) switch
            {
                { Length: > 0 } name => name,
                _ => analysis.RunDirectory
            }}";
        }
    }

    private string ImageCountLabel => $"{gallery.ImageCount} {(gallery.ImageCount == 1 ? "image" : "images")}";

    /// <summary>Translates a structured pipeline stage into French.</summary>
    private static string PhaseLabel(AnalysisPhase phase) => phase switch
    {
        AnalysisPhase.Analyze => "Lecture et analyse",
        AnalysisPhase.Summarize => "Synthèse",
        AnalysisPhase.Revise => "Révision",
        AnalysisPhase.Verify => "Vérification des originaux",
        AnalysisPhase.DetectFaces => "Détection des visages",
        AnalysisPhase.VerifyFinal => "Vérification finale des originaux",
        AnalysisPhase.Write => "Écriture XMP",
        _ => "Analyse terminée"
    };

    /// <summary>Refreshes the displayed directory count and loading state.</summary>
    private void OnGalleryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ImageGalleryViewModel.ImageCount) or nameof(ImageGalleryViewModel.IsLoading))
            Notify(nameof(ImageCount));
    }

    /// <summary>Refreshes status, checkpoint path and progress for the active run.</summary>
    private void OnAnalysisChanged(object? sender, PropertyChangedEventArgs e) => Notify("");

    /// <summary>Refreshes preference errors.</summary>
    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        Notify(nameof(Error));
        Notify(nameof(ShowThinking));
    }

    /// <summary>Refreshes navigation feedback independently of analysis errors.</summary>
    private void OnNavigationIssuesChanged(object? sender, EventArgs e) => Notify(nameof(NavigationError));

    /// <summary>Unsubscribes from the contributing modules.</summary>
    public void Dispose()
    {
        gallery.PropertyChanged -= OnGalleryChanged;
        analysis.PropertyChanged -= OnAnalysisChanged;
        settings.PropertyChanged -= OnSettingsChanged;
        if (directory is not null) directory.IssuesChanged -= OnNavigationIssuesChanged;
    }
}
