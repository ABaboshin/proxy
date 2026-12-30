using System.Net;
using System.Runtime.ExceptionServices;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Proxy.Core;

public sealed class SshTunnel : IDisposable
{
    private readonly SshClient _client;
    private readonly ForwardedPortLocal? _forward;
    private readonly PrivateKeyFile? _key;
    private readonly List<ForwardedPortRemote> _reverse = [];
    private Exception? _lastError;
    private bool _disposed;

    private SshTunnel(SshClient client, ForwardedPortLocal? forward, PrivateKeyFile? key, IPAddress? remoteAddress, int remotePort)
    {
        _client = client;
        _forward = forward;
        _key = key;
        RemoteAddress = remoteAddress;
        RemotePort = remotePort;
        _client.ErrorOccurred += OnError;
        if (_forward is not null)
            _forward.Exception += OnError;
    }

    public bool IsConnected => !_disposed && _client.IsConnected && (_forward is null || _forward.IsStarted) &&
        (ReversePorts is null || _reverse.All(port => port.IsStarted));

    public IPAddress? RemoteAddress { get; }
    public int RemotePort { get; }

    public Exception? LastError => Volatile.Read(ref _lastError);
    public ReverseAccessPorts? ReversePorts { get; private set; }

    public event EventHandler<ExceptionEventArgs>? ErrorOccurred;

    public uint LocalPort
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_forward ?? throw new InvalidOperationException("The SSH session has no local relay forward.")).BoundPort;
        }
    }

    public static Task<SshTunnel> ConnectAsync(
        SshProfile profile, SshCredentials credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        IPAddress.TryParse(profile.Host, out var remoteAddress);
        return ConnectCoreAsync(profile, credentials, profile.Host, remoteAddress, true, cancellationToken);
    }

    public static Task<SshTunnel> ConnectToAddressAsync(
        SshProfile profile, SshCredentials credentials, IPAddress address,
        CancellationToken cancellationToken = default, bool forwardRelay = true)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(address);
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            throw new ArgumentException("The SSH server must be a remote IP address.", nameof(address));
        return ConnectCoreAsync(profile, credentials, address.ToString(), address, forwardRelay, cancellationToken);
    }

    private static async Task<SshTunnel> ConnectCoreAsync(
        SshProfile profile, SshCredentials credentials, string host, IPAddress? remoteAddress,
        bool forwardRelay, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(credentials);
        profile.Validate(requireRelay: forwardRelay);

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

            if (forwardRelay)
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
        ISshClient client, ForwardedPort? forward, CancellationToken cancellationToken)
    {
        await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (forward is not null)
        {
            client.AddForwardedPort(forward);
            forward.Start();
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static PrivateKeyFile LoadPrivateKey(PrivateKeyDataCredentials credentials)
    {
        using var stream = credentials.Open();
        return credentials.Passphrase is null
            ? new PrivateKeyFile(stream)
            : new PrivateKeyFile(stream, credentials.Passphrase);
    }

    public async Task StartReverseAccessAsync(int commandPort, int vncPort, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (commandPort is < 1 or > 65535 || vncPort is < 1 or > 65535 || commandPort == vncPort)
            throw new ArgumentException("Distinct local command and VNC ports are required.");
        if (_reverse.Count != 0)
            throw new InvalidOperationException("Reverse forwarding has already been configured.");
        try
        {
            await Task.Run(() =>
            {
                foreach (var target in new[] { commandPort, vncPort })
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var forward = new ForwardedPortRemote(IPAddress.Loopback, 0, IPAddress.Loopback, (uint)target);
                    _reverse.Add(forward);
                    forward.Exception += OnError;
                    _client.AddForwardedPort(forward);
                    forward.Start();
                    if (!forward.IsStarted || forward.BoundPort is 0 or > 65535)
                        throw new InvalidOperationException("The SSH server did not allocate a reverse port.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (_reverse[0].BoundPort == _reverse[1].BoundPort)
                    throw new InvalidOperationException("The SSH server allocated duplicate reverse ports.");
                ReversePorts = new(_reverse[0].BoundPort, _reverse[1].BoundPort);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            try { StopReverseAccess(); }
            catch (Exception cleanupError) { throw new AggregateException(error, cleanupError); }
            throw;
        }
    }

    public void StopReverseAccess()
    {
        ReversePorts = null;
        var errors = new List<Exception>();
        foreach (var forward in _reverse)
        {
            forward.Exception -= OnError;
            try { forward.Dispose(); }
            catch (Exception error) { errors.Add(error); }
        }
        if (errors.Count != 0)
            throw new AggregateException("Could not close the reverse SSH ports.", errors);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _client.ErrorOccurred -= OnError;
        if (_forward is not null)
            _forward.Exception -= OnError;
        DisposeResources(StopReverseAccess, () => _forward?.Dispose(), _client.Dispose, () => _key?.Dispose());
    }

    internal static void DisposeResources(params Action[] dispose)
    {
        var errors = new List<Exception>();
        foreach (var action in dispose)
        {
            try { action(); }
            catch (Exception error) { errors.Add(error); }
        }
        if (errors.Count == 1)
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors.Count > 1)
            throw new AggregateException("Could not close all SSH resources.", errors);
    }

    private void OnError(object? sender, ExceptionEventArgs args)
    {
        Volatile.Write(ref _lastError, args.Exception);
        ErrorOccurred?.Invoke(this, args);
    }
}
