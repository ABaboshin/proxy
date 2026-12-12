using System.Net;
using System.Net.Sockets;
using Proxy.Core;

namespace Proxy.Service;

internal interface IConnectionOperations
{
    Task<IPAddress> ResolveAsync(string host, CancellationToken cancellationToken);
    IProtectedFilter Arm(IPAddress address, int port);
    Task<IProtectedTunnel> ConnectAsync(SshProfile profile, SshCredentials credentials, IPAddress address, CancellationToken cancellationToken);
    Task<IProtectedRouting> StartRoutingAsync(IProtectedTunnel tunnel, IProtectedFilter filter, ConnectRequest request,
        IPAddress address, IPAddress dnsServer, CancellationToken cancellationToken);
}

internal interface IProtectedFilter : IDisposable
{
    IReadOnlyList<string> LocalNetworks { get; }
    Task<Exception> Failure { get; }
}

internal interface IProtectedTunnel : IDisposable
{
    bool IsConnected { get; }
    uint LocalPort { get; }
    Exception? LastError { get; }
}

internal interface IProtectedRouting : IAsyncDisposable
{
    Task<int> Completion { get; }
    string GetLog();
    (long Received, long Sent) GetTraffic();
}

internal sealed class ConnectionOperations : IConnectionOperations
{
    internal const string TunnelName = "Proxy Tunnel";

    public async Task<IPAddress> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        return addresses.FirstOrDefault(address =>
            !IPAddress.IsLoopback(address) && !address.Equals(IPAddress.Any) &&
            !address.Equals(IPAddress.IPv6Any) && !address.Equals(IPAddress.Broadcast) &&
            !address.IsIPv4MappedToIPv6 && !address.IsIPv6Multicast &&
            (address.AddressFamily != AddressFamily.InterNetwork || address.GetAddressBytes()[0] < 224) &&
            (address.AddressFamily != AddressFamily.InterNetworkV6 || address.ScopeId == 0))
            ?? throw new InvalidOperationException("The SSH hostname has no supported remote address.");
    }

    public IProtectedFilter Arm(IPAddress address, int port) =>
        new ProtectedFilter(WindowsKillSwitch.Arm(address, port, TunnelName));

    public async Task<IProtectedTunnel> ConnectAsync(SshProfile profile, SshCredentials credentials,
        IPAddress address, CancellationToken cancellationToken) =>
        new ProtectedTunnel(await SshTunnel.ConnectToAddressAsync(profile, credentials, address, cancellationToken).ConfigureAwait(false));

    public async Task<IProtectedRouting> StartRoutingAsync(IProtectedTunnel tunnel, IProtectedFilter filter,
        ConnectRequest request, IPAddress address, IPAddress dnsServer, CancellationToken cancellationToken)
    {
        var ssh = ((ProtectedTunnel)tunnel).Tunnel;
        var firewall = ((ProtectedFilter)filter).Filter;
        var configuration = new SingBoxConfiguration(TunnelName, request.Ipv4Address, request.Ipv6Address,
            address, firewall.LocalNetworkPrefixes, checked((int)ssh.LocalPort), request.RelayUserId, dnsServer, request.Ipv4Only);
        var directory = AppContext.BaseDirectory;
        return new ProtectedRouting(await SingBoxRoutingSession.StartAsync(
            Path.Combine(directory, "sing-box.exe"), Path.Combine(directory, "Proxy.ConsoleSignal.exe"),
            ssh, configuration, firewall, cancellationToken).ConfigureAwait(false));
    }

    private sealed class ProtectedFilter(WindowsKillSwitch filter) : IProtectedFilter
    {
        internal WindowsKillSwitch Filter { get; } = filter;
        public IReadOnlyList<string> LocalNetworks => Filter.LocalNetworkPrefixes;
        public Task<Exception> Failure => Filter.Failure;
        public void Dispose() => Filter.Dispose();
    }

    private sealed class ProtectedTunnel(SshTunnel tunnel) : IProtectedTunnel
    {
        internal SshTunnel Tunnel { get; } = tunnel;
        public bool IsConnected => Tunnel.IsConnected;
        public uint LocalPort => Tunnel.LocalPort;
        public Exception? LastError => Tunnel.LastError;
        public void Dispose() => Tunnel.Dispose();
    }

    private sealed class ProtectedRouting(SingBoxRoutingSession routing) : IProtectedRouting
    {
        public Task<int> Completion => routing.Completion;
        public string GetLog() => routing.GetLog();
        public (long Received, long Sent) GetTraffic() => routing.GetTunnelTraffic();
        public ValueTask DisposeAsync() => routing.DisposeAsync();
    }
}
