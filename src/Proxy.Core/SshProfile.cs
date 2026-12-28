namespace Proxy.Core;

public sealed record SshProfile(
    string Name,
    string Host,
    int Port,
    string Username,
    string HostKeyFingerprint,
    int RelayPort = 18080)
{
    public void Validate(bool requireRelay = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(Host);
        ArgumentException.ThrowIfNullOrWhiteSpace(Username);

        if (Port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(Port));
        if (requireRelay && (RelayPort is < 1 or > 65535))
            throw new ArgumentOutOfRangeException(nameof(RelayPort));

        _ = HostKey.Parse(HostKeyFingerprint);
    }
}
