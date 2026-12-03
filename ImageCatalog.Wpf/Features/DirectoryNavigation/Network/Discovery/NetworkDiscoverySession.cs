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
    private bool cancelled;

    /// <summary>Captures the providers and allocates one operation slot for each.</summary>
    public NetworkDiscoverySession(NetworkLocations network, params IEnumerable<INetworkDiscoveryProvider> providers)
    {
        this.network = network;
        sources = providers.Select(provider => (provider, new SemaphoreSlim(1))).ToArray();
    }

    public bool IsDiscovering => active is not null;
    public string? Status { get; private set; }

    /// <summary>Starts a discovery on the UI context and retains all previously known nodes.</summary>
    public async Task RefreshAsync()
    {
        if (disposed) return;
        long current = ++generation;
        active?.Cancel();
        using var request = new CancellationTokenSource();
        active = request;
        cancelled = false;
        var states = sources.Select(source => source.Gate.CurrentCount == 0
            ? ProviderState.BusyWithPreviousRequest : ProviderState.Running).ToArray();
        ShowProgress(states);
        try
        {
            await Task.WhenAll(sources.Select((source, index) => ConsumeAsync(source.Provider, source.Gate,
                current, request.Token, states, index)));
        }
        finally
        {
            if (ReferenceEquals(active, request))
            {
                active = null;
                int failures = states.Count(state => state == ProviderState.Unavailable);
                Update(failures > 0 && failures == states.Length ? "Fournisseurs réseau indisponibles." :
                    failures > 0 ? "Découverte partielle. Les chemins UNC restent utilisables." :
                    states.Length > 0 && network.Computers().Length == 0 ? "Aucun ordinateur signalé par Windows." : null);
            }
        }
    }

    /// <summary>Invalidates the current results without releasing the providers' operation slots.</summary>
    public void Cancel()
    {
        if (active is not { } previous) return;
        generation++;
        active = null;
        cancelled = true;
        previous.Cancel();
        ShowCancelled();
    }

    /// <summary>Invalidates callbacks and prevents any further discovery.</summary>
    public void Dispose()
    {
        disposed = true;
        Cancel();
    }

    /// <summary>Publishes progressive results while retaining the provider gate through iterator cleanup.</summary>
    private async Task ConsumeAsync(INetworkDiscoveryProvider provider, SemaphoreSlim gate, long current,
        CancellationToken token, ProviderState[] states, int index)
    {
        try
        {
            await gate.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                states[index] = ProviderState.Running;
                ShowProgress(states);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await foreach (var computer in provider.DiscoverAsync(token))
                {
                    if (current != generation || token.IsCancellationRequested) break;
                    if (UncPath.TryParse(@"\\" + computer.Name, out var parsed) &&
                        parsed is { Server.Length: > 0, Share: null })
                    {
                        seen.Add(parsed.Server);
                        network.Remember(parsed.Server, computer.Origin);
                    }
                }
                if (current == generation && !token.IsCancellationRequested)
                {
                    network.CompleteDiscovery(provider, seen);
                    states[index] = ProviderState.Complete;
                }
            }
            finally
            {
                gate.Release();
                if (current != generation && cancelled && !disposed) ShowCancelled();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceWarning(ex.ToString());
            if (current == generation) states[index] = ProviderState.Unavailable;
        }
        finally
        {
            if (current == generation) ShowProgress(states);
        }
    }

    /// <summary>Distinguishes queued native workers and unavailable providers from active discovery.</summary>
    private void ShowProgress(ProviderState[] states)
    {
        var message = "Recherche d’ordinateurs…";
        if (states.Contains(ProviderState.BusyWithPreviousRequest)) message += " Un fournisseur termine un ancien appel.";
        if (states.Contains(ProviderState.Unavailable)) message += " Un fournisseur est indisponible.";
        Update(message);
    }

    /// <summary>Reports cancellation separately from native worker shutdown.</summary>
    private void ShowCancelled() => Update(sources.Any(source => source.Gate.CurrentCount == 0)
        ? "Découverte annulée. Un appel réseau est encore en cours."
        : "Découverte annulée.");

    /// <summary>Publishes the loading state and the latest discovery status.</summary>
    private void Update(string? status)
    {
        Status = status;
        Notify(nameof(Status));
        Notify(nameof(IsDiscovering));
    }

    /// <summary>Tracks the per-provider phase of the current discovery.</summary>
    private enum ProviderState { Running, BusyWithPreviousRequest, Complete, Unavailable }
}
