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
public sealed record DirectoryEntry(DirectoryNodeKind Kind, string Name, string? Path = null);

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
    private DirectoryNode? requested;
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
        PendingSynchronization = UiTasks.RunAsync(() => SynchronizeAsync(generation), errors, token);
    }

    /// <summary>Reveals the current directory and refreshes only the selected branch.</summary>
    private async Task SynchronizeAsync(long generation)
    {
        if (session.Error is not null)
        {
            requested?.MarkSelected(false);
            requested = null;
            selected?.MarkSelected(true);
        }
        if (session.Current is not { } current || (!session.IsRefresh && ReferenceEquals(current, synchronized))) return;
        var node = await FindLocationAsync(current.Path, generation);
        if (node is null || !IsCurrent(generation)) return;

        if (session.IsRefresh && session.Error is null)
        {
            await node.LoadAsync(refresh: true);
            if (!IsCurrent(generation)) return;
        }
        if (selected != node) selected?.MarkSelected(false);
        if (requested != node) requested?.MarkSelected(false);
        selected = node;
        synchronized = current;
        requested = null;
        node.MarkSelected(true);
    }

    /// <summary>Builds the required local or UNC ancestry and preserves known accessible shares.</summary>
    private async Task<DirectoryNode?> FindLocationAsync(string path, long generation)
    {
        DirectoryNode node;
        string basePath;
        IEnumerable<string> parts;
        if (UncPath.TryParse(path, out var unc) && unc.SharePath is { } share)
        {
            network.Visit(unc);
            var server = EnsureChild(NetworkRoot, ServerEntry(unc.Server));
            node = EnsureChild(server, new(DirectoryNodeKind.Share, unc.Share!, share));
            basePath = share;
            parts = unc.Directories;
            NetworkRoot.IsExpanded = true;
            if (session.IsRefresh) await server.LoadAsync(refresh: true);
            if (!IsCurrent(generation)) return null;
            server.IsExpanded = true;
        }
        else
        {
            basePath = Path.GetPathRoot(path) ?? "";
            if (basePath.Length == 0) return null;
            node = EnsureChild(ComputerRoot, new(DirectoryNodeKind.Drive, basePath, basePath));
            parts = Path.GetRelativePath(basePath, path).Split(Path.DirectorySeparatorChar);
            ComputerRoot.IsExpanded = true;
        }

        foreach (var part in parts)
        {
            if (part == ".") break;
            basePath = UncPath.TryParse(basePath, out _) ? basePath + "\\" + part : Path.Combine(basePath, part);
            bool refreshParent = session.IsRefresh && SamePath(basePath, path);
            if (refreshParent) await node.LoadAsync(refresh: true);
            if (!IsCurrent(generation)) return null;
            node.IsExpanded = true;
            await node.LoadAsync();
            if (!IsCurrent(generation)) return null;
            var child = Find(node, basePath);
            if (child is null && session.Error is not null)
            {
                selected?.MarkSelected(false);
                selected = null;
                synchronized = null;
                return null;
            }
            node = child ?? EnsureChild(node, new(DirectoryNodeKind.Directory, part, basePath));
        }
        return node;
    }

    /// <summary>Adds or updates the display of a computer reported by either discovery or manual navigation.</summary>
    private void OnComputerKnown(NetworkComputer computer)
    {
        if (token.IsCancellationRequested) return;
        var node = EnsureChild(NetworkRoot, ServerEntry(computer.Name));
        node.Origin = computer.Origin;
    }

    /// <summary>Creates a server container with a Windows UNC identity.</summary>
    private static DirectoryEntry ServerEntry(string server) => new(DirectoryNodeKind.Server, server, @"\\" + server);

    /// <summary>Checks that no newer navigation has started and the tree is still active.</summary>
    private bool IsCurrent(long generation) => !token.IsCancellationRequested && session.Generation == generation;

    /// <summary>Creates a node which delegates navigation and child loading to the owning module.</summary>
    private DirectoryNode CreateNode(DirectoryEntry entry) => new(entry, SelectNodeAsync, LoadEntriesAsync, CreateNode, token, errors);

    /// <summary>Lists only the resources immediately contained by a node.</summary>
    private async Task<IReadOnlyList<DirectoryEntry>> LoadEntriesAsync(DirectoryEntry entry, bool refresh)
    {
        if (entry.Kind == DirectoryNodeKind.ComputerGroup)
            return (await browser.RootsAsync()).Select(path => new DirectoryEntry(DirectoryNodeKind.Drive, path, path)).ToArray();
        if (entry.Kind == DirectoryNodeKind.NetworkGroup)
            return network.Computers().Select(computer => ServerEntry(computer.Name)).ToArray();
        if (entry.Kind == DirectoryNodeKind.Server)
            return (await network.SharesAsync(entry.Name, refresh, token)).Select(share =>
                new DirectoryEntry(DirectoryNodeKind.Share, share, entry.Path + "\\" + share)).ToArray();

        return (await browser.ChildrenAsync(entry.Path!, token)).Select(path =>
            new DirectoryEntry(DirectoryNodeKind.Directory, UncPath.Leaf(path), path)).ToArray();
    }

    /// <summary>Expands virtual nodes or validates a physical directory.</summary>
    private Task SelectNodeAsync(DirectoryNode node)
    {
        if (!node.CanNavigate)
        {
            node.IsExpanded = true;
            return Task.CompletedTask;
        }
        requested = node;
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
        parent.Children.Insert(index, node);
        return node;
    }

    /// <summary>Finds a node using Windows path comparison rules.</summary>
    private static DirectoryNode? Find(DirectoryNode parent, string path) =>
        parent.Children.FirstOrDefault(node => node.FullPath is { } candidate && SamePath(candidate, path));

    /// <summary>Compares paths case-insensitively without trailing separators.</summary>
    private static bool SamePath(string first, string second) =>
        string.Equals(UncPath.Identity(first), UncPath.Identity(second), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Represents a lazy real or virtual resource in the directory tree.</summary>
public sealed class DirectoryNode : ViewModel
{
    private readonly DirectoryEntry entry;
    private readonly Func<DirectoryNode, Task> select;
    private readonly Func<DirectoryEntry, bool, Task<IReadOnlyList<DirectoryEntry>>> list;
    private readonly Func<DirectoryEntry, DirectoryNode> create;
    private readonly CancellationToken token;
    private readonly IErrorPresenter? errors;
    private bool expanded;
    private bool selected;
    private bool loaded;
    private Task? loading;
    private ServerOrigin origin;

    /// <summary>Initializes a node and its lazy expansion affordance.</summary>
    public DirectoryNode(DirectoryEntry entry, Func<DirectoryNode, Task> select,
        Func<DirectoryEntry, bool, Task<IReadOnlyList<DirectoryEntry>>> list, Func<DirectoryEntry, DirectoryNode> create,
        CancellationToken token, IErrorPresenter? errors)
    {
        this.entry = entry;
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
    public string? ChildrenError { get; private set; }
    public bool CanNavigate => Kind is DirectoryNodeKind.Drive or DirectoryNodeKind.Share or DirectoryNodeKind.Directory;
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

    /// <summary>Coalesces normal loads and reruns the enumeration after explicit invalidation.</summary>
    public async Task LoadAsync(bool refresh = false)
    {
        if (!IsContainer || token.IsCancellationRequested) return;
        if (loading is { IsCompleted: false } pending)
        {
            await pending;
            if (!refresh || token.IsCancellationRequested) return;
            if (loading != pending) { await loading; return; }
        }
        if (loaded && !refresh) return;
        await (loading = LoadChildrenAsync(refresh));
    }

    /// <summary>Updates immediate children in place to preserve the containers of surviving entries.</summary>
    private async Task LoadChildrenAsync(bool refresh)
    {
        try
        {
            var entries = await list(entry, refresh);
            if (token.IsCancellationRequested) return;
            ApplyEntries(entries);
            loaded = true;
            if (Children.Count == 0 && Kind == DirectoryNodeKind.NetworkGroup)
                Children.Add(create(new(DirectoryNodeKind.Placeholder, "Aucun ordinateur connu")));
            ChildrenError = null;
            Notify(nameof(ChildrenError));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (DirectorySession.IsFileError(ex) || ex is Win32Exception)
        {
            if (token.IsCancellationRequested) return;
            ChildrenError = ex.Message;
            Notify(nameof(ChildrenError));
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
            if (Children[i].FullPath is not { } child || !paths.Contains(UncPath.Identity(child))) Children.RemoveAt(i);

        var retained = Children.ToDictionary(child => UncPath.Identity(child.FullPath!), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < unique.Length; i++)
        {
            var key = UncPath.Identity(unique[i].Path!);
            if (!retained.TryGetValue(key, out var child)) Children.Insert(i, create(unique[i]));
            else if (!ReferenceEquals(Children[i], child)) Children.Move(Children.IndexOf(child), i);
        }
    }
}
