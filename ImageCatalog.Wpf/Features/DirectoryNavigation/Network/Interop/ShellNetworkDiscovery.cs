using System.IO;
using System.Runtime.InteropServices;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Interop;

/// <summary>Reads the computer entries exposed by the Windows Shell Network namespace.</summary>
public sealed class ShellNetworkDiscovery : NativeDiscoveryProvider
{
    private const int NetworkNamespace = 0x12;
    protected override bool RequiresSta => true;

    /// <inheritdoc />
    protected override void Enumerate(Action<NetworkComputer> publish, CancellationToken token)
    {
        object? shell = null;
        object? folder = null;
        object? items = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var shellType = Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!;
            shell = Activator.CreateInstance(shellType);
            folder = ((dynamic)shell!).NameSpace(NetworkNamespace);
            if (folder is null) throw new IOException("L’espace Réseau de Windows est indisponible.");
            items = ((dynamic)folder).Items();
            int count = ((dynamic)items!).Count;
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                object? item = null;
                try
                {
                    item = ((dynamic)items).Item(i);
                    if (item is not null && ((dynamic)item).Path is string path &&
                        UncPath.TryParse(path, out var unc) && unc is { Server.Length: > 0, Share: null })
                        publish(new(unc.Server, ServerOrigin.Shell));
                }
                catch (COMException ex) { System.Diagnostics.Trace.TraceInformation(ex.Message); }
                finally { Release(item); }
            }
        }
        finally
        {
            Release(items);
            Release(folder);
            Release(shell);
        }
    }

    /// <summary>Releases one Shell automation interface on its owning STA thread.</summary>
    private static void Release(object? instance)
    {
        if (instance is not null && Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance);
    }
}
