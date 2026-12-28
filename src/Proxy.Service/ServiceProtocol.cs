using Proxy.Core;

namespace Proxy.Service;

public enum ConnectionState { Disconnected, Connecting, Connected, Blocked, Disconnecting, Faulted }
public enum AuthenticationKind { Password, PrivateKey }

public sealed record ConnectionCredentials(
    AuthenticationKind Kind, string? Password = null, byte[]? PrivateKey = null, string? Passphrase = null);

public sealed record ConnectRequest(
    SshProfile Profile, Guid RelayUserId, string Ipv4Address, string Ipv6Address,
    string DnsServer, ConnectionCredentials Credentials, bool Ipv4Only = false, ReverseAccessRequest? RemoteAccess = null,
    bool WithoutVpn = false);

public sealed record ReverseAccessRequest(int CommandPort, int VncPort);

public sealed record ServiceStatus(ConnectionState State, string? ProfileName, bool? KillSwitchArmed, string? Error,
    ThroughputState? Throughput = null)
{
    public int ServiceProcessId { get; init; }
    public int RemoteAccessOwnerProcessId { get; init; }
    public ReverseAccessPorts? ReversePorts { get; init; }
    public bool WithoutVpn { get; init; }
    public bool SupportsWithoutVpn { get; init; }
}

internal sealed record ServiceRequest(string Operation, ConnectRequest? Connection = null);
internal sealed record ServiceResponse(bool Success, ServiceStatus? Status = null, string? Log = null, string? Error = null);
