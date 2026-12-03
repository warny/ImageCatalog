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
    private DirectoryNode? selected;
    private DirectoryNode? requested;
    private DirectorySelection? synchronized;
    private string? error;

    /// <summary>Subscribes to successful directory selection.</summary>
    public DirectoryTreeViewModel(IDirectoryBrowser browser, DirectorySession session)
    {
        this.browser = browser;
        this.session = session;
        token = lifetime.Token;
        session.Changed += OnChanged;
    }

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
        catch (Exception ex) when (DirectorySession.IsFileError(ex)) { Error = ex.Message; }
    }

    /// <summary>Expands the minimum ancestry needed to reveal the current directory.</summary>
    private async void OnChanged(object? sender, EventArgs e)
    {
        if (session.IsLoading || token.IsCancellationRequested) return;
        if (session.Error is not null)
        {
            requested?.MarkSelected(false);
            requested = null;
            selected?.MarkSelected(true);
        }
        if (session.Current is not { } current || ReferenceEquals(current, synchronized)) return;
        synchronized = current;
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
            await node.LoadAsync();
            if (token.IsCancellationRequested || !ReferenceEquals(current, session.Current)) return;
            var child = Find(node.Children, path);
            if (child is null)
            {
                child = CreateNode(path);
                node.Children.Add(child);
            }
            node = child;
        }

        var previous = selected;
        selected = node;
        if (previous != node) previous?.MarkSelected(false);
        if (requested != node) requested?.MarkSelected(false);
        requested = null;
        node.MarkSelected(true);
    }

    /// <summary>Creates a node which delegates navigation and child loading to the owning module.</summary>
    private DirectoryNode CreateNode(string path) => new(path, browser, SelectNodeAsync, token);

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
        nodes.FirstOrDefault(node => string.Equals(node.FullPath, path, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Represents a directory whose children are requested only when expanded.</summary>
public sealed class DirectoryNode : ViewModel
{
    private readonly IDirectoryBrowser browser;
    private readonly Func<DirectoryNode, Task> select;
    private readonly CancellationToken token;
    private bool expanded;
    private bool selected;
    private bool loaded;
    private Task? loading;

    /// <summary>Creates a real directory node or a noninteractive placeholder.</summary>
    public DirectoryNode(string? path, IDirectoryBrowser browser, Func<DirectoryNode, Task> select,
        CancellationToken token, string? placeholder = null)
    {
        FullPath = path;
        this.browser = browser;
        this.select = select;
        this.token = token;
        Name = path is null ? placeholder! : Path.GetFileName(path) is { Length: > 0 } name ? name : path;
        if (path is not null) Children.Add(new(null, browser, select, token, "Chargement…"));
    }

    public string? FullPath { get; }
    public string Name { get; }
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
            if (value) _ = LoadAsync();
        }
    }

    public bool IsSelected
    {
        get => selected;
        set
        {
            if (selected == value) return;
            MarkSelected(value);
            if (value && FullPath is not null) _ = select(this);
        }
    }

    /// <summary>Updates the selection binding without requesting navigation.</summary>
    public void MarkSelected(bool value)
    {
        selected = value;
        Notify(nameof(IsSelected));
    }

    /// <summary>Shares the active load across programmatic expansion and user interaction.</summary>
    public Task LoadAsync() => loaded || FullPath is null ? Task.CompletedTask :
        loading is { IsCompleted: false } ? loading : loading = LoadChildrenAsync(FullPath);

    /// <summary>Replaces the placeholder with immediate children or a recoverable error.</summary>
    private async Task LoadChildrenAsync(string path)
    {
        try
        {
            var paths = await browser.ChildrenAsync(path, token);
            if (token.IsCancellationRequested) return;
            var old = Children.Where(child => child.IsDirectory).ToDictionary(child => child.FullPath!, StringComparer.Ordinal);
            Children.Clear();
            foreach (var child in paths)
                Children.Add(old.GetValueOrDefault(child) ?? new(child, browser, select, token));
            loaded = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (DirectorySession.IsFileError(ex))
        {
            if (token.IsCancellationRequested) return;
            Children.Clear();
            Children.Add(new(null, browser, select, token, "Accès impossible. Réduisez puis développez pour réessayer."));
        }
    }
}
