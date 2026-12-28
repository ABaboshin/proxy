using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Proxy.Core;

internal static class WindowsTcpOwnership
{
    private const uint Loopback = 0x0100007f;

    internal static void RequireListener(int port, int processId)
    {
        if (!Rows().Any(row => row.State == TcpState.Listen && row.LocalAddress == Loopback &&
            Port(row.LocalPort) == port && row.ProcessId == processId))
            throw new UnauthorizedAccessException("The reverse endpoint is not owned by the initiating process.");
    }

    internal static bool IsPeer(TcpClient client, int processId)
    {
        if (client.Client.LocalEndPoint is not IPEndPoint local ||
            client.Client.RemoteEndPoint is not IPEndPoint remote ||
            !remote.Address.Equals(IPAddress.Loopback))
            return false;
        return Rows().Any(row => row.State is TcpState.Established or TcpState.FinWait1 or TcpState.FinWait2 &&
            row.LocalAddress == Loopback && row.RemoteAddress == Loopback &&
            Port(row.LocalPort) == remote.Port && Port(row.RemotePort) == local.Port && row.ProcessId == processId);
    }

    private static int Port(uint value) => (int)(((value & 255) << 8) | ((value >> 8) & 255));

    private static Row[] Rows()
    {
        var size = 0;
        var result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0);
        if (result != 122)
            throw new Win32Exception((int)result, "Could not size the TCP ownership table.");
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                result = GetExtendedTcpTable(buffer, ref size, false, 2, 5, 0);
                if (result == 122)
                    continue;
                if (result != 0)
                    throw new Win32Exception((int)result, "Could not inspect TCP endpoint ownership.");
                var count = Marshal.ReadInt32(buffer);
                var rowSize = Marshal.SizeOf<Row>();
                if (count < 0 || count > (size - 4) / rowSize)
                    throw new InvalidDataException("Invalid TCP ownership table.");
                var rows = new Row[count];
                for (var index = 0; index < count; index++)
                    rows[index] = Marshal.PtrToStructure<Row>(IntPtr.Add(buffer, 4 + index * rowSize));
                return rows;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        throw new IOException("The TCP ownership table changed repeatedly.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Row
    {
        internal TcpState State;
        internal uint LocalAddress, LocalPort, RemoteAddress, RemotePort, ProcessId;
    }

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order, uint family, uint tableClass, uint reserved);
}
