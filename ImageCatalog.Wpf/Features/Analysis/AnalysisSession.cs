using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.Settings;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Shares the inputs, reporting channels and persistence services of one captured run.</summary>
internal sealed class AnalysisSession(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> diagnostic,
    Action<IReadOnlyList<FaceDetectionOutcome>> publishFaces, CancellationToken token)
{
    /// <summary>Gets the captured request.</summary>
    public AnalysisRequest Request => request;

    /// <summary>Gets the captured preferences.</summary>
    public CatalogPreferences Preferences => request.Preferences;

    /// <summary>Gets the structured progress channel.</summary>
    public IProgress<AnalysisProgress> Progress => progress;

    /// <summary>Gets the text diagnostic channel.</summary>
    public Action<string> Diagnostic => diagnostic;

    /// <summary>Gets the validated detection channel.</summary>
    public Action<IReadOnlyList<FaceDetectionOutcome>> PublishFaces => publishFaces;

    /// <summary>Gets the run cancellation.</summary>
    public CancellationToken Token => token;

    /// <summary>Gets the companion reader and writer.</summary>
    public XmpFaceCache Cache { get; } = new(request.Preferences.Naming == "append");

    /// <summary>Gets or sets the indexer of the connected catalog.</summary>
    public CatalogIndexer? Indexing { get; set; }

    /// <summary>Indicates whether this run may detect faces.</summary>
    public bool DetectsFaces => request.FacesOnly || !request.ResolveOnly && !request.ConsolidateOnly && Preferences.DetectFaces;

    /// <summary>Indicates whether a validated detection has a destination.</summary>
    public bool SavesDetections => Indexing is not null || Preferences.SaveFaceCache;

    /// <summary>Persists a detection in the connected catalog.</summary>
    public async Task IndexDetectionAsync(PhotoFaceDetection photo, CancellationToken cancellation)
    {
        if (Indexing is not null) await Indexing.PersistAnalysisDetectionAsync(photo, cancellation);
    }

    /// <summary>Writes the requested companion and notifies metadata consumers only when new bytes were published.</summary>
    public async Task SaveCompanionAsync(PhotoFaceDetection photo, CancellationToken cancellation)
    {
        if (!Preferences.SaveFaceCache || !(await Cache.SaveAsync(photo, cancellation)).Changed) return;
        progress.Report(new(AnalysisPhase.WriteFaceCache, request.Files.Count, 0, request.Files.Count, photo.Path, 0, FileChanged: true));
        if (Indexing is not null) await Indexing.SynchronizeAsync(photo.Path, cancellation);
    }
}
