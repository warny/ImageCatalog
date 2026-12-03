using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.PromptEditor;
using ImageCatalog.Wpf.Features.StatusBar;
using ImageCatalog.Wpf.Features.Toolbar;

namespace ImageCatalog.Wpf.Shell;

/// <summary>Provides the child models used by the shell layout.</summary>
public sealed record MainWindowViewModel(ToolbarViewModel Toolbar, DirectoryPathViewModel Path,
    DirectoryTreeViewModel Tree, PromptEditorViewModel Prompt, ImageGalleryViewModel Gallery, StatusBarViewModel Status);
