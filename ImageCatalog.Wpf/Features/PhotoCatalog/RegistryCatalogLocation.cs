using ImageCatalog.Core;
using Microsoft.Win32;

namespace ImageCatalog.Wpf.Features.PhotoCatalog;

/// <summary>Stores the selected catalog path in the current Windows user's registry.</summary>
public sealed class RegistryCatalogLocation : ICatalogLocation
{
    private const string Key = @"Software\ImageCatalog";
    private const string Value = "CatalogPath";

    /// <inheritdoc />
    public string? GetPath()
    {
        using var entry = Registry.CurrentUser.OpenSubKey(Key);
        return entry?.GetValue(Value, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    /// <inheritdoc />
    public void SetPath(string path)
    {
        using var entry = Registry.CurrentUser.CreateSubKey(Key);
        entry.SetValue(Value, path, RegistryValueKind.String);
    }
}
