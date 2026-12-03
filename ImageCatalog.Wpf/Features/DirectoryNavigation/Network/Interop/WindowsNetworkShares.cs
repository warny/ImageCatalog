using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Interop;

/// <summary>Lists disk shares using the existing Windows SMB session.</summary>
public sealed class WindowsNetworkShares : INetworkShareProvider
{
    private const int MoreData = 234;

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListAsync(string server, CancellationToken token) =>
        Task.Run<IReadOnlyList<string>>(() => List(server, token), token);

    /// <summary>Reads paged SHARE_INFO_1 entries and frees every buffer, including partial responses.</summary>
    private static string[] List(string server, CancellationToken token)
    {
        uint resume = 0;
        var shares = new List<string>();
        int status;
        do
        {
            token.ThrowIfCancellationRequested();
            uint previous = resume;
            status = NetShareEnum(@"\\" + server, 1, out var buffer, 16384, out int read, out _, ref resume);
            try
            {
                if (status != 0 && status != MoreData) throw new Win32Exception(status);
                int stride = Marshal.SizeOf<ShareInfo>();
                for (int i = 0; i < read; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var item = Marshal.PtrToStructure<ShareInfo>(IntPtr.Add(buffer, i * stride));
                    if ((item.Type & 0x800000ff) == 0 && Marshal.PtrToStringUni(item.Name) is { } name && !name.EndsWith('$'))
                        shares.Add(name);
                }
                if (status == MoreData && (read == 0 || resume == previous))
                    throw new IOException("L’énumération des partages n’a pas progressé.");
            }
            finally
            {
                if (buffer != IntPtr.Zero) NetApiBufferFree(buffer);
            }
        } while (status == MoreData);
        return shares.ToArray();
    }

    /// <summary>Describes a level-one NetShareEnum entry containing native string pointers.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ShareInfo
    {
        public IntPtr Name;
        public uint Type;
        public IntPtr Remark;
    }

    /// <summary>Requests a page of share information from a known computer.</summary>
    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int NetShareEnum(string serverName, uint level, out IntPtr buffer,
        int maximumLength, out int entriesRead, out int totalEntries, ref uint resume);

    /// <summary>Releases memory owned by the Windows network management API.</summary>
    [DllImport("Netapi32.dll", ExactSpelling = true)]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
