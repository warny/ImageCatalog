using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.Toolbar;

/// <summary>Exposes the owning modules' commands to the toolbar.</summary>
public sealed record ToolbarViewModel(Command Browse, Command Reload, Command Analyze, Command Reanalyze,
    Command DetectFaces, Command Cancel, Command Settings, FaceDetectionCache Faces)
{
    public Command ToggleFaceRegions { get; } = new(Faces.Toggle);
}
