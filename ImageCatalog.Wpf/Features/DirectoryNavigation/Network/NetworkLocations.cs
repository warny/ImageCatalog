using System.Diagnostics;
using System.IO;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation.Network;

/// <summary>Identifies where the application learned a server name.</summary>
[Flags]
public enum ServerOrigin { Known = 1, Visited = 2, Shell = 4, WNet = 8 }

/// <summary>Represents a computer and the sources that have reported it.</summary>
public sealed record NetworkComputer(string Name, ServerOrigin Origin);

/// <summary>Describes listing evidence independently from the outcome of an actual access attempt.</summary>
public sealed record NetworkResourceState(bool InLatestListing, bool LastAccessFailed);

/// <summary>Enumerates disk shares on an explicitly requested server.</summary>
public interface INetworkShareProvider
{
    /// <summary>Lists visible file shares without opening their contents.</summary>
    Task<IReadOnlyList<string>> ListAsync(string server, CancellationToken token);
}

/// <summary>Provides lookups and in-session memory shared by autocomplete and the tree.</summary>
public sealed class NetworkLocations(INetworkShareProvider provider)
{
    private readonly Dictionary<string, NetworkComputer> computers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> knownShares = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> listingGenerations = new(StringComparer.OrdinalIgnoreCase);
    private long listingGeneration;
    private readonly Dictionary<string, string[]> listedShares = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim slots = new(2);
    private readonly Dictionary<object, HashSet<string>> lastDiscoveries = [];
    private readonly Dictionary<string, string> listingFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> accessFailures = new(StringComparer.OrdinalIgnoreCase);

    public event Action<NetworkComputer>? ComputerKnown;

    /// <summary>Returns a thread-safe snapshot of known servers.</summary>
    public NetworkComputer[] Computers()
    {
        lock (computers) return computers.Values.OrderBy(computer => computer.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Adds provenance to a server, using the existing spelling when available.</summary>
    public NetworkComputer Remember(string server, ServerOrigin origin)
    {
        NetworkComputer result;
        lock (computers)
        {
            var existing = computers.GetValueOrDefault(server);
            result = new(existing?.Name ?? server, (existing?.Origin ?? 0) | origin);
            if (existing == result) return result;
            computers[server] = result;
        }
        ComputerKnown?.Invoke(result);
        return result;
    }

    /// <summary>Records the most recent successful discovery for one provider and notifies changed computers.</summary>
    public void CompleteDiscovery(object source, IEnumerable<string> names)
    {
        NetworkComputer[] changed;
        lock (computers)
        {
            var next = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var prior = lastDiscoveries.GetValueOrDefault(source) ?? new(StringComparer.OrdinalIgnoreCase);
            lastDiscoveries[source] = next;
            changed = prior.Concat(next).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(name => prior.Contains(name) != next.Contains(name) && computers.ContainsKey(name))
                .Select(name => computers[name]).ToArray();
        }
        foreach (var computer in changed) ComputerKnown?.Invoke(computer);
    }

    /// <summary>Returns the last confirmed listing and last access result for a known resource.</summary>
    public NetworkResourceState State(string server, string? share = null)
    {
        lock (computers)
        {
            if (share is null)
                return new(lastDiscoveries.Values.Any(names => names.Contains(server)), listingFailures.ContainsKey(server));
            return new(listedShares.TryGetValue(server, out var names) && names.Contains(share, StringComparer.OrdinalIgnoreCase),
                accessFailures.Contains(server + "\\" + share));
        }
    }

    /// <summary>Returns the last share listing error even when known shares were usable as fallback.</summary>
    public string? LastListingError(string server)
    {
        lock (computers) return listingFailures.GetValueOrDefault(server);
    }

    /// <summary>Records the result of a real share access rather than probing the network.</summary>
    public void ObserveAccess(UncPath path, bool failed)
    {
        if (path.Share is not { } share) return;
        lock (computers)
        {
            string key = path.Server + "\\" + share;
            if (!knownShares.TryGetValue(path.Server, out var names))
                knownShares.Add(path.Server, names = new(StringComparer.OrdinalIgnoreCase));
            names.Add(share);
            if (failed) accessFailures.Add(key);
            else accessFailures.Remove(key);
        }
    }

    /// <summary>Remembers a share successfully opened during this session.</summary>
    public void Visit(UncPath path)
    {
        if (path.Share is null) return;
        Remember(path.Server, ServerOrigin.Visited);
        ObserveAccess(path, failed: false);
    }

    /// <summary>Lists disk shares and retains known shares if a provider is unavailable.</summary>
    public async Task<string[]> SharesAsync(string server, bool refresh, CancellationToken token)
    {
        await slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            long generation = 0;
            lock (computers)
            {
                if (refresh || !listedShares.ContainsKey(server))
                    listingGenerations[server] = generation = ++listingGeneration;
            }
            if (generation != 0)
            {
                try
                {
                    var found = await provider.ListAsync(server, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    lock (computers)
                    {
                        if (listingGenerations[server] == generation)
                        {
                            listedShares[server] = found.ToArray();
                            listingFailures.Remove(server);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    Trace.TraceWarning(ex.ToString());
                    token.ThrowIfCancellationRequested();
                    lock (computers)
                    {
                        if (listingGenerations[server] == generation) listingFailures[server] = ex.Message;
                        if (!knownShares.ContainsKey(server) && !listedShares.ContainsKey(server)) throw;
                    }
                }
            }

            lock (computers)
                return (listedShares.GetValueOrDefault(server) ?? []).Concat(
                        (IEnumerable<string>?)knownShares.GetValueOrDefault(server) ?? [])
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        finally { slots.Release(); }
    }
}

/// <summary>Provides an empty share list to hosts without a native network browser.</summary>
internal sealed class EmptyNetworkShares : INetworkShareProvider
{
    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListAsync(string server, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<string>>([]);
}
