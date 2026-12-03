using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Autocomplete;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Discovery;

namespace ImageCatalog.Wpf.Tests;

/// <summary>Exercises cancellation and resource evidence without Windows or an SMB server.</summary>
internal static partial class Program
{
    /// <summary>Checks virtual destinations, delayed physical responses, and live autocomplete updates.</summary>
    private static async Task CheckVirtualNavigationAsync()
    {
        string local = Path.GetTempPath();
        const string share = @"\\LENT\Photos";
        var slow = new TaskCompletionSource<DirectorySelection>();
        CancellationToken physicalToken = default;
        var scans = new List<string>();
        var browser = new BrowserStub((path, token) =>
        {
            scans.Add(path);
            if (path == share) { physicalToken = token; return slow.Task; }
            return Task.FromResult(new DirectorySelection(path, ["local.jpg"]));
        }, parent => Task.FromResult(parent.TrimEnd('\\') switch
        {
            @"\\PORTABLE\Photos" => [@"\\PORTABLE\Photos\2026"],
            @"\\PORTABLE\Photos\2026" => [@"\\PORTABLE\Photos\2026\Juin"],
            _ => Array.Empty<string>()
        }));
        var enumerations = new List<string>();
        var network = new NetworkLocations(new ShareStub((server, _) =>
        {
            enumerations.Add(server);
            return Task.FromResult<IReadOnlyList<string>>(["Photos", "Archives"]);
        }));
        using var session = new DirectorySession(browser);
        using var tree = new DirectoryTreeViewModel(browser, session, network: network);
        var autocomplete = new DirectoryAutocompleteViewModel(new DirectorySuggestionProvider(browser, network), TimeSpan.Zero);
        using var path = new DirectoryPathViewModel(session, new FixedPicker(null), autocomplete, network);
        await session.SelectAsync(local);
        await tree.PendingSynchronization;
        var pending = session.SelectAsync(share);
        path.Text = @"\\NAS";
        await path.Validate.ExecuteAsync();
        await tree.PendingSynchronization;
        Assert(physicalToken.IsCancellationRequested && tree.NetworkRoot.IsExpanded &&
            tree.SelectedNode is { Name: "NAS", Kind: DirectoryNodeKind.Server } server &&
            server.Children.Select(node => node.Name).SequenceEqual(["Archives", "Photos"]),
            "A typed server opens its shares and invalidates the previous physical scan");
        slow.SetResult(new(share, ["stale.jpg"]));
        await pending;
        Assert(session.Current?.Path == local && tree.SelectedNode?.Name == "NAS" && scans.SequenceEqual([local, share]),
            "Late physical results cannot replace the last valid directory or the selected server");

        network.Remember("PC", ServerOrigin.WNet);
        path.Text = @"\\P";
        await autocomplete.SearchAsync(path.Text);
        network.Remember("PORTABLE", ServerOrigin.Shell);
        Assert(autocomplete.Suggestions.Select(item => item.Name).SequenceEqual(["PC", "PORTABLE"]) &&
            enumerations.SequenceEqual(["NAS"]), "New computers update an active hostname search without querying shares");
        autocomplete.Move(1);
        await path.Validate.ExecuteAsync();
        await tree.PendingSynchronization;
        Assert(tree.SelectedNode?.Name == "PC" && !autocomplete.IsOpen && enumerations.SequenceEqual(["NAS", "PC"]),
            "Enter on a server suggestion navigates without a second completion lookup");

        path.Text = @"\\P";
        await autocomplete.SearchAsync(path.Text);
        autocomplete.Move(2);
        // Select PORTABLE independently of the current list order.
        path.Complete(autocomplete.Suggestions.Single(item => item.Name == "PORTABLE"));
        await WaitForCompletionAsync(autocomplete);
        Assert(autocomplete.Suggestions.Select(item => item.Name).SequenceEqual(["Archives", "Photos"]) &&
            tree.SelectedNode?.Name == "PC", "Tab or click proposes shares without committing a virtual navigation");
        path.Complete(autocomplete.Suggestions.Single(item => item.Name == "Photos"));
        await WaitForCompletionAsync(autocomplete);
        Assert(autocomplete.Suggestions.Single().Name == "2026" && session.Current?.Path == local,
            "Completing a share proposes its folders without changing the last physical selection");
        path.Complete(autocomplete.Suggestions.Single());
        await WaitForCompletionAsync(autocomplete);
        Assert(autocomplete.Suggestions.Single().Name == "Juin" && session.Current?.Path == local,
            "Completing a subdirectory proposes the next level");

        path.Text = @"\\P";
        await autocomplete.SearchAsync(path.Text);
        autocomplete.Close();
        network.Remember("PC-LATE", ServerOrigin.WNet);
        Assert(!autocomplete.IsOpen && !autocomplete.HasPendingSearch, "Discovery cannot reopen a dismissed popup");
    }

    /// <summary>Waits for the worker result without assuming a scheduling delay.</summary>
    private static async Task WaitForCompletionAsync(DirectoryAutocompleteViewModel autocomplete)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (autocomplete.HasPendingSearch) await Task.Delay(10, limit.Token);
    }

    /// <summary>Simulates both a detached child and a refresh that supersedes a blocked node listing.</summary>
    private static async Task CheckNodeInvalidationAsync()
    {
        const string root = @"\\NAS\Photos";
        const string removed = root + @"\Removed";
        const string kept = root + @"\Kept";
        var orphaned = new TaskCompletionSource<string[]>();
        var outdated = new TaskCompletionSource<string[]>();
        var latest = new TaskCompletionSource<string[]>();
        bool remove = false;
        int reads = 0;
        var browser = new BrowserStub((path, _) => Task.FromResult(new DirectorySelection(path, [])), path =>
        {
            if (path == root) return Task.FromResult(remove ? new[] { kept } : [kept, removed]);
            if (path == removed) return orphaned.Task;
            return ++reads == 1 ? outdated.Task : latest.Task;
        });
        using var session = new DirectorySession(browser);
        using var tree = new DirectoryTreeViewModel(browser, session);
        await session.SelectAsync(root);
        await tree.PendingSynchronization;
        var parent = tree.SelectedNode!;
        await parent.LoadAsync();
        var orphan = parent.Children.Single(child => child.FullPath == removed);
        var survivor = parent.Children.Single(child => child.FullPath == kept);
        var pendingOrphan = orphan.LoadAsync();
        var pendingSurvivor = survivor.LoadAsync();
        var refresh = survivor.LoadAsync(refresh: true);
        remove = true;
        await parent.LoadAsync(refresh: true);
        orphaned.SetResult([removed + @"\Late"]);
        await pendingOrphan;
        Assert(!orphan.IsAttached && orphan.Children.All(child => child.FullPath is null) &&
            ReferenceEquals(parent.Children.Single(), survivor), "A detached node drops its late response and leaves surviving identity intact");
        outdated.SetResult([kept + @"\Old"]);
        Assert(survivor.Children.All(child => child.FullPath is null), "A superseded listing cannot briefly publish stale children");
        latest.SetResult([kept + @"\New"]);
        await Task.WhenAll(pendingSurvivor, refresh);
        Assert(survivor.Children.Single().Name == "New" && reads == 2, "A queued refresh applies only the latest listing");
    }

    /// <summary>Separates listing evidence from historical discovery and observed access errors.</summary>
    private static async Task CheckNetworkStateAsync()
    {
        bool fail = false;
        var network = new NetworkLocations(new ShareStub((_, _) => fail
            ? Task.FromException<IReadOnlyList<string>>(new IOException("Unavailable"))
            : Task.FromResult<IReadOnlyList<string>>(["Current"])));
        var source = new object();
        network.Remember("NAS", ServerOrigin.Shell);
        network.CompleteDiscovery(source, ["NAS"]);
        Assert(network.State("nas").InLatestListing, "A successful provider confirms current membership");
        network.CompleteDiscovery(source, []);
        Assert(network.Computers().Single().Name == "NAS" && network.State("NAS") == new NetworkResourceState(false, false),
            "Absence from a new discovery preserves the machine without implying access failed");

        UncPath.TryParse(@"\\NAS\Visited", out var path);
        network.Visit(path);
        await network.SharesAsync("NAS", refresh: true, default);
        Assert(network.State("NAS", "Current").InLatestListing && !network.State("NAS", "Visited").InLatestListing,
            "Visible and previously visited shares have distinct listing evidence");
        fail = true;
        network.ObserveAccess(path, failed: true);
        var shares = await network.SharesAsync("NAS", refresh: true, default);
        Assert(shares.Contains("Visited") && network.State("NAS").LastAccessFailed &&
            network.State("NAS", "Visited").LastAccessFailed && network.State("NAS", "Current").InLatestListing,
            "Access failures remain distinct from the last successful listing");
    }

    /// <summary>Checks that canceled, noninterruptible operations still occupy their own lanes.</summary>
    private static async Task CheckDirectoryIoLanesAsync()
    {
        var lanes = new DirectoryIoLanes(path => path.StartsWith("remote", StringComparison.Ordinal), 1, 1);
        using var blocked = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        using var stop = new CancellationTokenSource();
        var old = lanes.RunAsync("remote", () => { entered.Set(); blocked.Wait(); return 1; }, stop.Token);
        try
        {
            Assert(entered.Wait(TimeSpan.FromSeconds(5)), "Remote operation started");
            stop.Cancel();
            var queued = lanes.RunAsync("remote", () => 2, default);
            Assert(await lanes.RunAsync("local", () => 3, default).WaitAsync(TimeSpan.FromSeconds(5)) == 3 &&
                !queued.IsCompleted, "Local IO stays usable while a canceled remote call still owns its slot");
            blocked.Set();
            Assert(await old == 1 && await queued == 2, "The slot is released only after the blocking call returns");
        }
        finally { blocked.Set(); }
    }
}
