using System.Net;
using System.Net.NetworkInformation;

namespace Proxy.Core;

public sealed class WindowsKillSwitch : IDisposable
{
    private readonly object _sync = new();
    private readonly IFirewallBackend _backend;
    private readonly IPAddress _server;
    private readonly ushort _port;
    private readonly string _tunnelName;
    private readonly Func<string, IReadOnlyList<LocalNetwork>> _capture;
    private readonly Func<string, string, string, ulong> _findTunnel;
    private readonly TaskCompletionSource<Exception> _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IReadOnlyList<LocalNetwork> _networks;
    private ulong? _tunnelLuid;
    private string? _tunnelIpv4;
    private string? _tunnelIpv6;
    private IPAddress? _directDnsAddress;
    private bool _routingActive;
    private bool _disposed;

    private WindowsKillSwitch(IPAddress server, ushort port, string tunnelName, IFirewallBackend backend,
        Func<string, IReadOnlyList<LocalNetwork>> capture, Func<string, string, string, ulong> findTunnel)
    {
        _server = server;
        _port = port;
        _tunnelName = tunnelName;
        _backend = backend;
        _capture = capture;
        _findTunnel = findTunnel;
        _networks = capture(tunnelName);
        backend.Replace(FirewallPolicy.Create(server, port, _networks, null));
    }

    public static WindowsKillSwitch Arm(IPAddress sshServer, int sshPort, string tunnelInterfaceName)
    {
        ArgumentNullException.ThrowIfNull(sshServer);
        ArgumentException.ThrowIfNullOrWhiteSpace(tunnelInterfaceName);
        if (sshPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(sshPort));
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The kill switch requires Windows.");
        var processPath = Environment.ProcessPath ??
            throw new InvalidOperationException("The SSH application path is unavailable.");
        var backend = new WindowsFirewallBackend(processPath);
        try
        {
            var result = new WindowsKillSwitch(sshServer, (ushort)sshPort, tunnelInterfaceName, backend,
                WindowsNetworkSnapshot.Capture, WindowsNetworkSnapshot.FindTunnel);
            NetworkChange.NetworkAddressChanged += result.OnNetworkChanged;
            result.RefreshNetworks();
            if (result._failure.Task.IsCompletedSuccessfully)
            {
                NetworkChange.NetworkAddressChanged -= result.OnNetworkChanged;
                throw new InvalidOperationException("The initial network snapshot could not be refreshed.", result._failure.Task.Result);
            }
            return result;
        }
        catch (Exception error)
        {
            try { backend.Dispose(); }
            catch (Exception cleanupError)
            {
                throw new AggregateException("The kill switch could not be armed or cleaned up.", error, cleanupError);
            }
            throw;
        }
    }

    internal static WindowsKillSwitch CreateForTest(IPAddress server, ushort port, string tunnelName,
        IFirewallBackend backend, Func<string, IReadOnlyList<LocalNetwork>> capture,
        Func<string, string, string, ulong>? findTunnel = null) =>
        new(server, port, tunnelName, backend, capture, findTunnel ?? ((_, _, _) => 99));

    public IReadOnlyList<string> LocalNetworkPrefixes
    {
        get
        {
            lock (_sync)
            {
                ThrowIfUnavailable();
                return _networks.Select(x => x.Network.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
        }
    }

    public Task<Exception> Failure => _failure.Task;

    internal void BeginRouting(IPAddress server, int port, SingBoxConfiguration configuration)
    {
        lock (_sync)
        {
            ThrowIfUnavailable();
            if (!_server.Equals(server) || _port != port ||
                !string.Equals(_tunnelName, configuration.InterfaceName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The kill switch does not match the SSH connection and tunnel interface.");
            var supplied = configuration.LocalNetworkPrefixes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var actual = _networks.Select(x => x.Network.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!supplied.SetEquals(actual))
                throw new InvalidOperationException("Routing must use the kill switch's directly attached LAN prefixes.");
            if (_routingActive)
                throw new InvalidOperationException("Routing is already associated with the kill switch.");
            _routingActive = true;
        }
    }

    internal ulong AllowTunnel(SingBoxConfiguration configuration)
    {
        lock (_sync)
        {
            ThrowIfUnavailable();
            if (!_routingActive || _tunnelLuid is not null)
                throw new InvalidOperationException("The kill switch is not ready to accept a tunnel interface.");
            var luid = _findTunnel(_tunnelName, configuration.Ipv4Address, configuration.Ipv6Address);
            _backend.Replace(FirewallPolicy.Create(_server, _port, _networks, luid, configuration.DnsServer));
            _tunnelLuid = luid;
            _directDnsAddress = configuration.DnsServer;
            _tunnelIpv4 = configuration.Ipv4Address;
            _tunnelIpv6 = configuration.Ipv6Address;
            return luid;
        }
    }

    internal void EndRouting()
    {
        lock (_sync)
        {
            if (_disposed || !_routingActive)
                return;
            try
            {
                if (_tunnelLuid is not null)
                    _backend.Replace(FirewallPolicy.Create(_server, _port, _networks, null));
                _tunnelLuid = null;
                _tunnelIpv4 = null;
                _tunnelIpv6 = null;
                _directDnsAddress = null;
                _routingActive = false;
            }
            catch (Exception error)
            {
                _failure.TrySetResult(error);
                throw;
            }
        }
    }

    internal void RefreshNetworks()
    {
        lock (_sync)
        {
            if (_disposed || _failure.Task.IsCompleted)
                return;
            try
            {
                _backend.Replace(FirewallPolicy.Create(_server, _port, [], _tunnelLuid, _directDnsAddress));
                _networks = [];
                if (_tunnelLuid is { } luid &&
                    _findTunnel(_tunnelName, _tunnelIpv4!, _tunnelIpv6!) != luid)
                    throw new InvalidOperationException("The tunnel interface identity changed.");
                var networks = _capture(_tunnelName);
                _backend.Replace(FirewallPolicy.Create(_server, _port, networks, _tunnelLuid, _directDnsAddress));
                _networks = networks;
            }
            catch (Exception error)
            {
                try
                {
                    _backend.Replace(FirewallPolicy.Create(_server, _port, [], null));
                    _networks = [];
                    _tunnelLuid = null;
                    _tunnelIpv4 = null;
                    _tunnelIpv6 = null;
                    _directDnsAddress = null;
                }
                catch (Exception fallbackError)
                {
                    error = new AggregateException("Network refresh and fail-closed filtering both failed.", error, fallbackError);
                }
                _failure.TrySetResult(error);
            }
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs args) => RefreshNetworks();

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failure.Task.IsCompletedSuccessfully)
            throw new InvalidOperationException("The kill switch requires attention.", _failure.Task.Result);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            if (_routingActive)
                throw new InvalidOperationException("Stop routing before disarming the kill switch.");
            _backend.Dispose();
            _disposed = true;
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        }
    }
}
