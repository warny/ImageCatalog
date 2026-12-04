namespace ImageCatalog.Core;

/// <summary>Identifies the processing stage without relying on log text.</summary>
public enum AnalysisPhase
{
    Analyze,
    Summarize,
    Revise,
    Verify,
    Write,
    Complete,
    VerifyFinal,
    DetectFaces,
    WriteFaceCache
}

/// <summary>Reports completed work, counting cached operations after their reuse has been verified.</summary>
public sealed record AnalysisProgress(AnalysisPhase Phase, int ImageCount, int Completed, int WorkItems,
    string? File, int Percent, bool IsIndeterminate = false, bool FileChanged = false,
    int ReusedWrites = 0, bool IsResuming = false, RunCompletion? Outcome = null, int Faces = 0, int FaceErrors = 0, string? FirstFaceError = null,
    int FaceSaveErrors = 0, string? FirstFaceSaveError = null);
