using Microsoft.Win32;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation;

/// <summary>Opens the Windows folder picker owned by the main window.</summary>
public sealed class WindowsFolderPicker : IFolderPicker
{
    /// <inheritdoc />
    public string? Pick(string? initialPath)
    {
        var dialog = new OpenFolderDialog { Title = "Sélectionner un dossier", InitialDirectory = initialPath ?? "" };
        return dialog.ShowDialog(System.Windows.Application.Current.MainWindow) == true ? dialog.FolderName : null;
    }
}

