using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Diagnostics;

namespace Proxy.Core;

internal static class WindowsNetworkSnapshot
{
    internal static IReadOnlyList<LocalNetwork> Capture(string tunnelName)
    {
        var networks = new HashSet<LocalNetwork>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel ||
                string.Equals(adapter.Name, tunnelName, StringComparison.OrdinalIgnoreCase))
                continue;

            var addresses = adapter.GetIPProperties().UnicastAddresses
                .Where(x => x.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                .Where(x => !IPAddress.IsLoopback(x.Address) &&
                            !x.Address.Equals(IPAddress.Any) && !x.Address.Equals(IPAddress.IPv6Any))
                .ToArray();
            if (addresses.Length == 0)
                continue;
            var luid = GetLuid(adapter);
            foreach (var address in addresses)
            {
                var bytes = address.Address.GetAddressBytes();
                var prefix = address.PrefixLength;
                if (prefix <= 0 || prefix > bytes.Length * 8)
                    throw new InvalidOperationException($"Interface '{adapter.Name}' has an invalid network prefix.");
                for (var index = 0; index < bytes.Length; index++)
                {
                    var bits = Math.Clamp(prefix - index * 8, 0, 8);
                    bytes[index] &= (byte)(0xff << (8 - bits));
                }
                networks.Add(new LocalNetwork(new IPNetwork(new IPAddress(bytes), prefix), luid));
            }
        }
        return networks.ToArray();
    }

    internal static ulong FindTunnel(string name, string ipv4Prefix, string ipv6Prefix)
    {
        return GetTunnel(name, ipv4Prefix, ipv6Prefix).Luid;
    }

    internal static (long Received, long Sent) GetTunnelTraffic(string name, string ipv4Prefix, string ipv6Prefix, ulong expectedLuid)
    {
        var (adapter, luid) = GetTunnel(name, ipv4Prefix, ipv6Prefix);
        if (luid != expectedLuid)
            throw new InvalidOperationException("The tunnel interface identity changed.");
        var stats = adapter.GetIPStatistics();
        return (stats.BytesReceived, stats.BytesSent);
    }

    private static (NetworkInterface Adapter, ulong Luid) GetTunnel(string name, string ipv4Prefix, string ipv6Prefix)
    {
        var matches = NetworkInterface.GetAllNetworkInterfaces()
            .Where(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length != 1 || matches[0].OperationalStatus != OperationalStatus.Up)
            throw new InvalidOperationException("The configured tunnel interface is missing, ambiguous, or not up.");
        var addresses = matches[0].GetIPProperties().UnicastAddresses.Select(x => x.Address).ToArray();
        var ipv4 = IPAddress.Parse(ipv4Prefix.Split('/')[0]);
        var ipv6 = IPAddress.Parse(ipv6Prefix.Split('/')[0]);
        if (!addresses.Contains(ipv4) || !addresses.Contains(ipv6))
            throw new InvalidOperationException("The tunnel interface does not have the configured addresses.");
        return (matches[0], GetLuid(matches[0]));
    }

    internal static Task WaitForTunnelNameAvailableAsync(string name, CancellationToken cancellationToken) =>
        WaitForTunnelNameAvailableAsync(
            () => NetworkInterface.GetAllNetworkInterfaces()
                .Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)),
            TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(250), cancellationToken);

    internal static async Task WaitForTunnelNameAvailableAsync(
        Func<bool> isInUse, TimeSpan timeout, TimeSpan pollInterval, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!isInUse())
                return;
            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                throw new InvalidOperationException("The configured tunnel interface name is already in use.");
            await Task.Delay(remaining < pollInterval ? remaining : pollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static ulong GetLuid(NetworkInterface adapter)
    {
        if (!Guid.TryParse(adapter.Id, out var guid))
            throw new InvalidOperationException($"Interface '{adapter.Name}' does not have a Windows interface GUID.");
        var status = ConvertInterfaceGuidToLuid(ref guid, out var luid);
        if (status != 0)
            throw new Win32Exception(unchecked((int)status), $"Could not identify interface '{adapter.Name}'.");
        if (luid == 0)
            throw new InvalidOperationException($"Interface '{adapter.Name}' has an invalid LUID.");
        return luid;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint ConvertInterfaceGuidToLuid(ref Guid interfaceGuid, out ulong luid);
}
