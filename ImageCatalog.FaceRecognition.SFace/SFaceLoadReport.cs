namespace ImageCatalog.FaceRecognition.SFace;

/// <summary>Collects managed observations for one offline initialization on a fresh provider.</summary>
internal sealed class SFaceLoadReport
{
    private readonly Dictionary<string, double> durations = [];

    internal ProviderStatus? Verification { get; set; }
    internal bool SessionOpened { get; set; }
    internal ModelMetadata? Metadata { get; set; }
    internal IReadOnlyList<string>? SignatureErrors { get; set; }
    internal string? FailedPhase { get; set; }
    internal string? RejectedSessionCloseError { get; set; }

    /// <summary>Records a phase that was actually entered.</summary>
    internal void SetDuration(string phase, double milliseconds) => durations.Add(phase, milliseconds);

    /// <summary>Returns null for phases that were not entered.</summary>
    internal double? Duration(string phase) => durations.TryGetValue(phase, out var value) ? value : null;
}
