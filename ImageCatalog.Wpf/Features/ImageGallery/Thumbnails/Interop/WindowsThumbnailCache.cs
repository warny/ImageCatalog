using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Interop;

/// <summary>Reads Shell cache entries on a Windows MTA worker and detaches the raster from COM ownership.</summary>
public static class WindowsThumbnailCache
{
    private static readonly Guid CacheClass = new("50EF4544-AC9F-4A8E-B21B-8A26180DB13F");
    private const uint InCacheOnly = 1;

    /// <summary>Returns a cache hit with its native dimensions and Shell quality flag.</summary>
    public static (BitmapSource Bitmap, bool LowQuality)? Read(string path, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) return null;
        token.ThrowIfCancellationRequested();
        object? cache = null;
        IShellItem? item = null;
        ISharedBitmap? shared = null;
        try
        {
            Guid shellItem = typeof(IShellItem).GUID;
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, in shellItem, out item) < 0 || item is null)
                return null;
            token.ThrowIfCancellationRequested();
            cache = Activator.CreateInstance(Type.GetTypeFromCLSID(CacheClass, throwOnError: true)!);
            if (((IThumbnailCache)cache!).GetThumbnail(item, 384, InCacheOnly, out shared, out var flags, out _) < 0 ||
                shared is null || shared.GetSharedBitmap(out var handle) < 0 || handle == IntPtr.Zero)
                return null;
            token.ThrowIfCancellationRequested();
            // The HBITMAP is borrowed. Copy its pixels before releasing ISharedBitmap.
            var source = Imaging.CreateBitmapSourceFromHBitmap(handle, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            return (Copy(source), (flags & 1) != 0);
        }
        finally
        {
            if (shared is not null) Marshal.ReleaseComObject(shared);
            if (item is not null) Marshal.ReleaseComObject(item);
            if (cache is not null) Marshal.ReleaseComObject(cache);
        }
    }

    /// <summary>Copies the native raster at its existing dimensions to independently owned pixels.</summary>
    private static BitmapSource Copy(BitmapSource source)
    {
        if (source.PixelWidth is <= 0 or > 1024 || source.PixelHeight is <= 0 or > 1024)
            throw new NotSupportedException("Dimensions de miniature Windows non prises en charge.");
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int stride = source.PixelWidth * 4;
        var pixels = new byte[stride * source.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        var copy = BitmapSource.Create(source.PixelWidth, source.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        copy.Freeze();
        return copy;
    }

    /// <summary>Resolves a path using the Shell in the current worker apartment.</summary>
    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);

    /// <summary>Matches the 16-byte rgbKey in WTS_THUMBNAILID.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 16)]
    private struct ThumbnailId
    {
        private byte firstByte;
    }

    /// <summary>Represents the IShellItem identity passed directly to the cache.</summary>
    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    /// <summary>Provides the cache lookup slot of the native IThumbnailCache interface.</summary>
    [ComImport, Guid("F676C15D-596A-4CE2-8234-33996F445DB1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IThumbnailCache
    {
        /// <summary>Calls the first vtable method with WTS_INCACHEONLY.</summary>
        [PreserveSig]
        int GetThumbnail([MarshalAs(UnmanagedType.Interface)] IShellItem shellItem, uint requestedSize, uint flags,
            out ISharedBitmap? bitmap, out uint cacheFlags, out ThumbnailId id);
    }

    /// <summary>Owns the borrowed bitmap for the lifetime of the COM object.</summary>
    [ComImport, Guid("091162A4-BC96-411F-AAE8-C5122CD03363"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISharedBitmap
    {
        /// <summary>Returns an HBITMAP owned by this shared bitmap.</summary>
        [PreserveSig]
        int GetSharedBitmap(out IntPtr bitmap);
    }
}
