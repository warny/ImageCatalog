using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Infrastructure;
using ImageCatalog.Wpf.Features.PhotoCatalog;

namespace ImageCatalog.Wpf.Features.Toolbar;

/// <summary>Exposes the owning modules' commands to the toolbar.</summary>
public sealed record ToolbarViewModel(Command Browse, Command Reload, Command Analyze, Command Reanalyze,
    Command DetectFaces, Command Cancel, Command Settings, FaceDetectionCache Faces, CatalogWorkspaceViewModel? Catalog = null, Command? FaceVisibility = null, Command? People = null, Command? References = null, Command? Resolve = null, Command? ForceReferences = null, Command? InspectReferences = null, Command? RestoreXmp = null)
{
    public Command ToggleFaceRegions { get; } = FaceVisibility ?? new(Faces.Toggle);
}
