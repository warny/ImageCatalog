using ImageCatalog.Core;

namespace ImageCatalog.Index;

/// <summary>Validates an explicit catalog choice before changing the configured location.</summary>
public sealed class CatalogSelection(ICatalogLocation location)
{
    /// <summary>Returns the current configured path without silently opening or creating a database.</summary>
    public string? GetConfiguredPath() => location.GetPath();

    /// <summary>Records a validated explicit selection; an empty selection represents cancellation.</summary>
    public CatalogStore? Select(string? path, bool create)
    {
        if (path is null) return null;
        var store = create ? CatalogStore.Create(path) : CatalogStore.Open(path);
        location.SetPath(store.Path);
        return store;
    }
}
