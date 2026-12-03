using System.Runtime.CompilerServices;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Autocomplete;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Discovery;

namespace ImageCatalog.Wpf.Tests;

/// <summary>Tests the portable navigation and discovery state machines with controlled providers.</summary>
internal static partial class Program
{
    /// <summary>Verifies prefix filtering, suggestion acceptance, and the separation between navigation and analysis.</summary>
    private static async Task CheckAddressCompletionAsync()
    {
        const string parent = @"D:\Photos\";
        const string vacation = @"D:\Photos\Vacances été";
        const string valley = @"D:\Photos\Val de Loire";
        var browsed = new List<string>();
        var browser = new BrowserStub((path, _) =>
        {
            browsed.Add(path);
            return Task.FromResult(new DirectorySelection(path.TrimEnd('\\'), ["image.jpg"]));
        }, path => path == parent ? Task.FromResult(new[] { valley, vacation, @"D:\Photos\Été" }) :
            Task.FromException<string[]>(new IOException("Dossier inaccessible")), [@"D:\"]);
        var network = new NetworkLocations(new ShareStub((_, _) => Task.FromResult<IReadOnlyList<string>>(["Photos", "Archives"])));
        network.Remember("PC-BUREAU", ServerOrigin.Shell);
        var provider = new DirectorySuggestionProvider(browser, network, limit: 2);
        var partial = await provider.SuggestAsync(parent + "vA", default);
        Assert(partial.Select(item => item.Path).SequenceEqual([vacation, valley]), "Case-insensitive prefix preserves spaces and Unicode");
        Assert((await provider.SuggestAsync(parent, default)).Count == 2, "Trailing separator suggests children with a bounded result");
        Assert((await provider.SuggestAsync(parent + "zz", default)).Count == 0, "Empty query result is valid");
        Assert((await provider.SuggestAsync(@"\\pc", default)).Single() is { IsServer: true, Path: @"\\PC-BUREAU" },
            "UNC server completion uses the existing discovery catalogue");
        Assert((await provider.SuggestAsync(@"\\NAS\ph", default)).Single().Path == @"\\NAS\Photos",
            "UNC share completion uses the share provider");
        Assert((await provider.SuggestAsync("d:", default)).Single().Path == @"D:\", "Local and mounted drive roots can be completed");

        using var session = new DirectorySession(browser);
        var runner = new BlockingRunner();
        using var analysis = new AnalysisViewModel(session, () => new(), () => "", runner);
        using var autocomplete = new DirectoryAutocompleteViewModel(provider, TimeSpan.Zero);
        using var path = new DirectoryPathViewModel(session, new FixedPicker(valley), autocomplete, network);
        path.Text = parent + "va";
        await autocomplete.SearchAsync(path.Text);
        Assert(session.Current is null && browsed.Count == 0, "Typing and looking up suggestions do not navigate");
        autocomplete.Move(1);
        path.Complete(autocomplete.Selected!);
        Assert(path.Text == vacation + "\\" && session.Current is null, "Completion inserts a path for deeper typing without navigation");
        path.Text = parent + "va";
        await autocomplete.SearchAsync(path.Text);
        autocomplete.Move(1);
        await path.Validate.ExecuteAsync();
        Assert(session.Current?.Path == vacation && session.Current.Files.Count == 1, "Validation commits the highlighted suggestion");

        await path.Browse.ExecuteAsync();
        await path.Reload.ExecuteAsync();
        await autocomplete.SearchAsync(@"D:\Inaccessible\");
        Assert(session.Current?.Path == valley && !autocomplete.IsOpen && browsed.Count == 3 && runner.Request is null,
            "Browsing, refreshing and failed completion cannot start analysis or clear the last selected directory");
        path.Text = @"\\NOUVEAU\";
        await path.Validate.ExecuteAsync();
        Assert(network.Computers().Any(item => item.Name == "NOUVEAU") && browsed.Count == 3,
            "A manually entered server is recorded without scanning it as a directory");
    }

    /// <summary>Simulates two overlapping searches returning in reverse order and verifies cancellation.</summary>
    private static async Task CheckAutocompleteRacesAsync()
    {
        var old = new TaskCompletionSource<IReadOnlyList<DirectorySuggestion>>();
        var recent = new TaskCompletionSource<IReadOnlyList<DirectorySuggestion>>();
        CancellationToken previous = default;
        var provider = new SuggestionStub((text, token) =>
        {
            if (text == "new") return recent.Task;
            previous = token;
            return old.Task;
        });
        using var autocomplete = new DirectoryAutocompleteViewModel(provider, TimeSpan.Zero);
        var first = autocomplete.SearchAsync("old");
        var second = autocomplete.SearchAsync("new");
        Assert(previous.IsCancellationRequested, "Superseded completion is canceled even when the provider ignores it");
        recent.SetResult([new("New", "New")]);
        await second;
        old.SetResult([new("Old", "Old")]);
        await first;
        Assert(autocomplete.Suggestions.Single().Name == "New", "Late completion cannot replace newer suggestions");
        autocomplete.Close();
        Assert(!autocomplete.IsOpen && autocomplete.Selected is null, "Dismissal clears keyboard selection and suggestions");
    }

    /// <summary>Verifies UNC hierarchy, targeted refresh, failure fallback and navigation without recognition.</summary>
    private static async Task CheckNetworkTreeAsync()
    {
        const string share = @"\\NAS\Photos";
        const string deeper = @"\\NAS\Photos\2026\Vacances";
        Assert(UncPath.TryParse(deeper + "\\", out var unc) && unc.Server == "NAS" && unc.Share == "Photos" &&
            unc.Directories.SequenceEqual(["2026", "Vacances"]), "UNC parser separates server, share, and subdirectories on every host");
        Assert(UncPath.TryParse(@"\\192.168.1.1\Photos", out _) && !UncPath.TryParse(@"\\?\UNC\NAS\Photos", out _),
            "UNC supports IP-based paths without interpreting device paths as servers");

        var sharedLists = new List<string>();
        bool refreshed = false;
        var network = new NetworkLocations(new ShareStub((server, _) =>
        {
            sharedLists.Add(server);
            return server.Equals("Autre", StringComparison.OrdinalIgnoreCase)
                ? Task.FromException<IReadOnlyList<string>>(new UnauthorizedAccessException("Refusé"))
                : Task.FromResult<IReadOnlyList<string>>(refreshed ? ["Photos", "Documents", "Nouveau"] : ["Photos", "Documents", "Ancien"]);
        }));
        var scanPaths = new List<string>();
        var childrenPaths = new List<string>();
        const string delayedShare = @"\\ATTENTE\Images";
        var delayedChildren = new TaskCompletionSource<string[]>();
        var browser = new BrowserStub((path, _) =>
        {
            scanPaths.Add(path);
            return Task.FromResult(new DirectorySelection(path.TrimEnd('\\'), ["photo.jpg"]));
        }, path =>
        {
            childrenPaths.Add(path);
            if (path == delayedShare) return delayedChildren.Task;
            return Task.FromResult(path == share ? new[] { share + @"\2026" } :
                path == share + @"\2026" ? [deeper] : []);
        }, [@"C:\"]);
        using var session = new DirectorySession(browser);
        var runner = new BlockingRunner();
        using var analysis = new AnalysisViewModel(session, () => new(), () => "", runner);
        using var tree = new DirectoryTreeViewModel(browser, session, network: network);
        await tree.InitializeAsync();

        network.Remember("NAS", ServerOrigin.Shell);
        var server = tree.NetworkRoot.Children.Single();
        Assert(server.Kind == DirectoryNodeKind.Server && sharedLists.Count == 0, "Discovering a server does not list its shares");
        server.IsSelected = true;
        await server.LoadAsync();
        Assert(scanPaths.Count == 0 && server.Children.Any(node => node.Name == "Documents"), "Selecting a server expands shares without scanning images");
        await session.SelectAsync(deeper);
        await tree.PendingSynchronization;
        var photoShare = server.Children.Single(node => node.Name == "Photos");
        var selected = photoShare.Children.Single().Children.Single();
        Assert(photoShare.Kind == DirectoryNodeKind.Share && selected.FullPath == deeper && selected.IsSelected,
            "A deep UNC path is selected under server, share, and folders");

        var documents = server.Children.Single(node => node.Name == "Documents");
        documents.IsSelected = true;
        await tree.PendingSynchronization;
        Assert(session.Current?.Path == @"\\NAS\Documents", "A sibling share opens from the tree");
        refreshed = true;
        childrenPaths.Clear();
        await session.RefreshAsync();
        await tree.PendingSynchronization;
        Assert(server.Children.All(node => node.Name != "Ancien") && server.Children.Any(node => node.Name == "Nouveau") &&
            ReferenceEquals(documents, server.Children.Single(node => node.Name == "Documents")) &&
            childrenPaths.SequenceEqual([@"\\NAS\Documents"]), "Refresh removes absent unvisited shares and reloads only the active folder");

        await session.SelectAsync(@"\\autre\Secret");
        await tree.PendingSynchronization;
        var other = tree.NetworkRoot.Children.Single(node => node.Name == "autre");
        await other.LoadAsync();
        Assert(other.Children.Single(node => node.Kind == DirectoryNodeKind.Share).IsSelected,
            "A visited share remains available despite denied share enumeration");
        var known = await new DirectorySuggestionProvider(browser, network).SuggestAsync(@"\\AUTRE\se", default);
        Assert(known.Single().Name == "Secret", "Known reachable shares are suggested even when listing is denied");
        await session.SelectAsync(@"\\nas\photos\");
        await tree.PendingSynchronization;
        Assert(tree.NetworkRoot.Children.Count == 2 && ReferenceEquals(server, tree.NetworkRoot.Children.Single(node => node.Name == "NAS")) &&
            ReferenceEquals(photoShare, server.Children.Single(node => node.Name == "Photos")) && photoShare.IsSelected &&
            runner.Request is null, "UNC normalization keeps nodes and visited servers without triggering analysis");
        await session.SelectAsync(delayedShare + @"\Voyage");
        var stale = tree.PendingSynchronization;
        await session.SelectAsync(share);
        await tree.PendingSynchronization;
        delayedChildren.SetResult([delayedShare + @"\Voyage"]);
        await stale;
        Assert(session.Current?.Path == share && photoShare.IsSelected,
            "An old network enumeration cannot select a folder after switching servers");

    }

    /// <summary>Verifies progressive publication, provider isolation and invalidation of late discovery events.</summary>
    private static async Task CheckDiscoveryAsync()
    {
        var allowLate = new TaskCompletionSource();
        var cleanup = new TaskCompletionSource();
        var catalogue = new NetworkLocations(new EmptyNetworkShares());
        catalogue.Remember("MANUEL", ServerOrigin.Visited);
        var slow = new DiscoveryStub(async (publish, call) =>
        {
            if (call != 1) { await publish(new("NOUVEAU", ServerOrigin.Shell)); return; }
            await publish(new("NAS", ServerOrigin.Shell));
            try { await allowLate.Task; await publish(new("PÉRIMÉ", ServerOrigin.Shell)); }
            finally { cleanup.TrySetResult(); }
        });
        var healthy = new DiscoveryStub(async (publish, call) =>
        {
            await publish(new("nas", ServerOrigin.WNet));
            await publish(new("BUREAU", ServerOrigin.WNet));
            if (call > 1) await publish(new("BUREAU-2", ServerOrigin.WNet));
        });
        var failed = new DiscoveryStub((_, _) => Task.FromException(new IOException("fournisseur indisponible")));
        using var discovery = new NetworkDiscoverySession(catalogue, slow, healthy, failed);
        var browser = new BrowserStub((path, _) => Task.FromResult(new DirectorySelection(path, [])), _ => Task.FromResult(Array.Empty<string>()));
        using var session = new DirectorySession(browser);
        using var tree = new DirectoryTreeViewModel(browser, session, network: catalogue, discovery: discovery);
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        catalogue.ComputerKnown += computer => { if (computer.Name == "BUREAU") publish.TrySetResult(); };
        tree.NetworkRoot.IsExpanded = true;
        await publish.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(discovery.IsDiscovering && catalogue.Computers().Single(item => item.Name == "NAS").Origin ==
            (ServerOrigin.Shell | ServerOrigin.WNet), "Providers publish progressively and merge case-insensitive provenance");
        var retained = tree.NetworkRoot.Children.Single(item => item.Name == "NAS");
        retained.MarkSelected(true);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        discovery.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(NetworkDiscoverySession.IsDiscovering) && !discovery.IsDiscovering &&
                catalogue.Computers().Any(item => item.Name == "NOUVEAU")) settled.TrySetResult();
        };
        tree.CancelNetwork.Execute(null);
        Assert(!discovery.IsDiscovering && discovery.Status?.Contains("encore en cours", StringComparison.Ordinal) == true &&
            !cleanup.Task.IsCompleted, "Cancellation is visible while the old provider still owns its slot");
        var independent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        catalogue.ComputerKnown += computer => { if (computer.Name == "BUREAU-2") independent.TrySetResult(); };
        tree.RefreshNetwork.Execute(null);
        await independent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(discovery.Status?.Contains("ancien appel", StringComparison.Ordinal) == true && !cleanup.Task.IsCompleted,
            "An independent source publishes during a refresh blocked by another provider");
        allowLate.SetResult();
        await cleanup.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(!catalogue.Computers().Any(item => item.Name == "PÉRIMÉ") && catalogue.Computers().Any(item => item.Name == "MANUEL"),
            "Refreshing invalidates a late notification without removing manually known computers");
        Assert(ReferenceEquals(retained, tree.NetworkRoot.Children.Single(item => item.Name == "NAS")) && retained.IsSelected &&
            discovery.Status?.Contains("partielle", StringComparison.Ordinal) == true,
            "A failed provider leaves the refreshed tree and existing selection intact");
    }

    /// <summary>Checks that a late SMB listing cannot replace a newer listing even if its call could not be interrupted.</summary>
    private static async Task CheckConcurrentSharesAsync()
    {
        var older = new TaskCompletionSource<IReadOnlyList<string>>();
        var newer = new TaskCompletionSource<IReadOnlyList<string>>();
        int calls = 0;
        var network = new NetworkLocations(new ShareStub((_, _) => ++calls == 1 ? older.Task : newer.Task));
        var oldResult = network.SharesAsync("NAS", refresh: true, default);
        var newResult = network.SharesAsync("nas", refresh: true, default);
        newer.SetResult(["Nouveau"]);
        Assert((await newResult).SequenceEqual(["Nouveau"]), "A newer share refresh publishes its result");
        older.SetResult(["Périmé"]);
        Assert((await oldResult).SequenceEqual(["Nouveau"]) &&
            (await network.SharesAsync("Nas", refresh: false, default)).SequenceEqual(["Nouveau"]),
            "A late response cannot overwrite the case-insensitive share cache");
    }

    /// <summary>Supplies a deterministic folder-picker answer.</summary>
    private sealed class FixedPicker(string? path) : IFolderPicker
    {
        /// <inheritdoc />
        public string? Pick(string? initialPath) => path;
    }

    /// <summary>Injects controlled share enumeration.</summary>
    private sealed class ShareStub(Func<string, CancellationToken, Task<IReadOnlyList<string>>> list) : INetworkShareProvider
    {
        /// <inheritdoc />
        public Task<IReadOnlyList<string>> ListAsync(string server, CancellationToken token) => list(server, token);
    }

    /// <summary>Injects controlled completion responses.</summary>
    private sealed class SuggestionStub(Func<string, CancellationToken, Task<IReadOnlyList<DirectorySuggestion>>> suggest)
        : IDirectorySuggestionProvider
    {
        /// <inheritdoc />
        public Task<IReadOnlyList<DirectorySuggestion>> SuggestAsync(string text, CancellationToken token) => suggest(text, token);
    }

    /// <summary>Streams simulated provider output and can return results after cancellation.</summary>
    private sealed class DiscoveryStub(Func<Func<NetworkComputer, Task>, int, Task> produce) : INetworkDiscoveryProvider
    {
        private int calls;

        /// <inheritdoc />
        public async IAsyncEnumerable<NetworkComputer> DiscoverAsync([EnumeratorCancellation] CancellationToken token)
        {
            var queue = System.Threading.Channels.Channel.CreateUnbounded<NetworkComputer>();
            var worker = ProduceAsync(queue.Writer, ++calls);
            await foreach (var item in queue.Reader.ReadAllAsync()) yield return item;
            await worker;
        }

        /// <summary>Completes the stream and releases the simulated resources even after an error.</summary>
        private async Task ProduceAsync(System.Threading.Channels.ChannelWriter<NetworkComputer> writer, int call)
        {
            try { await produce(item => writer.WriteAsync(item).AsTask(), call); }
            finally { writer.TryComplete(); }
        }
    }
}
