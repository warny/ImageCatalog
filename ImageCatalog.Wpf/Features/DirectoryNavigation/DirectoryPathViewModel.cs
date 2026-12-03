using Microsoft.Win32;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation;

/// <summary>Provides the platform folder picker.</summary>
public interface IFolderPicker
{
    /// <summary>Returns the selected path or null when the picker is dismissed.</summary>
    string? Pick(string? initialPath);
}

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

/// <summary>Validates typed paths and exposes navigation commands.</summary>
public sealed class DirectoryPathViewModel : ViewModel
{
    private readonly DirectorySession session;
    private DirectorySelection? displayed;
    private string text = "";

    /// <summary>Connects typed paths, refresh, and the folder picker to the selection session.</summary>
    public DirectoryPathViewModel(DirectorySession session, IFolderPicker picker, IErrorPresenter? errors = null)
    {
        this.session = session;
        Validate = new(() => session.SelectAsync(Text), errors: errors, allowConcurrent: true);
        Browse = new(async () =>
        {
            if (picker.Pick(session.Current?.Path) is { } path)
            {
                Text = path;
                await session.SelectAsync(path);
            }
        }, errors: errors);
        Reload = new(session.RefreshAsync, () => session.Current is not null && !session.IsLoading, errors);
        session.Changed += OnSelectionChanged;
    }

    public Command Validate { get; }
    public Command Browse { get; }
    public Command Reload { get; }
    public string? Error => session.Error;
    public string Text { get => text; set { text = value; Notify(); } }

    /// <summary>Updates the field after a successful navigation and refreshes validation feedback.</summary>
    private void OnSelectionChanged(object? sender, EventArgs e)
    {
        if (session.Current is { } current && !ReferenceEquals(displayed, current))
        {
            displayed = current;
            Text = current.Path;
        }
        Notify(nameof(Error));
        Reload.Refresh();
    }
}
