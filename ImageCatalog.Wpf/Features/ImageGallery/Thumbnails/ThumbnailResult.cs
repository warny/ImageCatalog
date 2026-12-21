using System.IO;
using ImageCatalog.Core;

namespace ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;

/// <summary>Identifies where the displayed pixels were obtained.</summary>
public enum ThumbnailSource { SubDirectoryCache, WindowsCache, Original }

/// <summary>Distinguishes external previews from verified original decodes.</summary>
public enum ThumbnailQuality { Preview, Final }

/// <summary>Identifies an original and its observed file version.</summary>
public sealed record ThumbnailRequest(string Path, SourceStamp Stamp);

/// <summary>Describes a detached raster, its dimensions, provenance and observed external version.</summary>
public sealed record ThumbnailResult<T>(ThumbnailRequest Request, T Pixels, int Width, int Height, long Bytes,
    ThumbnailSource Source, ThumbnailQuality Quality, SourceStamp? ExternalStamp = null, bool LowQuality = false,
    string? ExternalPath = null, long ExternalRevision = 0) where T : class
{
    public int? OriginalOrientation { get; init; }
}

/// <summary>Provides a raster for an original, or returns null when no usable raster is available.</summary>
public interface IThumbnailProvider<T> where T : class
{
    /// <summary>Reads or decodes the requested preview off the UI thread.</summary>
    ThumbnailResult<T>? Read(ThumbnailRequest request, CancellationToken token);
}


/// <summary>Indicates that a source version was positively observed to have changed.</summary>
public sealed class ThumbnailSourceChangedException(string path) : IOException($"Image modifiée : {path}");
