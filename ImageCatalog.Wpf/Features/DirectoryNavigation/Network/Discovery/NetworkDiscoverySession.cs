using System.Diagnostics;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Discovery;

/// <summary>Streams computers from one native or simulated discovery source.</summary>
public interface INetworkDiscoveryProvider
{
    /// <summary>Produces computers as the provider makes them available.</summary>
    IAsyncEnumerable<NetworkComputer> DiscoverAsync(CancellationToken token);
}

/// <summary>Consolidates concurrent sources and rejects all notifications from superseded sessions.</summary>
public sealed class NetworkDiscoverySession : ViewModel, IDisposable
{
    private readonly NetworkLocations network;
    private readonly (INetworkDiscoveryProvider Provider, SemaphoreSlim Gate)[] sources;
    private CancellationTokenSource? active;
    private long generation;
    private bool disposed;

    /// <summary>Captures the providers and allocates one operation slot for each.</summary>
    public NetworkDiscoverySession(NetworkLocations network, params IEnumerable<INetworkDiscoveryProvider> providers)
    {
        this.network = network;
        sources = providers.Select(provider => (provider, new SemaphoreSlim(1))).ToArray();
    }

    public bool IsDiscovering => active is not null;
    public string? Status { get; private set; }

    /// <summary>Starts a discovery on the calling UI context and retains all previously known nodes.</summary>
    public async Task RefreshAsync()
    {
        if (disposed) return;
        Cancel();
        using var request = new CancellationTokenSource();
        active = request;
        long current = generation;
        Update("Recherche d’ordinateurs…");
        try
        {
            var results = await Task.WhenAll(sources.Select(source => ConsumeAsync(source.Provider, source.Gate, current, request.Token)));
            if (current != generation) return;
            active = null;
            Update(results.Any(ok => !ok)
                ? "Découverte partielle. Les chemins UNC restent utilisables."
                : results.Length > 0 && network.Computers().Length == 0 ? "Aucun ordinateur signalé par Windows." : null);
        }
        finally
        {
            if (ReferenceEquals(active, request))
            {
                active = null;
                Update(null);
            }
        }
    }

    /// <summary>Suppresses further updates from the current generation immediately.</summary>
    public void Cancel()
    {
        generation++;
        var previous = active;
        active = null;
        previous?.Cancel();
        Update(null);
    }

    /// <summary>Invalidates callbacks and prevents any further discovery.</summary>
    public void Dispose()
    {
        disposed = true;
        Cancel();
    }

    /// <summary>Isolates one provider's failures and publishes computers while its enumeration is running.</summary>
    private async Task<bool> ConsumeAsync(INetworkDiscoveryProvider provider, SemaphoreSlim gate, long current, CancellationToken token)
    {
        try
        {
            await gate.WaitAsync(token);
            try
            {
                await foreach (var computer in provider.DiscoverAsync(token))
                {
                    if (current != generation || token.IsCancellationRequested) break;
                    if (UncPath.TryParse(@"\\" + computer.Name, out var parsed) &&
                        parsed is { Server.Length: > 0, Share: null })
                        network.Remember(parsed.Server, computer.Origin);
                }
            }
            finally { gate.Release(); }
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return true; }
        catch (Exception ex)
        {
            Trace.TraceWarning(ex.ToString());
            return false;
        }
    }

    /// <summary>Publishes the loading state and the latest discovery status.</summary>
    private void Update(string? status)
    {
        Status = status;
        Notify(nameof(Status));
        Notify(nameof(IsDiscovering));
    }
}
