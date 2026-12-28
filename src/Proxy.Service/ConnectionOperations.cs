using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;
using Proxy.Core;

namespace Proxy.Service;

internal interface IConnectionOperations
{
    event Action<string>? LogMessage;
    Task<IPAddress> ResolveAsync(string host, CancellationToken cancellationToken);
    IProtectedFilter Arm(IPAddress address, int port);
    Task<IProtectedTunnel> ConnectAsync(SshProfile profile, SshCredentials credentials, IPAddress address,
        CancellationToken cancellationToken, bool forwardRelay = true);
    Task StartReverseAccessAsync(IProtectedTunnel tunnel, ReverseAccessRequest request, CancellationToken cancellationToken);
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
    ReverseAccessPorts? ReversePorts { get; }
    void StopReverseAccess();
}

internal interface IProtectedRouting : IAsyncDisposable
{
    Task<int> Completion { get; }
    string GetLog();
    (long Received, long Sent) GetTraffic();
}

internal sealed class ConnectionOperations : IConnectionOperations
{
    internal const string TunnelName = TunnelInterfaceName.Legacy;
    private readonly TunnelInterfaceManager _interfaces;
    public event Action<string>? LogMessage;

    public ConnectionOperations(ILogger<ConnectionOperations> logger)
    {
        _interfaces = new TunnelInterfaceManager(new RegistryTunnelInterfaceStore(),
            () => NetworkInterface.GetAllNetworkInterfaces().Select(adapter => adapter.Name).ToArray(),
            names => WindowsTunnelAdapterRemoval.RemoveUnused(names, message =>
            {
                logger.LogInformation("{Message}", message);
                LogMessage?.Invoke(message);
            }),
            error =>
            {
                logger.LogWarning(error, "Could not clean up unused Proxy tunnel interfaces.");
                var code = error is System.ComponentModel.Win32Exception native ? $", код {native.NativeErrorCode}" : "";
                LogMessage?.Invoke($"Не удалось удалить неиспользуемые интерфейсы туннеля ({error.GetType().Name}{code}); повторим при следующем подключении или отключении.");
            });
    }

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

    public IProtectedFilter Arm(IPAddress address, int port)
    {
        var lease = _interfaces.Reserve();
        try
        {
            LogMessage?.Invoke($"Имя интерфейса туннеля: {lease.Name}.");
            return new ProtectedFilter(WindowsKillSwitch.Arm(address, port, lease.Name), lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public async Task<IProtectedTunnel> ConnectAsync(SshProfile profile, SshCredentials credentials,
        IPAddress address, CancellationToken cancellationToken, bool forwardRelay = true) =>
        new ProtectedTunnel(await SshTunnel.ConnectToAddressAsync(profile, credentials, address, cancellationToken, forwardRelay).ConfigureAwait(false));

    public async Task StartReverseAccessAsync(IProtectedTunnel tunnel, ReverseAccessRequest request, CancellationToken cancellationToken)
    {
        var ssh = ((ProtectedTunnel)tunnel).Tunnel;
        LogMessage?.Invoke("Запрос двух случайных обратных портов SSH на 127.0.0.1 сервера.");
        await ssh.StartReverseAccessAsync(request.CommandPort, request.VncPort, cancellationToken).ConfigureAwait(false);
        LogMessage?.Invoke($"Обратные порты сервера: CMD=127.0.0.1:{ssh.ReversePorts!.Command}, VNC=127.0.0.1:{ssh.ReversePorts.Vnc}. Доступ без дополнительного пароля; доверяйте всем пользователям SSH-сервера.");
    }

    public async Task<IProtectedRouting> StartRoutingAsync(IProtectedTunnel tunnel, IProtectedFilter filter,
        ConnectRequest request, IPAddress address, IPAddress dnsServer, CancellationToken cancellationToken)
    {
        var ssh = ((ProtectedTunnel)tunnel).Tunnel;
        var protectedFilter = (ProtectedFilter)filter;
        var firewall = protectedFilter.Filter;
        var configuration = new SingBoxConfiguration(protectedFilter.InterfaceName, request.Ipv4Address, request.Ipv6Address,
            address, firewall.LocalNetworkPrefixes, checked((int)ssh.LocalPort), request.RelayUserId, dnsServer, request.Ipv4Only);
        LogMessage?.Invoke($"Маршрутизация использует интерфейс «{protectedFilter.InterfaceName}», SSH-переадресацию 127.0.0.1:{ssh.LocalPort}; исключений локальных подсетей: {firewall.LocalNetworkPrefixes.Count}.");
        var directory = AppContext.BaseDirectory;
        return new ProtectedRouting(await SingBoxRoutingSession.StartAsync(
            Path.Combine(directory, "sing-box.exe"), Path.Combine(directory, "Proxy.ConsoleSignal.exe"),
            ssh, configuration, firewall, cancellationToken, message => LogMessage?.Invoke(message)).ConfigureAwait(false));
    }

    private sealed class ProtectedFilter(WindowsKillSwitch filter, TunnelInterfaceManager.Lease lease) : IProtectedFilter
    {
        internal WindowsKillSwitch Filter { get; } = filter;
        internal string InterfaceName => lease.Name;
        public IReadOnlyList<string> LocalNetworks => Filter.LocalNetworkPrefixes;
        public Task<Exception> Failure => Filter.Failure;
        public void Dispose()
        {
            Filter.Dispose();
            lease.Dispose();
        }
    }

    private sealed class ProtectedTunnel(SshTunnel tunnel) : IProtectedTunnel
    {
        internal SshTunnel Tunnel { get; } = tunnel;
        public bool IsConnected => Tunnel.IsConnected;
        public uint LocalPort => Tunnel.LocalPort;
        public Exception? LastError => Tunnel.LastError;
        public ReverseAccessPorts? ReversePorts => Tunnel.ReversePorts;
        public void StopReverseAccess() => Tunnel.StopReverseAccess();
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
