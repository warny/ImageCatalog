using System.Collections.ObjectModel;
using System.IO;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation;

/// <summary>Maintains lazy roots and synchronizes completed navigation with the tree.</summary>
public sealed class DirectoryTreeViewModel : ViewModel, IDisposable
{
    private readonly IDirectoryBrowser browser;
    private readonly DirectorySession session;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken token;
    private readonly IErrorPresenter? errors;
    private DirectoryNode? selected;
    private DirectoryNode? requested;
    private DirectorySelection? synchronized;
    private string? error;

    /// <summary>Subscribes to successful directory selection.</summary>
    public DirectoryTreeViewModel(IDirectoryBrowser browser, DirectorySession session, IErrorPresenter? errors = null)
    {
        this.browser = browser;
        this.session = session;
        this.errors = errors;
        token = lifetime.Token;
        session.Changed += OnChanged;
    }

    internal Task PendingSynchronization { get; private set; } = Task.CompletedTask;
    public ObservableCollection<DirectoryNode> Roots { get; } = [];
    public string? Error { get => error; private set { error = value; Notify(); } }

    /// <summary>Populates drive roots without touching their children.</summary>
    public async Task InitializeAsync()
    {
        try
        {
            var roots = await browser.RootsAsync();
            if (token.IsCancellationRequested) return;
            foreach (var root in roots)
                if (Find(Roots, root) is null) Roots.Add(CreateNode(root));
        }
        catch (Exception ex) when (DirectorySession.IsFileError(ex))
        {
            if (!token.IsCancellationRequested) Error = ex.Message;
        }
    }

    /// <summary>Starts synchronization for the completed navigation generation.</summary>
    private void OnChanged(object? sender, EventArgs e)
    {
        if (session.IsLoading || token.IsCancellationRequested) return;
        var generation = session.Generation;
        PendingSynchronization = UiTasks.RunAsync(() => SynchronizeAsync(generation), errors, token);
    }

    /// <summary>Reveals the current directory and invalidates only the refreshed directory and its parent.</summary>
    private async Task SynchronizeAsync(long generation)
    {
        if (session.Error is not null)
        {
            requested?.MarkSelected(false);
            requested = null;
            selected?.MarkSelected(true);
        }
        if (session.Current is not { } current || (!session.IsRefresh && ReferenceEquals(current, synchronized))) return;
        var rootPath = Path.GetPathRoot(current.Path);
        if (string.IsNullOrEmpty(rootPath)) return;
        var node = Find(Roots, rootPath);
        if (node is null)
        {
            node = CreateNode(rootPath);
            Roots.Add(node);
        }

        string path = rootPath;
        var relative = Path.GetRelativePath(rootPath, current.Path);
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            if (part == ".") break;
            path = Path.Combine(path, part);
            node.IsExpanded = true;
            bool refreshParent = session.IsRefresh && PathsMatch(path, current.Path);
            await node.LoadAsync(refreshParent);
            if (!IsCurrent(generation)) return;
            var child = Find(node.Children, path);
            if (child is null)
            {
                if (session.Error is not null)
                {
                    selected?.MarkSelected(false);
                    selected = null;
                    synchronized = null;
                    return;
                }
                child = CreateNode(path);
                node.Children.Add(child);
            }
            node = child;
        }

        if (session.IsRefresh && session.Error is null)
        {
            await node.LoadAsync(refresh: true);
            if (!IsCurrent(generation)) return;
        }

        if (!IsCurrent(generation)) return;
        var previous = selected;
        selected = node;
        synchronized = current;
        if (previous != node) previous?.MarkSelected(false);
        if (requested != node) requested?.MarkSelected(false);
        requested = null;
        node.MarkSelected(true);
    }

    /// <summary>Checks that no newer navigation has started and the tree is still active.</summary>
    private bool IsCurrent(long generation) => !token.IsCancellationRequested && session.Generation == generation;

    /// <summary>Creates a node which delegates navigation and child loading to the owning module.</summary>
    private DirectoryNode CreateNode(string path) => new(path, browser, SelectNodeAsync, token, errors);

    /// <summary>Tracks the tentative tree selection while validating its directory.</summary>
    private Task SelectNodeAsync(DirectoryNode node)
    {
        requested = node;
        return session.SelectAsync(node.FullPath!);
    }

    /// <summary>Cancels pending tree enumeration and detaches from navigation notifications.</summary>
    public void Dispose()
    {
        session.Changed -= OnChanged;
        lifetime.Cancel();
        lifetime.Dispose();
    }

    /// <summary>Finds a node using Windows path comparison rules.</summary>
    private static DirectoryNode? Find(IEnumerable<DirectoryNode> nodes, string path) =>
        nodes.FirstOrDefault(node => PathsMatch(node.FullPath, path));

    /// <summary>Compares tree paths using Windows path comparison rules.</summary>
    private static bool PathsMatch(string? first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Represents a directory whose children are requested only when expanded.</summary>
public sealed class DirectoryNode : ViewModel
{
    private readonly IDirectoryBrowser browser;
    private readonly Func<DirectoryNode, Task> select;
    private readonly IErrorPresenter? errors;
    private readonly CancellationToken token;
    private bool expanded;
    private bool selected;
    private bool loaded;
    private Task? loading;

    /// <summary>Creates a real directory node or a noninteractive placeholder.</summary>
    public DirectoryNode(string? path, IDirectoryBrowser browser, Func<DirectoryNode, Task> select,
        CancellationToken token, IErrorPresenter? errors, string? placeholder = null)
    {
        FullPath = path;
        this.browser = browser;
        this.select = select;
        this.token = token;
        this.errors = errors;
        Name = path is null ? placeholder! : Path.GetFileName(path) is { Length: > 0 } name ? name : path;
        if (path is not null) Children.Add(new(null, browser, select, token, errors, "Chargement…"));
    }

    public string? FullPath { get; }
    public string Name { get; }
    public string? ChildrenError { get; private set; }
    public bool IsDirectory => FullPath is not null;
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
            if (value && FullPath is not null) UiTasks.Start(() => select(this), errors);
        }
    }

    /// <summary>Updates the selection binding without requesting navigation.</summary>
    public void MarkSelected(bool value)
    {
        selected = value;
        Notify(nameof(IsSelected));
    }

    /// <summary>Coalesces normal loads and reruns the enumeration after an explicit invalidation.</summary>
    public async Task LoadAsync(bool refresh = false)
    {
        if (FullPath is null || token.IsCancellationRequested) return;
        if (loading is { IsCompleted: false } pending)
        {
            await pending;
            if (!refresh || token.IsCancellationRequested) return;
        }
        if (loaded && !refresh) return;
        await (loading = LoadChildrenAsync(FullPath));
    }

    /// <summary>Updates immediate children in place to preserve the containers of surviving directories.</summary>
    private async Task LoadChildrenAsync(string path)
    {
        try
        {
            var paths = await browser.ChildrenAsync(path, token);
            if (token.IsCancellationRequested) return;
            var names = paths.ToHashSet(StringComparer.Ordinal);
            for (int i = Children.Count - 1; i >= 0; i--)
            {
                if (Children[i].FullPath is not { } child || !names.Contains(child)) Children.RemoveAt(i);
            }
            var retained = Children.Select(child => child.FullPath!).ToHashSet(StringComparer.Ordinal);
            for (int i = 0; i < paths.Length; i++)
            {
                if (!retained.Contains(paths[i])) Children.Insert(i, new(paths[i], browser, select, token, errors));
            }
            loaded = true;
            ChildrenError = null;
            Notify(nameof(ChildrenError));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (DirectorySession.IsFileError(ex))
        {
            if (token.IsCancellationRequested) return;
            ChildrenError = ex.Message;
            Notify(nameof(ChildrenError));
            if (!loaded)
            {
                Children.Clear();
                Children.Add(new(null, browser, select, token, errors, "Accès impossible. Réduisez puis développez pour réessayer."));
            }
        }
    }
}
