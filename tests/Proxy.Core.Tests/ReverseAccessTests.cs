using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;
using Proxy.Core;
using Proxy.Tray;

namespace Proxy.Core.Tests;

public class ReverseAccessTests
{
    [Fact]
    public async Task OwnershipCheckAcceptsAHalfClosedCommandInputStream()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        var accepting = listener.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var server = await accepting;
        client.Client.Shutdown(SocketShutdown.Send);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await server.GetStream().ReadAsync(new byte[1], timeout.Token));
        Assert.True(WindowsTcpOwnership.IsPeer(server, Environment.ProcessId));
        Assert.False(WindowsTcpOwnership.IsPeer(server, int.MaxValue));
    }

    [Fact]
    public async Task LoopbackGatewayAcceptsOnlyTheExpectedProcessAndStopsAllSessions()
    {
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new LoopbackSessionServer(Environment.ProcessId, async (_, token) =>
        {
            admitted.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { stopped.SetResult(); }
        }, _ => { });
        await using (server)
        {
            WindowsTcpOwnership.RequireListener(server.Port, Environment.ProcessId);
            Assert.Throws<UnauthorizedAccessException>(() => WindowsTcpOwnership.RequireListener(server.Port, int.MaxValue));
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, server.Port);
            await admitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await server.DisposeAsync();
    }

    [Fact]
    public async Task LoopbackGatewayRejectsConnectionsFromAnotherProcess()
    {
        var log = new ConcurrentQueue<string>();
        var handled = false;
        await using var server = new LoopbackSessionServer(int.MaxValue, (_, _) =>
        {
            handled = true;
            return Task.CompletedTask;
        }, log.Enqueue);
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], timeout.Token));
        Assert.False(handled);
        Assert.Contains(log, line => line.Contains("отправитель не является службой"));
    }

    [Fact]
    public async Task CommandStreamFlushesWhileOpenAndDrainsOutputOnInputEnd()
    {
        await using var server = new LoopbackSessionServer(Environment.ProcessId, RemoteDesktopSession.RunCommandAsync, _ => { });
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client.GetStream(), Encoding.UTF8, leaveOpen: true);
        await writer.WriteLineAsync("echo FIRST_REVERSE_MARKER");
        var text = new StringBuilder();
        while (!text.ToString().Contains("FIRST_REVERSE_MARKER"))
        {
            var line = await reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            text.AppendLine(line);
        }
        await writer.WriteAsync("echo LAST_REVERSE_MARKER\r\nexit\r\n");
        await writer.FlushAsync(timeout.Token);
        client.Client.Shutdown(SocketShutdown.Send);
        text.Append(await reader.ReadToEndAsync(timeout.Token));
        Assert.Contains("LAST_REVERSE_MARKER", text.ToString());
    }

    [Fact]
    public async Task CommandCancellationKillsItsOwnChildProcess()
    {
        var server = new LoopbackSessionServer(Environment.ProcessId, RemoteDesktopSession.RunCommandAsync, _ => { });
        await using (server)
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, server.Port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client.GetStream(), Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync("powershell.exe -NoLogo -NoProfile -Command \"Write-Output ('CHILD_PID=' + $PID); Start-Sleep -Seconds 90\"");
            int processId;
            while (true)
            {
                var line = await reader.ReadLineAsync(timeout.Token);
                Assert.NotNull(line);
                var marker = line.LastIndexOf("CHILD_PID=", StringComparison.Ordinal);
                if (marker >= 0 && int.TryParse(line[(marker + 10)..], out processId))
                    break;
            }
            using var child = Process.GetProcessById(processId);
            await server.DisposeAsync();
            await child.WaitForExitAsync(timeout.Token);
            Assert.True(child.HasExited);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task VncBackendUsesTheSessionPasswordAndChecksAuthenticationResult(uint result)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        var accepting = listener.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var backend = await accepting;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stream = backend.GetStream();
        var authenticating = VncAuthentication.AuthenticateBackendAsync(client.GetStream(), "test1234", timeout.Token);
        await stream.WriteAsync("RFB 003.008\n"u8.ToArray(), timeout.Token);
        var version = new byte[12];
        await stream.ReadExactlyAsync(version, timeout.Token);
        Assert.Equal("RFB 003.008\n", Encoding.ASCII.GetString(version));
        await stream.WriteAsync(new byte[] { 1, 2 }, timeout.Token);
        var choice = new byte[1];
        await stream.ReadExactlyAsync(choice, timeout.Token);
        Assert.Equal(2, choice[0]);
        var challenge = Enumerable.Range(1, 16).Select(value => (byte)value).ToArray();
        await stream.WriteAsync(challenge, timeout.Token);
        var response = new byte[16];
        await stream.ReadExactlyAsync(response, timeout.Token);
        var des = new DesEngine();
        des.Init(true, new KeyParameter(new byte[] { 0x2e, 0xa6, 0xce, 0x2e, 0x8c, 0x4c, 0xcc, 0x2c }));
        var expected = new byte[16];
        des.ProcessBlock(challenge, 0, expected, 0);
        des.ProcessBlock(challenge, 8, expected, 8);
        Assert.Equal(expected, response);
        var status = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(status, result);
        await stream.WriteAsync(status, timeout.Token);
        if (result == 0) await authenticating;
        else await Assert.ThrowsAsync<UnauthorizedAccessException>(() => authenticating);
    }

    [Fact]
    public async Task VncBackendRefusesAnUnexpectedUnauthenticatedServer()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        var accepting = listener.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var backend = await accepting;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var authenticating = VncAuthentication.AuthenticateBackendAsync(client.GetStream(), "test1234", timeout.Token);
        await backend.GetStream().WriteAsync("RFB 003.008\n"u8.ToArray(), timeout.Token);
        await backend.GetStream().ReadExactlyAsync(new byte[12], timeout.Token);
        await backend.GetStream().WriteAsync(new byte[] { 1, 1 }, timeout.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => authenticating);
    }

    [Fact]
    public async Task TrustedVncViewerNegotiatesRfb38WithoutAnAdditionalPassword()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var viewer = new TcpClient(AddressFamily.InterNetwork);
        var accepting = listener.AcceptTcpClientAsync();
        await viewer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var server = await accepting;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var handshake = VncAuthentication.AcceptTrustedViewerAsync(server.GetStream(), timeout.Token);
        var version = new byte[12];
        await viewer.GetStream().ReadExactlyAsync(version, timeout.Token);
        await viewer.GetStream().WriteAsync(version, timeout.Token);
        var methods = new byte[2];
        await viewer.GetStream().ReadExactlyAsync(methods, timeout.Token);
        Assert.Equal(new byte[] { 1, 1 }, methods);
        await viewer.GetStream().WriteAsync(new byte[] { 1 }, timeout.Token);
        var result = new byte[4];
        await viewer.GetStream().ReadExactlyAsync(result, timeout.Token);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(result));
        await handshake;
    }
}
