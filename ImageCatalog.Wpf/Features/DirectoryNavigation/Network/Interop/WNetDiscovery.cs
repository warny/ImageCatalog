using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Interop;

/// <summary>Lists computers advertised by Windows network providers and connected resources.</summary>
public sealed class WNetDiscovery : NativeDiscoveryProvider
{
    private const int Connected = 1;
    private const int Global = 2;
    private const int Container = 2;
    private const int DisplayServer = 2;
    private const int MoreData = 234;
    private const int NoMoreItems = 259;

    /// <inheritdoc />
    protected override void Enumerate(Action<NetworkComputer> publish, CancellationToken token)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var containers = new Queue<(NetworkResource Resource, int Depth)>();
        /// <summary>Collects computers and queues only bounded network-provider containers.</summary>
        void Visit(NetworkResource resource, int depth)
        {
            if (resource.RemoteName is { } path && UncPath.TryParse(path, out var unc) && unc.Server.Length > 0)
            {
                if (resource.Type != 2 && (resource.DisplayType == DisplayServer || unc.Share is not null) &&
                    seen.Add(unc.Server)) publish(new(unc.Server, ServerOrigin.WNet));
                return; // Do not open a UNC resource as a network-provider container.
            }
            if (resource.DisplayType == DisplayServer && resource.RemoteName is { } name &&
                UncPath.TryParse(@"\\" + name, out var server) && server is { Server.Length: > 0, Share: null } &&
                seen.Add(server.Server))
                publish(new(server.Server, ServerOrigin.WNet));
            if ((resource.Usage & Container) != 0 && resource.DisplayType != DisplayServer && depth < 4 && containers.Count < 128)
                containers.Enqueue((resource, depth + 1));
        }

        bool connectedAvailable = TryEnumerate(Connected, null, resource => Visit(resource, 0), token);
        bool globalAvailable = TryEnumerate(Global, null, resource => Visit(resource, 0), token);
        for (int count = 0; count < 128 && containers.TryDequeue(out var next); count++)
        {
            token.ThrowIfCancellationRequested();
            TryEnumerate(Global, next.Resource, resource => Visit(resource, next.Depth), token);
        }
        if (!connectedAvailable && !globalAvailable) throw new Win32Exception(1222);
    }

    /// <summary>Opens, reads, and closes one native enumeration, keeping other containers usable after a failure.</summary>
    private static bool TryEnumerate(int scope, NetworkResource? parent, Action<NetworkResource> publish, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            IntPtr container = IntPtr.Zero;
            IntPtr handle;
            try
            {
                if (parent is { } resource)
                {
                    container = Marshal.AllocHGlobal(Marshal.SizeOf<NetworkResource>());
                    Marshal.StructureToPtr(resource, container, false);
                }
                int status = WNetOpenEnum(scope, 0, 0, container, out handle);
                if (status != 0) throw new Win32Exception(status);
            }
            finally
            {
                if (container != IntPtr.Zero)
                {
                    Marshal.DestroyStructure<NetworkResource>(container);
                    Marshal.FreeHGlobal(container);
                }
            }
            try { ReadPages(handle, publish, token); }
            finally { WNetCloseEnum(handle); }
            return true;
        }
        catch (Win32Exception ex)
        {
            Trace.TraceInformation(ex.Message);
            return false;
        }
    }

    /// <summary>Copies resource entries before the provider-owned strings in the caller buffer are released.</summary>
    private static void ReadPages(IntPtr handle, Action<NetworkResource> publish, CancellationToken token)
    {
        int capacity = 16384;
        IntPtr buffer = Marshal.AllocHGlobal(capacity);
        try
        {
            int stride = Marshal.SizeOf<NetworkResource>();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count = -1;
                int bytes = capacity;
                int status = WNetEnumResource(handle, ref count, buffer, ref bytes);
                if (status == NoMoreItems) break;
                if (status == MoreData && bytes > capacity && bytes <= 1024 * 1024)
                {
                    buffer = Marshal.ReAllocHGlobal(buffer, (IntPtr)bytes);
                    capacity = bytes;
                    continue;
                }
                if (status != 0) throw new Win32Exception(status);
                if (count <= 0) break;
                if (count > capacity / stride) throw new Win32Exception(13);
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    publish(Marshal.PtrToStructure<NetworkResource>(IntPtr.Add(buffer, stride * i)));
                }
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>Represents a NETRESOURCEW entry with marshalled copies of the native strings.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetworkResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;
        public string? LocalName;
        public string? RemoteName;
        public string? Comment;
        public string? Provider;
    }

    /// <summary>Starts a network provider enumeration.</summary>
    [DllImport("mpr.dll", EntryPoint = "WNetOpenEnumW", ExactSpelling = true)]
    private static extern int WNetOpenEnum(int scope, int type, int usage, IntPtr resource, out IntPtr handle);

    /// <summary>Retrieves a batch of resources into caller-owned memory.</summary>
    [DllImport("mpr.dll", EntryPoint = "WNetEnumResourceW", ExactSpelling = true)]
    private static extern int WNetEnumResource(IntPtr handle, ref int count, IntPtr buffer, ref int bytes);

    /// <summary>Closes an enumeration handle.</summary>
    [DllImport("mpr.dll", ExactSpelling = true)]
    private static extern int WNetCloseEnum(IntPtr handle);
}
