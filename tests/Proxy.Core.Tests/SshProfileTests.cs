using System.Net;
using System.Reflection;
using Proxy.Core;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace Proxy.Core.Tests;

public class SshProfileTests
{
    private static readonly string Fingerprint = "SHA256:" + new string('A', 43);
    private static SshProfile ValidProfile() => new("Home", "example.com", 22, "user", Fingerprint);

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void RejectsInvalidSshPort(int port)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => (ValidProfile() with { Port = port }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (ValidProfile() with { Port = port }).Validate(requireRelay: false));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void RejectsInvalidRelayPort(int port)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => (ValidProfile() with { RelayPort = port }).Validate());
        (ValidProfile() with { RelayPort = port }).Validate(requireRelay: false);
    }

    [Fact]
    public void RejectsMissingHostKey() =>
        Assert.Throws<ArgumentException>(() => (ValidProfile() with { HostKeyFingerprint = "" }).Validate());

    [Fact]
    public void CredentialsDoNotIncludeSecretsInTheirStringRepresentation()
    {
        Assert.DoesNotContain("secret", new PasswordCredentials("secret").ToString());
        Assert.DoesNotContain("secret", new PrivateKeyCredentials("key", "secret").ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CanceledConnectDoesNotRegisterAForwardOnAnUnopenedSession(bool forwardRelay)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SshTunnel.ConnectToAddressAsync(ValidProfile() with { RelayPort = forwardRelay ? 18080 : 0 }, new PasswordCredentials("password"),
                IPAddress.Parse("203.0.113.1"), cancellation.Token, forwardRelay));
    }

    [Fact]
    public async Task SshOnlyConnectDoesNotAttachOrStartALocalRelayForward()
    {
        var client = DispatchProxy.Create<ISshClient, RecordingSshClient>();
        var recording = (RecordingSshClient)client;
        recording.Connected.SetResult();
        await SshTunnel.ConnectAndStartForwardAsync(client, null, CancellationToken.None);
        Assert.Equal(["connect"], recording.Events);
    }

    [Fact]
    public void SshCleanupAttemptsAllResourcesAndPreservesMultipleFailures()
    {
        var events = new List<string>();
        var sshError = new SshConnectionException("connection failed", DisconnectReason.None);
        var otherError = new InvalidOperationException();
        var result = Assert.Throws<AggregateException>(() => SshTunnel.DisposeResources(
            () => { events.Add("reverse"); throw sshError; },
            () => { events.Add("client"); throw otherError; },
            () => events.Add("key")));
        Assert.Equal(["reverse", "client", "key"], events);
        Assert.Equal([sshError, otherError], result.InnerExceptions);
    }

    [Fact]
    public async Task ForwardIsRegisteredOnlyAfterSshConnectCompletes()
    {
        var client = DispatchProxy.Create<ISshClient, RecordingSshClient>();
        var recording = (RecordingSshClient)client;
        using var forward = new RecordingForward(recording.Events);

        var starting = SshTunnel.ConnectAndStartForwardAsync(client, forward, CancellationToken.None);
        Assert.Equal(["connect"], recording.Events);
        recording.Connected.SetResult();
        await starting;
        Assert.Equal(["connect", "attach", "start"], recording.Events);
    }

    public class RecordingSshClient : DispatchProxy
    {
        public readonly List<string> Events = [];
        public readonly TaskCompletionSource Connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            nameof(ISshClient.ConnectAsync) => Connect(),
            nameof(ISshClient.AddForwardedPort) => Attach(),
            _ => throw new NotSupportedException(method?.Name)
        };

        private Task Connect()
        {
            Events.Add("connect");
            return Connected.Task;
        }

        private object? Attach()
        {
            if (!Connected.Task.IsCompletedSuccessfully)
                throw new InvalidOperationException("SSH is not connected.");
            Events.Add("attach");
            return null;
        }
    }

    private sealed class RecordingForward(List<string> events)
        : ForwardedPortLocal("127.0.0.1", 0, "127.0.0.1", 18080)
    {
        public override void Start() => events.Add("start");
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    public void RejectsLocalSshEndpointsForRouting(string address)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<ArgumentException>(() =>
        {
            _ = SshTunnel.ConnectToAddressAsync(
                ValidProfile(), new PasswordCredentials("password"), IPAddress.Parse(address), cancellation.Token);
        });
    }
}
