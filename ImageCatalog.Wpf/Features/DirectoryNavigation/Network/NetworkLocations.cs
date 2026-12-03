using System.Diagnostics;
using System.IO;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation.Network;

/// <summary>Identifies where the application learned a server name.</summary>
[Flags]
public enum ServerOrigin { Known = 1, Visited = 2, Shell = 4, WNet = 8 }

/// <summary>Represents a computer and the sources that have reported it.</summary>
public sealed record NetworkComputer(string Name, ServerOrigin Origin);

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
    private readonly Dictionary<string, HashSet<string>> visitedShares = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> listingGenerations = new(StringComparer.OrdinalIgnoreCase);
    private long listingGeneration;
    private readonly Dictionary<string, string[]> listedShares = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim slots = new(2);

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

    /// <summary>Remembers a share successfully opened during this session.</summary>
    public void Visit(UncPath path)
    {
        if (path.Share is not { } share) return;
        Remember(path.Server, ServerOrigin.Visited);
        lock (computers)
        {
            if (!visitedShares.TryGetValue(path.Server, out var names))
                visitedShares.Add(path.Server, names = new(StringComparer.OrdinalIgnoreCase));
            names.Add(share);
        }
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
                        if (listingGenerations[server] == generation) listedShares[server] = found.ToArray();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    Trace.TraceWarning(ex.ToString());
                    lock (computers)
                        if (!visitedShares.ContainsKey(server) && !listedShares.ContainsKey(server)) throw;
                }
            }

            lock (computers)
                return (listedShares.GetValueOrDefault(server) ?? []).Concat(
                        (IEnumerable<string>?)visitedShares.GetValueOrDefault(server) ?? [])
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
