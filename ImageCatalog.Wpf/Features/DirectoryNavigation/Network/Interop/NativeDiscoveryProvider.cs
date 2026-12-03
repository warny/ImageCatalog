using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Discovery;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Interop;

/// <summary>Bridges a bounded asynchronous stream to synchronous native enumeration.</summary>
public abstract class NativeDiscoveryProvider : INetworkDiscoveryProvider
{
    protected virtual bool RequiresSta => false;

    /// <inheritdoc />
    public async IAsyncEnumerable<NetworkComputer> DiscoverAsync([EnumeratorCancellation] CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var channel = Channel.CreateBounded<NetworkComputer>(new BoundedChannelOptions(32)
        {
            SingleWriter = true,
            SingleReader = true
        });
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() => Produce(channel.Writer, finished, stop.Token)) { IsBackground = true };
        if (RequiresSta) worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(token).ConfigureAwait(false)) yield return item;
        }
        finally
        {
            // Keep the provider's slot until its native handles have actually been released.
            stop.Cancel();
            await finished.Task.ConfigureAwait(false);
        }
    }

    /// <summary>Enumerates resources on a worker and closes the stream with any native failure.</summary>
    private void Produce(ChannelWriter<NetworkComputer> output, TaskCompletionSource finished, CancellationToken token)
    {
        Exception? error = null;
        try
        {
            Enumerate(item => output.WriteAsync(item, token).AsTask().GetAwaiter().GetResult(), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { error = ex; }
        finally
        {
            output.TryComplete(error);
            finished.TrySetResult();
        }
    }

    /// <summary>Performs synchronous native enumeration on the provider's background thread.</summary>
    protected abstract void Enumerate(Action<NetworkComputer> publish, CancellationToken token);
}
