using System.Net;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Proxy.Core;

public sealed class SshTunnel : IDisposable
{
    private readonly SshClient _client;
    private readonly ForwardedPortLocal _forward;
    private readonly PrivateKeyFile? _key;
    private Exception? _lastError;
    private bool _disposed;

    private SshTunnel(SshClient client, ForwardedPortLocal forward, PrivateKeyFile? key, IPAddress? remoteAddress, int remotePort)
    {
        _client = client;
        _forward = forward;
        _key = key;
        RemoteAddress = remoteAddress;
        RemotePort = remotePort;
        _client.ErrorOccurred += OnError;
        _forward.Exception += OnError;
    }

    public bool IsConnected => !_disposed && _client.IsConnected && _forward.IsStarted;

    public IPAddress? RemoteAddress { get; }
    public int RemotePort { get; }

    public Exception? LastError => Volatile.Read(ref _lastError);

    public event EventHandler<ExceptionEventArgs>? ErrorOccurred;

    public uint LocalPort
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _forward.BoundPort;
        }
    }

    public static Task<SshTunnel> ConnectAsync(
        SshProfile profile, SshCredentials credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        IPAddress.TryParse(profile.Host, out var remoteAddress);
        return ConnectCoreAsync(profile, credentials, profile.Host, remoteAddress, cancellationToken);
    }

    public static Task<SshTunnel> ConnectToAddressAsync(
        SshProfile profile, SshCredentials credentials, IPAddress address,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(address);
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            throw new ArgumentException("The SSH server must be a remote IP address.", nameof(address));
        return ConnectCoreAsync(profile, credentials, address.ToString(), address, cancellationToken);
    }

    private static async Task<SshTunnel> ConnectCoreAsync(
        SshProfile profile, SshCredentials credentials, string host, IPAddress? remoteAddress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(credentials);
        profile.Validate();

        PrivateKeyFile? key = null;
        SshClient? client = null;
        ForwardedPortLocal? forward = null;
        SshTunnel? tunnel = null;
        var hostKeyMismatch = false;
        try
        {
            AuthenticationMethod authentication = credentials switch
            {
                PasswordCredentials password => new PasswordAuthenticationMethod(profile.Username, password.Password),
                PrivateKeyCredentials privateKey => new PrivateKeyAuthenticationMethod(
                    profile.Username,
                    key = privateKey.Passphrase is null
                        ? new PrivateKeyFile(privateKey.Path)
                        : new PrivateKeyFile(privateKey.Path, privateKey.Passphrase)),
                PrivateKeyDataCredentials privateKey => new PrivateKeyAuthenticationMethod(
                    profile.Username, key = LoadPrivateKey(privateKey)),
                _ => throw new ArgumentException("Unsupported SSH credentials.", nameof(credentials))
            };

            var connection = new ConnectionInfo(host, profile.Port, profile.Username, authentication)
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            client = new SshClient(connection) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
            client.HostKeyReceived += (_, args) =>
            {
                args.CanTrust = HostKey.Matches(args.HostKey, profile.HostKeyFingerprint);
                hostKeyMismatch = !args.CanTrust;
            };

            forward = new ForwardedPortLocal(IPAddress.Loopback.ToString(), 0, "127.0.0.1", (uint)profile.RelayPort);
            tunnel = new SshTunnel(client, forward, key, remoteAddress, profile.Port);

            await ConnectAndStartForwardAsync(client, forward, cancellationToken).ConfigureAwait(false);
            return tunnel;
        }

        catch (Exception error)
        {
            if (tunnel is not null)
            {
                tunnel.Dispose();
            }
            else
            {
                try
                {
                    forward?.Dispose();
                }
                finally
                {
                    try
                    {
                        client?.Dispose();
                    }
                    finally
                    {
                        key?.Dispose();
                    }
                }
            }
            if (hostKeyMismatch && error is SshConnectionException)
                throw new SshHostKeyMismatchException(error);
            throw;
        }
    }

    internal static async Task ConnectAndStartForwardAsync(
        ISshClient client, ForwardedPort forward, CancellationToken cancellationToken)
    {
        await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        client.AddForwardedPort(forward);
        forward.Start();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static PrivateKeyFile LoadPrivateKey(PrivateKeyDataCredentials credentials)
    {
        using var stream = credentials.Open();
        return credentials.Passphrase is null
            ? new PrivateKeyFile(stream)
            : new PrivateKeyFile(stream, credentials.Passphrase);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _client.ErrorOccurred -= OnError;
        _forward.Exception -= OnError;
        try
        {
            _forward.Dispose();
        }
        finally
        {
            try
            {
                _client.Dispose();
            }
            finally
            {
                _key?.Dispose();
            }
        }

    }

    private void OnError(object? sender, ExceptionEventArgs args)
    {
        Volatile.Write(ref _lastError, args.Exception);
        ErrorOccurred?.Invoke(this, args);
    }
}
