using ImageCatalog.Core;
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

/// <summary>Bounds local and network reads independently while holding the slot until the operation returns.</summary>
internal sealed class DirectoryIoLanes(Func<string, bool> isRemote, int localLimit, int remoteLimit)
{
    private static readonly SemaphoreSlim classificationSlots = new(2);
    private readonly SemaphoreSlim local = new(localLimit);
    private readonly SemaphoreSlim remote = new(remoteLimit);

    /// <summary>Runs one filesystem operation off the caller's thread in its matching lane.</summary>
    public async Task<T> RunAsync<T>(string path, Func<T> operation, CancellationToken token, bool dedicated = false)
    {
        // Drive classification can call Win32. Queue it only after reserving a worker slot.
        await classificationSlots.WaitAsync(token).ConfigureAwait(false);
        bool network;
        try { network = await Task.Run(() => isRemote(path), token).ConfigureAwait(false); }
        finally { classificationSlots.Release(); }
        var gate = network ? remote : local;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var options = dedicated ? TaskCreationOptions.LongRunning : TaskCreationOptions.None;
            return await Task.Factory.StartNew(operation, token, options, TaskScheduler.Default).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }
}

/// <summary>Runs filesystem operations away from the calling thread.</summary>
public sealed class DirectoryBrowser(ThumbnailProvidersConfiguration? thumbnailProviders = null) : IDirectoryBrowser
{
    private readonly DirectoryIoLanes scans = new(IsRemote, localLimit: 2, remoteLimit: 2);
    private readonly DirectoryIoLanes childListings = new(IsRemote, localLimit: 4, remoteLimit: 4);

    /// <inheritdoc />
    public Task<DirectorySelection> ScanAsync(string path, CancellationToken token) =>
        scans.RunAsync(path, () => Scan(path, token), token);

    /// <summary>Classifies UNC paths and Windows mapped network drives without opening their contents.</summary>
    internal static bool IsRemote(string path)
    {
        if (path.TrimStart().Replace('/', '\\').StartsWith(@"\\", StringComparison.Ordinal)) return true;
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(path.Trim())) is { Length: > 0 } root &&
                new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (Exception ex) when (DirectorySession.IsFileError(ex)) { return false; }
    }

    /// <summary>Normalizes an existing directory and enumerates its immediately available images.</summary>
    private DirectorySelection Scan(string path, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Saisissez un chemin de dossier.");
        if (UncPath.TryParse(path, out var unc) && unc.Share is null)
            throw new ArgumentException("Saisissez un partage réseau ou un dossier.");
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        return new DirectorySelection(fullPath, Array.AsReadOnly(ImageSelection.Enumerate(fullPath, token, thumbnailProviders: thumbnailProviders)));
    }

    /// <inheritdoc />
    public Task<string[]> ChildrenAsync(string path, CancellationToken token) =>
        childListings.RunAsync(path, () => ListChildren(path, token), token);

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

/// <summary>Identifies a virtual tree destination without treating it as a physical directory.</summary>
public sealed record VirtualLocation(DirectoryNodeKind Kind, string? Server = null);

/// <summary>Allows the address field to request a virtual selection without depending on the tree.</summary>
public interface IVirtualDirectoryNavigator
{
    /// <summary>Commits a virtual location while retaining the last successful physical scan.</summary>
    void SelectVirtual(VirtualLocation location);
}

/// <summary>Distinguishes image scanning from child and share enumeration failures.</summary>
public enum NavigationIssueOrigin { Selection, Children, Shares }

/// <summary>Describes a failed navigation operation with its original path and diagnostic detail.</summary>
public sealed record NavigationIssue(string Path, NavigationIssueOrigin Origin, string Message)
{
    public string Summary => (Origin switch
    {
        NavigationIssueOrigin.Selection => "Dossier inaccessible ou invalide",
        NavigationIssueOrigin.Children => "Sous-dossiers inaccessibles",
        _ => "Partages inaccessibles"
    }) + $" : {Path} · {Message}";
}

/// <summary>Publishes the last successful selection and rejects superseded scan results.</summary>
public sealed class DirectorySession(IDirectoryBrowser browser) : ViewModel, IDisposable, IVirtualDirectoryNavigator
{
    private CancellationTokenSource? active;
    public DirectorySelection? Current { get; private set; }
    public string? Error => SelectionIssue?.Summary;
    public NavigationIssue? SelectionIssue { get; private set; }
    public NavigationIssue? ExpansionIssue { get; private set; }
    public event EventHandler? IssuesChanged;
    public bool IsLoading => active is not null;
    public long Generation { get; private set; }
    public bool IsRefresh { get; private set; }
    public bool IsAnalysisRefresh { get; private set; }
    public VirtualLocation? Virtual { get; private set; }
    public string? AttemptedPath { get; private set; }
    public event EventHandler? Changed;

    /// <summary>Attempts to select a directory while preserving the previous selection on failure.</summary>
    public Task SelectAsync(string path) => ScanAsync(path, refresh: false);

    /// <summary>Refreshes the current directory and signals that its immediate tree neighbors should be refreshed.</summary>
    public Task RefreshAsync() => Current is { } current ? ScanAsync(current.Path, refresh: true) : Task.CompletedTask;

    /// <summary>Refreshes a completed analysis folder only while it is still the active physical view.</summary>
    internal Task RefreshAfterAnalysisAsync(string path, CancellationToken token) =>
        !token.IsCancellationRequested && !IsLoading && Virtual is null &&
        string.Equals(Current?.Path, path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? ScanAsync(path, refresh: true, token, analysisRefresh: true) : Task.CompletedTask;

    /// <inheritdoc />
    public void SelectVirtual(VirtualLocation location)
    {
        Generation++;
        var previous = active;
        active = null;
        Virtual = location;
        AttemptedPath = null;
        IsRefresh = false;
        IsAnalysisRefresh = false;
        SetSelectionIssue(null);
        previous?.Cancel();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Starts a new generation and publishes only the result of the latest scan.</summary>
    private async Task ScanAsync(string path, bool refresh, CancellationToken token = default, bool analysisRefresh = false)
    {
        var previous = active;
        Generation++;
        IsRefresh = refresh;
        IsAnalysisRefresh = analysisRefresh;
        Virtual = null;
        AttemptedPath = path;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        active = request;
        previous?.Cancel();
        SetSelectionIssue(null);
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            var selection = await browser.ScanAsync(path, request.Token);
            if (!request.IsCancellationRequested) Current = selection;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (IsFileError(ex))
        {
            if (ReferenceEquals(active, request) && !request.IsCancellationRequested)
            {
                ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, "Ouverture du dossier", path);
                SetSelectionIssue(new(path, NavigationIssueOrigin.Selection, ex.Message));
            }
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
        ex is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception;

    /// <summary>Publishes the latest expansion error only for a current navigation generation.</summary>
    internal void ReportExpansion(string path, NavigationIssueOrigin origin, long generation, string? message)
    {
        if (generation != Generation) return;
        if (message is not null) ExpansionIssue = new(path, origin, message);
        else if (ExpansionIssue is { } issue && issue.Origin == origin &&
                 string.Equals(issue.Path, path, StringComparison.OrdinalIgnoreCase)) ExpansionIssue = null;
        else return;
        IssuesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Refreshes selection feedback independently of physical selection notifications.</summary>
    private void SetSelectionIssue(NavigationIssue? issue)
    {
        if (SelectionIssue == issue) return;
        SelectionIssue = issue;
        IssuesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Cancels pending navigation when the window closes.</summary>
    public void Dispose()
    {
        active?.Cancel();
        active = null;
    }
}
