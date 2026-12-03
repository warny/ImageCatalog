using System.IO;
using System.Security;
using ImageCatalog.Formats;
using ImageCatalog.Wpf.Infrastructure;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation;

/// <summary>Represents a directory and the files selected during its most recent successful scan.</summary>
public sealed record DirectorySelection(string Path, IReadOnlyList<string> Files);

/// <summary>Provides the filesystem operations used by directory navigation.</summary>
public interface IDirectoryBrowser
{
    /// <summary>Scans one directory for compatible images.</summary>
    Task<DirectorySelection> ScanAsync(string path, CancellationToken token);
    /// <summary>Lists immediate children of a directory.</summary>
    Task<string[]> ChildrenAsync(string path, CancellationToken token);
    /// <summary>Lists the available roots without scanning their contents.</summary>
    Task<string[]> RootsAsync();
}

/// <summary>Runs filesystem operations away from the calling thread.</summary>
public sealed class DirectoryBrowser : IDirectoryBrowser
{
    private readonly SemaphoreSlim scans = new(2);
    private readonly SemaphoreSlim childListings = new(4);

    /// <inheritdoc />
    public async Task<DirectorySelection> ScanAsync(string path, CancellationToken token)
    {
        await scans.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => Scan(path, token), token).ConfigureAwait(false); }
        finally { scans.Release(); }
    }

    /// <summary>Normalizes an existing directory and enumerates its immediately available images.</summary>
    private static DirectorySelection Scan(string path, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Saisissez un chemin de dossier.");
        if (UncPath.TryParse(path, out var unc) && unc.Share is null)
            throw new ArgumentException("Saisissez un partage réseau ou un dossier.");
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        return new DirectorySelection(fullPath, Array.AsReadOnly(ImageSelection.Enumerate(fullPath, token)));
    }

    /// <inheritdoc />
    public async Task<string[]> ChildrenAsync(string path, CancellationToken token)
    {
        await childListings.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => ListChildren(path, token), token).ConfigureAwait(false); }
        finally { childListings.Release(); }
    }

    /// <summary>Lists and sorts the immediate children of a single folder on a worker.</summary>
    private static string[] ListChildren(string path, CancellationToken token)
    {
        var entries = new List<string>();
        foreach (var child in Directory.EnumerateDirectories(path))
        {
            token.ThrowIfCancellationRequested();
            entries.Add(child);
        }
        entries.Sort(StringComparer.OrdinalIgnoreCase);
        return entries.ToArray();
    }

    /// <inheritdoc />
    public Task<string[]> RootsAsync() => Task.Run(() => DriveInfo.GetDrives().Select(drive => drive.Name).ToArray());
}

/// <summary>Publishes the last successful selection and rejects superseded scan results.</summary>
public sealed class DirectorySession(IDirectoryBrowser browser) : ViewModel, IDisposable
{
    private CancellationTokenSource? active;
    public DirectorySelection? Current { get; private set; }
    public string? Error { get; private set; }
    public bool IsLoading => active is not null;
    public long Generation { get; private set; }
    public bool IsRefresh { get; private set; }
    public event EventHandler? Changed;

    /// <summary>Attempts to select a directory while preserving the previous selection on failure.</summary>
    public Task SelectAsync(string path) => ScanAsync(path, refresh: false);

    /// <summary>Refreshes the current directory and signals that its immediate tree neighbors should be refreshed.</summary>
    public Task RefreshAsync() => Current is { } current ? ScanAsync(current.Path, refresh: true) : Task.CompletedTask;

    /// <summary>Starts a new generation and publishes only the result of the latest scan.</summary>
    private async Task ScanAsync(string path, bool refresh)
    {
        active?.Cancel();
        Generation++;
        IsRefresh = refresh;
        using var request = new CancellationTokenSource();
        active = request;
        Error = null;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            var selection = await browser.ScanAsync(path, request.Token);
            if (!request.IsCancellationRequested) Current = selection;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (IsFileError(ex))
        {
            if (!request.IsCancellationRequested) Error = $"Dossier inaccessible ou invalide. {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(active, request))
            {
                active = null;
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>Classifies recoverable navigation and file access errors.</summary>
    public static bool IsFileError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;

    /// <summary>Cancels pending navigation when the window closes.</summary>
    public void Dispose()
    {
        active?.Cancel();
        active = null;
    }
}
