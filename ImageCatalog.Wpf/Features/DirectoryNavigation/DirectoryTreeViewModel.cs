using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Discovery;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation;

/// <summary>Classifies physical folders separately from virtual and network containers.</summary>
public enum DirectoryNodeKind { ComputerGroup, Drive, NetworkGroup, Server, Share, Directory, Placeholder }

/// <summary>Separates a node's display name from its filesystem or network identity.</summary>
public sealed record DirectoryEntry(DirectoryNodeKind Kind, string Name, string? Path = null, NetworkResourceState? Status = null);

/// <summary>Maintains lazy roots and synchronizes completed navigation with the tree.</summary>
public sealed class DirectoryTreeViewModel : ViewModel, IDisposable
{
    private readonly IDirectoryBrowser browser;
    private readonly DirectorySession session;
    private readonly NetworkLocations network;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken token;
    private readonly IErrorPresenter? errors;
    private DirectoryNode? selected;
    private SelectionIntent? requested;
    private DirectorySelection? synchronized;
    private string? error;

    /// <summary>Creates the computer and network groups and observes committed folder selection.</summary>
    public DirectoryTreeViewModel(IDirectoryBrowser browser, DirectorySession session, IErrorPresenter? errors = null,
        NetworkLocations? network = null, NetworkDiscoverySession? discovery = null)
    {
        this.browser = browser;
        this.session = session;
        this.errors = errors;
        this.network = network ?? new(new EmptyNetworkShares());
        token = lifetime.Token;
        ComputerRoot = CreateNode(new(DirectoryNodeKind.ComputerGroup, "Ce PC"));
        NetworkRoot = CreateNode(new(DirectoryNodeKind.NetworkGroup, "Réseau"));
        Roots = [ComputerRoot, NetworkRoot];
        Discovery = discovery ?? new(this.network);
        RefreshNetwork = new(() =>
        {
            if (NetworkRoot.IsExpanded) UiTasks.Start(Discovery.RefreshAsync, errors);
            else NetworkRoot.IsExpanded = true;
        }, errors: errors);
        CancelNetwork = new(Discovery.Cancel, errors: errors);
        NetworkRoot.PropertyChanged += OnNetworkExpansion;
        foreach (var computer in this.network.Computers()) OnComputerKnown(computer);
        this.network.ComputerKnown += OnComputerKnown;
        session.Changed += OnChanged;
    }

    internal Task PendingSynchronization { get; private set; } = Task.CompletedTask;
    public ObservableCollection<DirectoryNode> Roots { get; }
    public DirectoryNode ComputerRoot { get; }
    public DirectoryNode NetworkRoot { get; }
    public DirectoryNode? SelectedNode => selected;
    public NetworkDiscoverySession Discovery { get; }
    public Command RefreshNetwork { get; }
    public Command CancelNetwork { get; }
    public string? Error { get => error; private set { error = value; Notify(); } }

    /// <summary>Shows drive roots without touching their children.</summary>
    public async Task InitializeAsync()
    {
        ComputerRoot.IsExpanded = true;
        await ComputerRoot.LoadAsync();
        if (!token.IsCancellationRequested) Error = ComputerRoot.ChildrenError;
    }

    /// <summary>Discovers machines on expansion and invalidates pending discovery on collapse.</summary>
    private void OnNetworkExpansion(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(DirectoryNode.IsExpanded)) return;
        if (NetworkRoot.IsExpanded) UiTasks.Start(Discovery.RefreshAsync, errors);
        else Discovery.Cancel();
    }

    /// <summary>Starts synchronization for the completed navigation generation.</summary>
    private void OnChanged(object? sender, EventArgs e)
    {
        if (session.IsLoading || token.IsCancellationRequested) return;
        var generation = session.Generation;
        PendingSynchronization = UiTasks.RunAsync(() => session.Virtual is { } location
            ? SelectVirtualAsync(location) : SynchronizeAsync(generation), errors, token);
    }

    /// <summary>Reveals a virtual destination and lazily loads its children, without selecting a folder.</summary>
    private Task SelectVirtualAsync(VirtualLocation location)
    {
        var node = location.Kind == DirectoryNodeKind.ComputerGroup ? ComputerRoot : NetworkRoot;
        if (location.Server is { } server)
        {
            var known = network.Remember(server, ServerOrigin.Known);
            NetworkRoot.IsExpanded = true;
            node = EnsureChild(NetworkRoot, ServerEntry(known.Name));
        }
        synchronized = null;
        CommitSelection(node);
        node.IsExpanded = true;
        return node.LoadAsync();
    }

    /// <summary>Updates the tree selection without publishing a new navigation request.</summary>
    private void CommitSelection(DirectoryNode node)
    {
        if (selected != node) selected?.MarkSelected(false);
        if (requested?.Node != node) requested?.Node.MarkSelected(false);
        selected = node;
        requested = null;
        node.MarkSelected(true);
        Notify(nameof(SelectedNode));
    }

    /// <summary>Reveals the current directory and refreshes only the selected branch.</summary>
    private async Task SynchronizeAsync(long generation)
    {
        if (session.SelectionIssue is { } issue)
        {
            var failed = requested is { } intent && intent.Generation == generation && intent.Node.IsAttached &&
                SameNavigationPath(intent.Path, issue.Path) ? intent.Node : FindOrAddFailedPath(issue.Path);
            failed?.SetSelectionAccess(DirectoryAccessState.AccessFailed, issue.Summary);
            if (session.AttemptedPath is { } path && UncPath.TryParse(path, out var unc) &&
                unc.SharePath is { } share && unc.Directories.Count == 0)
            {
                network.ObserveAccess(unc, failed: true);
                var known = network.Remember(unc.Server, ServerOrigin.Known);
                var server = EnsureChild(NetworkRoot, ServerEntry(known.Name));
                var failedShare = EnsureChild(server, new(DirectoryNodeKind.Share, unc.Share!, share));
                failedShare.SetNetworkStatus(network.State(unc.Server, unc.Share));
            }
            requested?.Node.MarkSelected(false);
            requested = null;
            selected?.MarkSelected(true);
        }
        if (session.Current is not { } current || (!session.IsRefresh && ReferenceEquals(current, synchronized))) return;
        var node = await FindLocationAsync(current.Path, generation);
        if (node is null || !node.IsAttached || !IsCurrent(generation)) return;

        if (session.IsRefresh && session.Error is null)
        {
            await node.LoadAsync(refresh: true);
            if (!IsCurrent(generation)) return;
        }
        if (session.SelectionIssue is null) node.SetSelectionAccess(DirectoryAccessState.Accessible);
        synchronized = current;
        CommitSelection(node);
    }

    /// <summary>Identifies a failed typed path in the tree without any filesystem probes.</summary>
    private DirectoryNode? FindOrAddFailedPath(string input)
    {
        string path = input.Trim();
        if (path.Length == 0) return null;
        DirectoryNode node;
        IEnumerable<string> parts;
        string parent;
        var isUnc = UncPath.TryParse(path, out var unc);
        if (isUnc && unc.SharePath is { } share)
        {
            var computer = network.Remember(unc.Server, ServerOrigin.Known);
            var server = EnsureChild(NetworkRoot, ServerEntry(computer.Name));
            node = EnsureChild(server, new(DirectoryNodeKind.Share, unc.Share!, share));
            parts = unc.Directories;
            parent = share;
        }
        else
        {
            try
            {
                path = Path.GetFullPath(path);
                parent = Path.GetPathRoot(path)!;
                if (string.IsNullOrEmpty(parent)) return null;
                parts = Path.GetRelativePath(parent, path).Split(Path.DirectorySeparatorChar);
            }
            catch (Exception ex) when (DirectorySession.IsFileError(ex)) { return null; }
            node = EnsureChild(ComputerRoot, new(DirectoryNodeKind.Drive, parent, parent));
        }
        foreach (var part in parts)
        {
            if (part == ".") break;
            parent = isUnc ? parent + "\\" + part : Path.Combine(parent, part);
            node = EnsureChild(node, new(DirectoryNodeKind.Directory, part, parent));
        }
        return node;
    }

    /// <summary>Builds the required local or UNC ancestry and preserves known accessible shares.</summary>
    private async Task<DirectoryNode?> FindLocationAsync(string path, long generation)
    {
        var start = UncPath.TryParse(path, out var unc) && unc.SharePath is { } share
            ? await FindShareAsync(unc, share, generation) : FindDrive(path);
        if (start is not var (node, basePath, parts)) return null;

        foreach (var part in parts)
        {
            if (part == ".") break;
            basePath = UncPath.TryParse(basePath, out _) ? basePath + "\\" + part : Path.Combine(basePath, part);
            bool refreshParent = session.IsRefresh && SamePath(basePath, path);
            if (refreshParent) await node.LoadAsync(refresh: true);
            if (!node.IsAttached || !IsCurrent(generation)) return null;
            node.IsExpanded = true;
            await node.LoadAsync();
            if (!node.IsAttached || !IsCurrent(generation)) return null;
            var child = Find(node, basePath);
            if (child is null && session.Error is not null)
            {
                selected?.MarkSelected(false);
                selected = null;
                Notify(nameof(SelectedNode));
                synchronized = null;
                return null;
            }
            node = child ?? EnsureChild(node, new(DirectoryNodeKind.Directory, part, basePath));
        }
        return node;
    }

    /// <summary>Prepares the server and share of a UNC path, refreshing the shares when requested.</summary>
    private async Task<(DirectoryNode Node, string Path, IEnumerable<string> Remaining)?> FindShareAsync(UncPath unc, string share, long generation)
    {
        network.Visit(unc);
        var server = EnsureChild(NetworkRoot, ServerEntry(unc.Server));
        var node = EnsureChild(server, new(DirectoryNodeKind.Share, unc.Share!, share));
        node.SetNetworkStatus(network.State(unc.Server, unc.Share));
        NetworkRoot.IsExpanded = true;
        if (session.IsRefresh) await server.LoadAsync(refresh: true);
        if (!node.IsAttached || !IsCurrent(generation)) return null;
        server.IsExpanded = true;
        return (node, share, unc.Directories);
    }

    /// <summary>Prepares the root of a local path.</summary>
    private (DirectoryNode Node, string Path, IEnumerable<string> Remaining)? FindDrive(string path)
    {
        string root = Path.GetPathRoot(path) ?? "";
        if (root.Length == 0) return null;
        var node = EnsureChild(ComputerRoot, new(DirectoryNodeKind.Drive, root, root));
        var parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
        ComputerRoot.IsExpanded = true;
        return (node, root, parts);
    }

    /// <summary>Adds or updates the display of a computer reported by either discovery or manual navigation.</summary>
    private void OnComputerKnown(NetworkComputer computer)
    {
        if (token.IsCancellationRequested) return;
        var node = EnsureChild(NetworkRoot, ServerEntry(computer.Name));
        node.Origin = computer.Origin;
        node.SetNetworkStatus(network.State(computer.Name));
    }

    /// <summary>Creates a server container with a Windows UNC identity.</summary>
    private static DirectoryEntry ServerEntry(string server) => new(DirectoryNodeKind.Server, server, @"\\" + server);

    /// <summary>Checks that no newer navigation has started and the tree is still active.</summary>
    private bool IsCurrent(long generation) => !token.IsCancellationRequested && session.Generation == generation;

    /// <summary>Creates a node which delegates navigation and child loading to the owning module.</summary>
    private DirectoryNode CreateNode(DirectoryEntry entry) => new(entry, SelectNodeAsync, ListWithFeedbackAsync, CreateNode, token, errors);

    /// <summary>Reports ordinary enumeration failures without invoking modal presentation.</summary>
    private async Task<IReadOnlyList<DirectoryEntry>> ListWithFeedbackAsync(DirectoryEntry entry, bool refresh,
        CancellationToken requestToken)
    {
        long generation = session.Generation;
        var origin = entry.Kind == DirectoryNodeKind.Server ? NavigationIssueOrigin.Shares : NavigationIssueOrigin.Children;
        string path = entry.Path ?? entry.Name;
        try
        {
            var entries = await LoadEntriesAsync(entry, refresh, requestToken);
            if (!requestToken.IsCancellationRequested)
                session.ReportExpansion(path, origin, generation, entry.Kind == DirectoryNodeKind.Server
                    ? network.LastListingError(entry.Name) : null);
            return entries;
        }
        catch (Exception ex) when (DirectorySession.IsFileError(ex))
        {
            if (!requestToken.IsCancellationRequested) session.ReportExpansion(path, origin, generation, ex.Message);
            throw;
        }
    }

    /// <summary>Lists only the resources immediately contained by a node.</summary>
    private async Task<IReadOnlyList<DirectoryEntry>> LoadEntriesAsync(DirectoryEntry entry, bool refresh, CancellationToken requestToken)
    {
        if (entry.Kind == DirectoryNodeKind.ComputerGroup)
            return (await browser.RootsAsync()).Select(path => new DirectoryEntry(DirectoryNodeKind.Drive, path, path)).ToArray();
        if (entry.Kind == DirectoryNodeKind.NetworkGroup)
            return network.Computers().Select(computer => ServerEntry(computer.Name)).ToArray();
        if (entry.Kind == DirectoryNodeKind.Server)
        {
            try
            {
                return (await network.SharesAsync(entry.Name, refresh, requestToken)).Select(share =>
                    new DirectoryEntry(DirectoryNodeKind.Share, share, entry.Path + "\\" + share,
                        network.State(entry.Name, share))).ToArray();
            }
            finally
            {
                if (!requestToken.IsCancellationRequested)
                    Find(NetworkRoot, entry.Path!)?.SetNetworkStatus(network.State(entry.Name));
            }
        }

        return (await browser.ChildrenAsync(entry.Path!, requestToken)).Select(path =>
            new DirectoryEntry(DirectoryNodeKind.Directory, UncPath.Leaf(path), path)).ToArray();
    }

    /// <summary>Expands virtual nodes or validates a physical directory.</summary>
    private Task SelectNodeAsync(DirectoryNode node)
    {
        if (!node.CanNavigate)
        {
            session.SelectVirtual(new(node.Kind, node.Kind == DirectoryNodeKind.Server ? node.Name : null));
            return Task.CompletedTask;
        }
        requested = new(node, node.FullPath!, session.Generation + 1);
        return session.SelectAsync(node.FullPath!);
    }

    /// <summary>Cancels pending tree enumeration and detaches from navigation notifications.</summary>
    public void Dispose()
    {
        session.Changed -= OnChanged;
        network.ComputerKnown -= OnComputerKnown;
        NetworkRoot.PropertyChanged -= OnNetworkExpansion;
        Discovery.Dispose();
        lifetime.Cancel();
        lifetime.Dispose();
    }

    /// <summary>Finds or adds a child without replacing the existing node.</summary>
    private DirectoryNode EnsureChild(DirectoryNode parent, DirectoryEntry entry)
    {
        if (Find(parent, entry.Path!) is { } old) return old;
        var node = CreateNode(entry);
        var pending = parent.Children.FirstOrDefault(child => child.Kind == DirectoryNodeKind.Placeholder);
        if (pending is not null) parent.Children.Remove(pending);
        int index = 0;
        while (index < parent.Children.Count &&
            StringComparer.OrdinalIgnoreCase.Compare(parent.Children[index].Name, node.Name) <= 0) index++;
        parent.InsertChild(index, node);
        return node;
    }

    /// <summary>Finds a node using Windows path comparison rules.</summary>
    private static DirectoryNode? Find(DirectoryNode parent, string path) =>
        parent.Children.FirstOrDefault(node => node.FullPath is { } candidate && SamePath(candidate, path));

    /// <summary>Matches normalized UNC or local paths for a particular navigation intent.</summary>
    private static bool SameNavigationPath(string first, string second)
    {
        if (UncPath.TryParse(first, out _) || UncPath.TryParse(second, out _))
            return SamePath(first.Trim(), second.Trim());
        try { return SamePath(Path.GetFullPath(first.Trim()), Path.GetFullPath(second.Trim())); }
        catch (Exception ex) when (DirectorySession.IsFileError(ex)) { return false; }
    }

    /// <summary>Associates a tree selection with the exact physical navigation it initiated.</summary>
    private sealed record SelectionIntent(DirectoryNode Node, string Path, long Generation);

    /// <summary>Compares paths case-insensitively without trailing separators.</summary>
    private static bool SamePath(string first, string second) =>
        string.Equals(UncPath.Identity(first), UncPath.Identity(second), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Describes observed results of a directory selection attempt.</summary>
public enum DirectoryAccessState { Unknown, Accessible, AccessFailed }

/// <summary>Represents a lazy real or virtual resource in the directory tree.</summary>
public sealed class DirectoryNode : ViewModel
{
    private readonly DirectoryEntry entry;
    private readonly Func<DirectoryNode, Task> select;
    private readonly Func<DirectoryEntry, bool, CancellationToken, Task<IReadOnlyList<DirectoryEntry>>> list;
    private readonly Func<DirectoryEntry, DirectoryNode> create;
    private readonly CancellationToken token;
    private readonly IErrorPresenter? errors;
    private bool expanded;
    private bool selected;
    private bool loaded;
    private Task? loading;
    private CancellationTokenSource? activeLoad;
    private bool refreshPending;
    private ServerOrigin origin;
    private NetworkResourceState? networkStatus;

    /// <summary>Initializes a node and its lazy expansion affordance.</summary>
    public DirectoryNode(DirectoryEntry entry, Func<DirectoryNode, Task> select,
        Func<DirectoryEntry, bool, CancellationToken, Task<IReadOnlyList<DirectoryEntry>>> list, Func<DirectoryEntry, DirectoryNode> create,
        CancellationToken token, IErrorPresenter? errors)
    {
        this.entry = entry;
        networkStatus = entry.Status;
        this.select = select;
        this.list = list;
        this.create = create;
        this.token = token;
        this.errors = errors;
        if (IsContainer) Children.Add(create(new(DirectoryNodeKind.Placeholder, "Chargement…")));
    }

    public string? FullPath => entry.Path;
    public string Name => entry.Name;
    public DirectoryNodeKind Kind => entry.Kind;
    public ServerOrigin Origin
    {
        get => origin;
        internal set { origin = value; Notify(); Notify(nameof(OriginLabel)); }
    }
    public string? OriginLabel => Kind != DirectoryNodeKind.Server ? null :
        (origin & (ServerOrigin.Shell | ServerOrigin.WNet)) != 0 ? "Ordinateur découvert par Windows" : "Ordinateur connu";
    public string? NetworkStatusLabel => networkStatus is not { } status ? null :
        (status.InLatestListing ? "Présent dans le dernier résultat" : "Ressource déjà connue") +
        (status.LastAccessFailed ? " · Dernier accès en échec" : "");

    /// <summary>Updates the evidence displayed for a retained network node.</summary>
    internal void SetNetworkStatus(NetworkResourceState? status)
    {
        if (status is null || networkStatus == status) return;
        networkStatus = status;
        Notify(nameof(NetworkStatusLabel));
    }

    public string? ChildrenError { get; private set; }
    public string? SelectionError { get; private set; }
    public DirectoryAccessState AccessState { get; private set; }
    public bool HasAccessFailure => AccessState == DirectoryAccessState.AccessFailed || ChildrenError is not null;
    public string AccessibilityName => HasAccessFailure ? $"{Name} · {(SelectionError is not null ? "Échec de l’accès" : "Échec de l’énumération")}" : Name;

    /// <summary>Updates only selection access evidence, leaving child enumeration evidence independent.</summary>
    internal void SetSelectionAccess(DirectoryAccessState state, string? message = null)
    {
        AccessState = state;
        SelectionError = message;
        Notify(nameof(AccessState));
        Notify(nameof(SelectionError));
        Notify(nameof(HasAccessFailure));
        Notify(nameof(AccessibilityName));
    }
    public bool CanNavigate => Kind is DirectoryNodeKind.Drive or DirectoryNodeKind.Share or DirectoryNodeKind.Directory;
    public DirectoryNode? Parent { get; private set; }
    public bool IsAttached { get; private set; } = true;
    public bool IsContainer => Kind != DirectoryNodeKind.Placeholder;
    public ObservableCollection<DirectoryNode> Children { get; } = [];

    public bool IsExpanded
    {
        get => expanded;
        set
        {
            if (expanded == value) return;
            expanded = value;
            Notify();
            if (value) UiTasks.Start(() => LoadAsync(), errors);
        }
    }

    public bool IsSelected
    {
        get => selected;
        set
        {
            if (selected == value) return;
            MarkSelected(value);
            if (value && IsContainer) UiTasks.Start(() => select(this), errors);
        }
    }

    /// <summary>Updates the selection binding without requesting navigation.</summary>
    public void MarkSelected(bool value)
    {
        selected = value;
        Notify(nameof(IsSelected));
    }

    /// <summary>Invalidates an in-flight result on refresh and serializes calls for this node.</summary>
    public Task LoadAsync(bool refresh = false)
    {
        if (!IsContainer || !IsAttached || token.IsCancellationRequested) return Task.CompletedTask;
        if (refresh)
        {
            refreshPending = true;
            activeLoad?.Cancel();
        }
        if (loading is { IsCompleted: false }) return loading;
        return loaded && !refreshPending ? Task.CompletedTask : loading = RunLoadsAsync();
    }

    /// <summary>Waits for the current provider to release its resources before applying a queued refresh.</summary>
    private async Task RunLoadsAsync()
    {
        do
        {
            var refresh = refreshPending;
            refreshPending = false;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
            activeLoad = request;
            try { await LoadChildrenAsync(refresh, request.Token); }
            finally { activeLoad = null; }
        } while (refreshPending && IsAttached && !token.IsCancellationRequested);
    }

    /// <summary>Inserts an attached node with a stable model ancestry for view realization.</summary>
    internal void InsertChild(int index, DirectoryNode node)
    {
        node.Parent = this;
        Children.Insert(index, node);
    }

    /// <summary>Prevents detached nodes and descendants from mutating their collections.</summary>
    internal void Detach()
    {
        IsAttached = false;
        MarkSelected(false);
        activeLoad?.Cancel();
        foreach (var child in Children) child.Detach();
    }

    /// <summary>Updates immediate children only for a valid listing request.</summary>
    private async Task LoadChildrenAsync(bool refresh, CancellationToken requestToken)
    {
        try
        {
            var entries = await list(entry, refresh, requestToken);
            if (!IsAttached || requestToken.IsCancellationRequested) return;
            ApplyEntries(entries);
            loaded = true;
            if (Children.Count == 0 && Kind == DirectoryNodeKind.NetworkGroup)
                Children.Add(create(new(DirectoryNodeKind.Placeholder, "Aucun ordinateur connu")));
            ChildrenError = null;
            Notify(nameof(ChildrenError));
            Notify(nameof(HasAccessFailure));
            Notify(nameof(AccessibilityName));
        }
        catch (OperationCanceledException) when (requestToken.IsCancellationRequested) { }
        catch (Exception ex) when (DirectorySession.IsFileError(ex) || ex is Win32Exception)
        {
            if (!IsAttached || requestToken.IsCancellationRequested) return;
            ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, "Exploration du dossier");
            ChildrenError = ex.Message;
            Notify(nameof(ChildrenError));
            Notify(nameof(HasAccessFailure));
            Notify(nameof(AccessibilityName));
            if (Children.All(child => !child.IsContainer))
            {
                Children.Clear();
                Children.Add(create(new(DirectoryNodeKind.Placeholder, "Accès impossible. Actualisez pour réessayer.")));
            }
        }
    }

    /// <summary>Reconciles results without resetting node identity, selection, or expansion.</summary>
    private void ApplyEntries(IReadOnlyList<DirectoryEntry> entries)
    {
        var unique = entries.DistinctBy(item => UncPath.Identity(item.Path!), StringComparer.OrdinalIgnoreCase).ToArray();
        var paths = unique.Select(item => UncPath.Identity(item.Path!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = Children.Count - 1; i >= 0; i--)
        {
            if (Children[i].FullPath is { } path && paths.Contains(UncPath.Identity(path))) continue;
            Children[i].Detach();
            Children.RemoveAt(i);
        }

        var retained = Children.ToDictionary(child => UncPath.Identity(child.FullPath!), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < unique.Length; i++)
        {
            var key = UncPath.Identity(unique[i].Path!);
            if (!retained.TryGetValue(key, out var child)) InsertChild(i, create(unique[i]));
            else
            {
                child.SetNetworkStatus(unique[i].Status);
                if (!ReferenceEquals(Children[i], child)) Children.Move(Children.IndexOf(child), i);
            }
        }
    }
}
