using System.IO;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Stores the selected image presentation separately from analysis settings.</summary>
public sealed class ImageViewModeViewModel
    : ViewModel
{
    private readonly string? path;
    private readonly IErrorPresenter? errors;
    private bool saving;

    /// <summary>Creates explicit gallery and detail view commands.</summary>
    public ImageViewModeViewModel(string? path, IErrorPresenter? errors = null)
    {
        this.path = path;
        this.errors = errors;
        ShowGrid = new(() => SetAsync(false), () => !saving && IsDetailed, errors);
        ShowDetails = new(() => SetAsync(true), () => !saving && !IsDetailed, errors);
    }

    public event Action? Changing;
    public bool IsDetailed { get; private set; }
    public Command ShowGrid { get; }
    public Command ShowDetails { get; }

    /// <summary>Restores the last mode from the local user preferences.</summary>
    public async Task InitializeAsync()
    {
        if (path is null) return;
        try
        {
            string value = await File.ReadAllTextAsync(path);
            Apply(value == "details");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (DirectorySession.IsFileError(ex))
        {
            System.Diagnostics.Trace.TraceWarning("Préférence d’affichage indisponible : {0}", ex.Message);
        }
    }

    /// <summary>Updates the visible mode and atomically persists the new value.</summary>
    private async Task SetAsync(bool detailed)
    {
        saving = true;
        Apply(detailed);
        try
        {
            if (path is null) return;
            await Task.Run(async () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllTextAsync(temp, detailed ? "details" : "grid");
                    File.Move(temp, path, overwrite: true);
                }
                finally { File.Delete(temp); }
            });
        }
        catch (Exception ex) when (DirectorySession.IsFileError(ex))
        {
            System.Diagnostics.Trace.TraceWarning("Préférence d’affichage non enregistrée : {0}", ex.Message);
            errors?.Show(ex);
        }
        finally
        {
            saving = false;
            ShowGrid.Refresh();
            ShowDetails.Refresh();
        }
    }

    /// <summary>Publishes a mode transition after allowing the active view to capture its position.</summary>
    private void Apply(bool detailed)
    {
        if (IsDetailed == detailed) return;
        Changing?.Invoke();
        IsDetailed = detailed;
        Notify(nameof(IsDetailed));
        ShowGrid.Refresh();
        ShowDetails.Refresh();
    }
}
