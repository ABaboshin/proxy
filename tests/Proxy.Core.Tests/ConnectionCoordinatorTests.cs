using System.Net;
using System.Net.Sockets;
using System.IO.Pipes;
using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Principal;
using Proxy.Core;
using Proxy.Service;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Proxy.Core.Tests;

public class ConnectionCoordinatorTests
{
    [Theory]
    [InlineData(AuthenticationKind.Password)]
    [InlineData(AuthenticationKind.PrivateKey)]
    public async Task WithoutVpnConnectsOnlySshAndReversePortsAndDoesNotRequireVpnSettings(AuthenticationKind authentication)
    {
        using var endpoints = new RemoteListeners();
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        var key = new byte[] { 1, 2, 3 };
        var request = endpoints.Request() with
        {
            Credentials = authentication == AuthenticationKind.Password ? Request().Credentials :
                new(AuthenticationKind.PrivateKey, PrivateKey: key)
        };
        await using var pipe = new MemoryStream();
        await PipeProtocol.WriteAsync(pipe, new ServiceRequest("connect", request), CancellationToken.None);
        pipe.Position = 0;
        var decoded = await PipeProtocol.ReadAsync<ServiceRequest>(pipe, CancellationToken.None);
        var status = await coordinator.ConnectAsync(decoded.Connection!, CancellationToken.None, Environment.ProcessId);
        try
        {
            Assert.Equal(ConnectionState.Connected, status.State);
            Assert.True(status.WithoutVpn);
            Assert.True(status.SupportsWithoutVpn);
            Assert.False(status.KillSwitchArmed);
            Assert.Null(status.Throughput);
            Assert.NotNull(status.ReversePorts);
            Assert.False(operations.ForwardRelay);
            Assert.Null(operations.RoutingRequest);
            Assert.Equal(["resolve", "ssh", "reverse"], operations.Events);
            var log = await coordinator.LogAsync(CancellationToken.None);
            Assert.Contains("без VPN — только SSH, CMD и VNC", log);
            Assert.DoesNotContain("Защита включена", log);
            Assert.DoesNotContain("Запуск маршрутизации", log);
            Assert.DoesNotContain("Локальный порт SSH-переадресации", log);
            if (authentication == AuthenticationKind.PrivateKey)
                Assert.Equal(new byte[3], decoded.Connection!.Credentials.PrivateKey);
        }
        finally
        {
            var disconnected = await coordinator.DisconnectAsync(CancellationToken.None);
            Assert.Equal(ConnectionState.Disconnected, disconnected.State);
            Assert.False(disconnected.KillSwitchArmed);
        }
        Assert.Equal(["resolve", "ssh", "reverse", "stop-ssh"], operations.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutVpnStartupFailureDoesNotArmProtectionAndClosesSshIfOpened(bool failReverse)
    {
        using var endpoints = new RemoteListeners();
        var operations = new FakeOperations { FailSsh = !failReverse, ReverseError = failReverse ? new SshException("private server message") : null };
        var coordinator = new ConnectionCoordinator(operations);
        var status = await coordinator.ConnectAsync(endpoints.Request(), CancellationToken.None, Environment.ProcessId);
        Assert.Equal(ConnectionState.Disconnected, status.State);
        Assert.False(status.KillSwitchArmed);
        Assert.Null(status.ReversePorts);
        Assert.NotNull(status.Error);
        Assert.Equal(failReverse ? ["resolve", "ssh", "reverse", "stop-ssh"] : new[] { "resolve", "ssh" }, operations.Events);
        Assert.DoesNotContain("private server message", await coordinator.LogAsync(CancellationToken.None));
    }

    [Fact]
    public async Task WithoutVpnSshLossDoesNotBlockInternetAndAllowsReconnection()
    {
        using var endpoints = new RemoteListeners();
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        Assert.Equal(ConnectionState.Connected,
            (await coordinator.ConnectAsync(endpoints.Request(), CancellationToken.None, Environment.ProcessId)).State);
        operations.Tunnel.Connected = false;
        var lost = await WaitForState(coordinator, ConnectionState.Disconnected);
        Assert.False(lost.KillSwitchArmed);
        Assert.NotNull(lost.Error);
        Assert.Null(lost.ReversePorts);
        Assert.Contains("Обычное подключение к интернету не изменялось", await coordinator.LogAsync(CancellationToken.None));
        operations.Tunnel.Connected = true;
        try
        {
            Assert.Equal(ConnectionState.Connected,
                (await coordinator.ConnectAsync(endpoints.Request(), CancellationToken.None, Environment.ProcessId)).State);
        }
        finally { await coordinator.DisconnectAsync(CancellationToken.None); }
        Assert.DoesNotContain("arm", operations.Events);
        Assert.DoesNotContain("route", operations.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutVpnSshCloseConnectionFailureIsLoggedAndAllowsReconnection(bool detectSshLoss)
    {
        using var endpoints = new RemoteListeners();
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        Assert.Equal(ConnectionState.Connected,
            (await coordinator.ConnectAsync(endpoints.Request(), CancellationToken.None, Environment.ProcessId)).State);
        operations.Tunnel.DisposeError = new AggregateException(
            new SshConnectionException("private credential", DisconnectReason.None),
            new SshConnectionException("private credential", DisconnectReason.None));
        ServiceStatus disconnected;
        if (detectSshLoss)
        {
            operations.Tunnel.Connected = false;
            disconnected = await WaitForState(coordinator, ConnectionState.Disconnected);
        }
        else
            disconnected = await coordinator.DisconnectAsync(CancellationToken.None);
        Assert.False(disconnected.KillSwitchArmed);
        Assert.Null(disconnected.ReversePorts);
        Assert.Equal(0, disconnected.RemoteAccessOwnerProcessId);
        Assert.Contains("повторное подключение разрешено", disconnected.Error);
        var log = await coordinator.LogAsync(CancellationToken.None);
        Assert.Contains("AggregateException -> SshConnectionException, причина None -> SshConnectionException, причина None", log);
        Assert.DoesNotContain("private credential", log);

        operations.Tunnel.DisposeError = null;
        operations.Tunnel.Connected = true;
        try
        {
            var reconnected = await coordinator.ConnectAsync(endpoints.Request(), CancellationToken.None, Environment.ProcessId);
            Assert.Equal(ConnectionState.Connected, reconnected.State);
            Assert.Null(reconnected.Error);
        }
        finally { await coordinator.DisconnectAsync(CancellationToken.None); }
        Assert.DoesNotContain("arm", operations.Events);
        Assert.DoesNotContain("route", operations.Events);
    }

    [Fact]
    public async Task WithoutVpnStartupFailureWithSshCloseConnectionFailureAllowsReconnection()
    {
        using var endpoints = new RemoteListeners();
        var operations = new FakeOperations { ReverseError = new InvalidOperationException() };
        operations.Tunnel.DisposeError = new SshConnectionException("private credential", DisconnectReason.None);
        var coordinator = new ConnectionCoordinator(operations);
        var failed = await coordinator.ConnectAsync(endpoints.Request(), CancellationToken.None, Environment.ProcessId);
        Assert.Equal(ConnectionState.Disconnected, failed.State);
        Assert.Contains("открытие обратных портов", failed.Error);
        Assert.Contains("Ошибка закрытия SSH без VPN", await coordinator.LogAsync(CancellationToken.None));
        operations.ReverseError = null;
        operations.Tunnel.DisposeError = null;
        try
        {
            Assert.Equal(ConnectionState.Connected,
                (await coordinator.ConnectAsync(endpoints.Request(), CancellationToken.None, Environment.ProcessId)).State);
        }
        finally { await coordinator.DisconnectAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task WithoutVpnMixedCleanupFailureRemainsFaulted()
    {
        using var endpoints = new RemoteListeners();
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        await coordinator.ConnectAsync(endpoints.Request(), CancellationToken.None, Environment.ProcessId);
        operations.Tunnel.DisposeError = new AggregateException(
            new SshConnectionException("connection failed", DisconnectReason.None), new InvalidOperationException());
        var status = await coordinator.DisconnectAsync(CancellationToken.None);
        Assert.Equal(ConnectionState.Faulted, status.State);
        Assert.Contains("InvalidOperationException", status.Error);
    }

    [Fact]
    public async Task VpnSshCloseConnectionFailureKeepsProtectionArmed()
    {
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        await coordinator.ConnectAsync(Request(), CancellationToken.None);
        operations.Tunnel.DisposeError = new SshConnectionException("connection failed", DisconnectReason.None);
        var status = await coordinator.DisconnectAsync(CancellationToken.None);
        Assert.Equal(ConnectionState.Blocked, status.State);
        Assert.True(status.KillSwitchArmed);
        Assert.DoesNotContain("disarm", operations.Events);
    }

    [Fact]
    public async Task WithoutVpnClosesSshWhenTheOwningTrayListenersDisappear()
    {
        using var endpoints = new RemoteListeners();
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        Assert.Equal(ConnectionState.Connected,
            (await coordinator.ConnectAsync(endpoints.Request(), CancellationToken.None, Environment.ProcessId)).State);
        endpoints.Dispose();
        var status = await WaitForState(coordinator, ConnectionState.Disconnected);
        Assert.False(status.KillSwitchArmed);
        Assert.Equal(0, status.RemoteAccessOwnerProcessId);
        Assert.Null(status.ReversePorts);
        Assert.Equal(["resolve", "ssh", "reverse", "stop-ssh"], operations.Events);
    }

    [Fact]
    public async Task WithoutVpnRequiresReverseAccessEndpoints()
    {
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        var status = await coordinator.ConnectAsync(Request() with { WithoutVpn = true }, CancellationToken.None);
        Assert.Equal(ConnectionState.Disconnected, status.State);
        Assert.Contains("проверка конфигурации", status.Error);
        Assert.Empty(operations.Events);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public async Task ReverseAccessCannotForwardAnotherProcessesListeners(int callerProcessId)
    {
        using var command = new TcpListener(IPAddress.Loopback, 0);
        using var viewer = new TcpListener(IPAddress.Loopback, 0);
        command.Start();
        viewer.Start();
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        var request = Request() with { RemoteAccess = new(((IPEndPoint)command.LocalEndpoint).Port, ((IPEndPoint)viewer.LocalEndpoint).Port) };
        var status = await coordinator.ConnectAsync(request, CancellationToken.None, callerProcessId);
        Assert.Equal(ConnectionState.Disconnected, status.State);
        Assert.Contains("UnauthorizedAccessException", status.Error);
        Assert.Empty(operations.Events);
        Assert.Equal(0, status.RemoteAccessOwnerProcessId);
    }

    [Fact]
    public async Task LosingTheTrayListenersClosesOnlyReverseAccessAndKeepsProxyConnected()
    {
        using var command = new TcpListener(IPAddress.Loopback, 0);
        using var viewer = new TcpListener(IPAddress.Loopback, 0);
        command.Start();
        viewer.Start();
        var operations = new FakeOperations();
        operations.Tunnel.Ports = new(45001, 45002);
        var coordinator = new ConnectionCoordinator(operations);
        var request = Request() with { RemoteAccess = new(((IPEndPoint)command.LocalEndpoint).Port, ((IPEndPoint)viewer.LocalEndpoint).Port) };
        try
        {
            var connected = await coordinator.ConnectAsync(request, CancellationToken.None, Environment.ProcessId);
            Assert.Equal(Environment.ProcessId, connected.RemoteAccessOwnerProcessId);
            Assert.Equal(operations.Tunnel.Ports, connected.ReversePorts);
            command.Stop();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            ServiceStatus status;
            do
            {
                await Task.Delay(20, timeout.Token);
                status = await coordinator.StatusAsync(timeout.Token);
            } while (status.RemoteAccessOwnerProcessId != 0);
            Assert.Equal(ConnectionState.Connected, status.State);
            Assert.Null(status.ReversePorts);
            Assert.True(operations.Tunnel.ReverseStopped);
            Assert.DoesNotContain("stop-ssh", operations.Events);
            Assert.Contains("прокси продолжает работать", await coordinator.LogAsync(timeout.Token));
        }
        finally
        {
            var disconnected = await coordinator.DisconnectAsync(CancellationToken.None);
            Assert.Equal(0, disconnected.RemoteAccessOwnerProcessId);
            Assert.Null(disconnected.ReversePorts);
        }
    }

    [Fact]
    public async Task BackgroundInterfaceCleanupMessagesRemainAvailableWhileDisconnected()
    {
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        const string message = "Не удалось удалить неиспользуемые интерфейсы туннеля (Win32Exception, код 5).";
        await Task.Run(() => operations.Report(message));
        Assert.Contains(message, await coordinator.LogAsync(CancellationToken.None));
        Assert.Equal(ConnectionState.Disconnected, (await coordinator.StatusAsync(CancellationToken.None)).State);
    }

    [Fact]
    public async Task ConnectAndExplicitDisconnectDisposeInSafeOrder()
    {
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        var connected = await coordinator.ConnectAsync(Request(), CancellationToken.None);
        Assert.Equal(ConnectionState.Connected, connected.State);
        Assert.True(connected.KillSwitchArmed);
        Assert.Equal(ConnectionState.Disconnected, (await coordinator.DisconnectAsync(CancellationToken.None)).State);
        Assert.Equal(["resolve", "arm", "ssh", "route", "stop-route", "stop-ssh", "disarm"], operations.Events);
        var log = await coordinator.LogAsync(CancellationToken.None);
        Assert.Contains($"Версия службы Proxy: {typeof(ConnectionCoordinator).Assembly.GetName().Version}", log);
        Assert.Contains("203.0.113.1:22", log);
        Assert.Contains("аутентификация — пароль", log);
        Assert.Contains("DNS=1.1.1.1 напрямую", log);
        Assert.Contains("172.29.0.1/30", log);
        Assert.Matches(@"Этап «подключение SSH» завершён за \d+ мс", log);
        Assert.Contains("защита выключена", log);
        Assert.DoesNotContain("password", log);
    }

    [Fact]
    public async Task ProfileLabelIsSingleLineAndRedacted()
    {
        var request = Request();
        request = request with { Profile = request.Profile with { Name = $"test {request.Credentials.Password}\r\nprofile" } };
        var coordinator = new ConnectionCoordinator(new FakeOperations());
        await coordinator.ConnectAsync(request, CancellationToken.None);
        var log = await coordinator.LogAsync(CancellationToken.None);
        Assert.Contains("Профиль: «test [скрыто] profile».", log);
        Assert.DoesNotContain(request.Credentials.Password!, log);
        await coordinator.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task FailureDetailsAreVisibleBeforeSlowCleanupCompletes()
    {
        var operations = new FakeOperations();
        operations.Tunnel.Connected = false;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        operations.Routing.HoldStop = release;
        var coordinator = new ConnectionCoordinator(operations);
        var connecting = coordinator.ConnectAsync(Request(), CancellationToken.None);
        try
        {
            var log = await coordinator.LogAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(connecting.IsCompleted);
            Assert.Contains("Ошибка подключения: проверка компонентов", log);
            Assert.Contains("SSH=отключён", log);
            Assert.Matches(@"прерван через \d+ мс; с начала подключения: \d+ мс; отмена запрошена: нет", log);
            Assert.True(log.IndexOf("Ошибка подключения:", StringComparison.Ordinal) <
                log.IndexOf("Остановка маршрутизации;", StringComparison.Ordinal));
        }
        finally
        {
            release.TrySetResult();
            await connecting;
            await coordinator.DisconnectAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AllAggregateFailureBranchesAreLoggedWithoutRawExceptionMessagesOrSecrets()
    {
        var request = Request();
        var operations = new FakeOperations
        {
            RoutingError = new AggregateException(
                new Win32Exception(5, "private credential"),
                new SingBoxStartupException($"startup: {request.Credentials.Password} {request.RelayUserId}", 42))
        };
        var coordinator = new ConnectionCoordinator(operations);
        await coordinator.ConnectAsync(request, CancellationToken.None);
        var log = await coordinator.LogAsync(CancellationToken.None);
        Assert.Contains("Win32Exception, код 5", log);
        Assert.Contains("код завершения 42", log);
        Assert.Contains("startup: [скрыто] [скрыто]", log);
        Assert.DoesNotContain("private credential", log);
        Assert.DoesNotContain(request.Credentials.Password!, log);
        Assert.DoesNotContain(request.RelayUserId.ToString(), log);
        await coordinator.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SocketFailuresIncludeTheSafeSystemErrorCode()
    {
        var operations = new FakeOperations { SshError = new SocketException(10061) };
        var coordinator = new ConnectionCoordinator(operations);
        await coordinator.ConnectAsync(Request(), CancellationToken.None);
        Assert.Contains("SocketException, ConnectionRefused, код 10061", await coordinator.LogAsync(CancellationToken.None));
        await coordinator.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Ipv4OnlyRequestSurvivesPipeAndReachesRouting()
    {
        await using var stream = new MemoryStream();
        await PipeProtocol.WriteAsync(stream, new ServiceRequest("connect", Request() with { Ipv4Only = true }), CancellationToken.None);
        stream.Position = 0;
        var request = await PipeProtocol.ReadAsync<ServiceRequest>(stream, CancellationToken.None);
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        Assert.NotNull(request.Connection);
        Assert.True(request.Connection.Ipv4Only);
        Assert.Equal(ConnectionState.Connected, (await coordinator.ConnectAsync(request.Connection, CancellationToken.None)).State);
        Assert.True(operations.RoutingRequest!.Ipv4Only);
        await coordinator.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StatusAndLogsRemainAvailableDuringDisconnectCleanup()
    {
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        await coordinator.ConnectAsync(Request(), CancellationToken.None);
        operations.Routing.HoldStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnect = coordinator.DisconnectAsync(CancellationToken.None);
        Assert.Equal(ConnectionState.Disconnecting,
            (await coordinator.StatusAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2))).State);
        Assert.Contains("Отключение начато", await coordinator.LogAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)));
        operations.Routing.HoldStop.SetResult();
        Assert.Equal(ConnectionState.Disconnected, (await disconnect.WaitAsync(TimeSpan.FromSeconds(2))).State);
    }

    [Fact]
    public async Task BusyRoutingLogDoesNotHideServiceEventsOrForwardPort()
    {
        var operations = new FakeOperations();
        operations.Routing.Log = new string('x', 40000) + " recent routing event";
        var coordinator = new ConnectionCoordinator(operations);
        await coordinator.ConnectAsync(Request(), CancellationToken.None);

        var log = await coordinator.LogAsync(CancellationToken.None);
        Assert.True(log.Length <= 32000);
        Assert.Contains("Локальный порт SSH-переадресации: 12345", log);
        Assert.Contains("Connection established", log);
        Assert.Contains("recent routing event", log);
        Assert.Contains("[Earlier log text discarded]", log);

        await coordinator.DisconnectAsync(CancellationToken.None);
        log = await coordinator.LogAsync(CancellationToken.None);
        Assert.True(log.Length <= 32000);
        Assert.Contains("Disconnected.", log);
        Assert.Contains("recent routing event", log);
    }

    [Fact]
    public async Task SshForwardErrorsAreLoggedWithoutExceptionMessages()
    {
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        await coordinator.ConnectAsync(Request(), CancellationToken.None);
        operations.Tunnel.Error = new InvalidOperationException("private credential");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string log;
        do
        {
            await Task.Delay(50, timeout.Token);
            log = await coordinator.LogAsync(timeout.Token);
        } while (!log.Contains("Ошибка SSH-переадресации", StringComparison.Ordinal));
        Assert.Contains("InvalidOperationException", log);
        Assert.DoesNotContain("private credential", log);
        await coordinator.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SlowTrafficSamplingDoesNotBlockDisconnect()
    {
        var operations = new FakeOperations();
        using var release = new ManualResetEventSlim();
        operations.Routing.BlockTraffic = release;
        var coordinator = new ConnectionCoordinator(operations);
        await coordinator.ConnectAsync(Request(), CancellationToken.None);
        try
        {
            await operations.Routing.TrafficStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(ConnectionState.Disconnected,
                (await coordinator.DisconnectAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2))).State);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task ConcurrentPipeRequestsCanInspectAndCancelConnection()
    {
        var operations = new FakeOperations { HoldSsh = true };
        var coordinator = new ConnectionCoordinator(operations);
        var server = new ServicePipeServer(coordinator, NullLogger<ServicePipeServer>.Instance);
        var name = $"Proxy.Test.{Guid.NewGuid():N}";
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = server.RunAsync(cancellation.Token, first => new NamedPipeServerStream(name, PipeDirection.InOut, 8,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None)));
        using var idle = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await idle.ConnectAsync(cancellation.Token);

        async Task<ServiceResponse> SendAsync(ServiceRequest request)
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(cancellation.Token);
            await PipeProtocol.WriteAsync(pipe, request, cancellation.Token);
            return await PipeProtocol.ReadAsync<ServiceResponse>(pipe, cancellation.Token);
        }

        var connecting = SendAsync(new ServiceRequest("connect", Request()));
        await operations.SshStarted.Task.WaitAsync(cancellation.Token);
        var status = await SendAsync(new ServiceRequest("status"));
        Assert.Equal(ConnectionState.Connecting, status.Status!.State);
        var log = await SendAsync(new ServiceRequest("log"));
        Assert.Contains("Подключение начато", log.Log);
        var disconnected = await SendAsync(new ServiceRequest("disconnect"));
        Assert.Equal(ConnectionState.Disconnected, disconnected.Status!.State);
        await connecting;
        var responses = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => SendAsync(new ServiceRequest("status"))));
        Assert.All(responses, response => Assert.Equal(ConnectionState.Disconnected, response.Status!.State));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task FailedSshStaysBlockedUntilExplicitDisconnect()
    {
        var operations = new FakeOperations { FailSsh = true };
        var coordinator = new ConnectionCoordinator(operations);
        var status = await coordinator.ConnectAsync(Request(), CancellationToken.None);
        Assert.Equal(ConnectionState.Blocked, status.State);
        Assert.True(status.KillSwitchArmed);
        Assert.Contains("подключение SSH", status.Error);
        Assert.Contains("InvalidOperationException", status.Error);
        Assert.Contains("Win32Exception, код 5", status.Error);
        var log = await coordinator.LogAsync(CancellationToken.None);
        Assert.Contains("подключение SSH", log);
        Assert.DoesNotContain("private credential", log);
        Assert.DoesNotContain("private credential", status.Error);
        Assert.DoesNotContain("disarm", operations.Events);
        await coordinator.DisconnectAsync(CancellationToken.None);
        Assert.Contains("disarm", operations.Events);
    }

    [Fact]
    public async Task SshFailureReportsSafeDisconnectReasonAndHostKeyMismatch()
    {
        var operations = new FakeOperations
        {
            SshError = new SshHostKeyMismatchException(
                new SshConnectionException("private credential", DisconnectReason.KeyExchangeFailed))
        };
        var coordinator = new ConnectionCoordinator(operations);
        var status = await coordinator.ConnectAsync(Request(), CancellationToken.None);
        Assert.Equal(ConnectionState.Blocked, status.State);
        Assert.Contains("отпечаток ключа сервера не совпадает", status.Error);
        Assert.Contains("KeyExchangeFailed", status.Error);
        Assert.DoesNotContain("private credential", status.Error);
        Assert.DoesNotContain("private credential", await coordinator.LogAsync(CancellationToken.None));
        await coordinator.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RoutingStartupLogIsRetainedWithCredentialsRedacted()
    {
        var request = Request();
        var operations = new FakeOperations
        {
            RoutingError = new SingBoxStartupException($"startup failed: {request.RelayUserId} {request.Credentials.Password}")
        };
        var coordinator = new ConnectionCoordinator(operations);
        var status = await coordinator.ConnectAsync(request, CancellationToken.None);
        var log = await coordinator.LogAsync(CancellationToken.None);
        Assert.Equal(ConnectionState.Blocked, status.State);
        Assert.Contains("подробности в журнале", status.Error);
        Assert.Contains("startup failed", log);
        Assert.DoesNotContain(request.RelayUserId.ToString(), log);
        Assert.DoesNotContain(request.Credentials.Password!, log);
        await coordinator.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task UnexpectedRoutingExitKeepsFilterArmed()
    {
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        await coordinator.ConnectAsync(Request(), CancellationToken.None);
        operations.Routing.Exit.TrySetResult(0);
        var status = await WaitForState(coordinator, ConnectionState.Blocked);
        Assert.True(status.KillSwitchArmed);
        Assert.Contains("routing process", status.Error);
        Assert.DoesNotContain("disarm", operations.Events);
        await coordinator.DisconnectAsync(CancellationToken.None);
        Assert.Contains("Код завершения sing-box: 0", await coordinator.LogAsync(CancellationToken.None));
    }

    [Fact]
    public async Task FilterFailureStopsRoutingButDoesNotDisarm()
    {
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        await coordinator.ConnectAsync(Request(), CancellationToken.None);
        operations.Filter.Failed.TrySetResult(new InvalidOperationException("firewall error"));
        var status = await WaitForState(coordinator, ConnectionState.Blocked);
        Assert.True(status.KillSwitchArmed);
        Assert.Contains("kill switch", status.Error);
        Assert.DoesNotContain("disarm", operations.Events);
        await coordinator.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SshLossStopsRoutingButLeavesKillSwitchArmed()
    {
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        await coordinator.ConnectAsync(Request(), CancellationToken.None);
        operations.Tunnel.Connected = false;
        var status = await WaitForState(coordinator, ConnectionState.Blocked);
        Assert.True(status.KillSwitchArmed);
        Assert.Contains("SSH", status.Error);
        Assert.DoesNotContain("disarm", operations.Events);
        await coordinator.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task FailedRoutingCleanupCannotDisarm()
    {
        var operations = new FakeOperations();
        operations.Routing.FailStop = true;
        var coordinator = new ConnectionCoordinator(operations);
        await coordinator.ConnectAsync(Request(), CancellationToken.None);
        var status = await coordinator.DisconnectAsync(CancellationToken.None);
        Assert.Equal(ConnectionState.Blocked, status.State);
        Assert.True(status.KillSwitchArmed);
        Assert.DoesNotContain("disarm", operations.Events);
    }

    [Fact]
    public async Task FailedArmCleanupIsReportedAsUnknown()
    {
        var operations = new FakeOperations { FailArmCleanup = true };
        var coordinator = new ConnectionCoordinator(operations);
        var status = await coordinator.ConnectAsync(Request(), CancellationToken.None);
        Assert.Equal(ConnectionState.Faulted, status.State);
        Assert.Null(status.KillSwitchArmed);
        Assert.Equal(ConnectionState.Faulted, (await coordinator.DisconnectAsync(CancellationToken.None)).State);
    }

    [Fact]
    public async Task InvalidInputFailsBeforeArmingAndPrivateKeyIsCleared()
    {
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        var key = new byte[] { 1, 2, 3 };
        var request = Request() with { RelayUserId = Guid.Empty, Credentials = new(AuthenticationKind.PrivateKey, PrivateKey: key) };
        var status = await coordinator.ConnectAsync(request, CancellationToken.None);
        Assert.Equal(ConnectionState.Disconnected, status.State);
        Assert.Contains("проверка конфигурации", status.Error);
        Assert.Empty(operations.Events);
        Assert.Equal(new byte[3], key);
    }

    [Fact]
    public async Task SuccessfulKeyAuthenticationClearsReceivedKeyBytes()
    {
        var operations = new FakeOperations();
        var coordinator = new ConnectionCoordinator(operations);
        var key = new byte[] { 1, 2, 3 };
        var request = Request() with { Credentials = new(AuthenticationKind.PrivateKey, PrivateKey: key) };
        Assert.Equal(ConnectionState.Connected, (await coordinator.ConnectAsync(request, CancellationToken.None)).State);
        Assert.Equal(new byte[3], key);
        await coordinator.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public void PipeAclAllowsInteractiveButNotRemoteOrNewInstances()
    {
        var security = ServicePipeServer.CreatePipeSecurity();
        var rules = security.GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>().ToArray();
        var interactive = rules.Single(rule =>
            ((SecurityIdentifier)rule.IdentityReference).IsWellKnown(WellKnownSidType.InteractiveSid));
        Assert.Equal(AccessControlType.Allow, interactive.AccessControlType);
        Assert.Equal((PipeAccessRights)0, interactive.PipeAccessRights & PipeAccessRights.CreateNewInstance);
        Assert.Contains(rules, rule => ((SecurityIdentifier)rule.IdentityReference).IsWellKnown(WellKnownSidType.NetworkSid) &&
                                       rule.AccessControlType == AccessControlType.Deny);
        Assert.True(Assert.IsType<SecurityIdentifier>(security.GetOwner(typeof(SecurityIdentifier))).IsWellKnown(WellKnownSidType.LocalSystemSid));
    }

    [Fact]
    public async Task PipeProtocolRejectsOversizedAndTruncatedMessages()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PipeProtocol.ReadAsync<ServiceRequest>(new MemoryStream([0xff, 0xff, 0x7f, 0]), CancellationToken.None));
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            PipeProtocol.ReadAsync<ServiceRequest>(new MemoryStream([4, 0, 0, 0, 123]), CancellationToken.None));
    }

    [Fact]
    public async Task ClientDoesNotSendCredentialsToNonSystemPipe()
    {
        var user = WindowsIdentity.GetCurrent().User!;
        if (user.IsWellKnown(WellKnownSidType.LocalSystemSid))
            return;
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(user, ServicePipeServer.ClientRights, AccessControlType.Allow));
        var name = $"Proxy.Test.{Guid.NewGuid():N}";
        using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security, HandleInheritability.None, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var accept = server.WaitForConnectionAsync(timeout.Token);
        var send = ProxyServiceClient.SendAsync(new ServiceRequest("connect", Request()), name, timeout.Token);
        await accept;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => send);
        var buffer = new byte[1];
        Assert.Equal(0, await server.ReadAsync(buffer, timeout.Token));
    }

    private static ConnectRequest Request() => new(
        new SshProfile("test", "example.test", 22, "user", "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"),
        Guid.NewGuid(), "172.29.0.1/30", "fd00:1234::1/126", "1.1.1.1",
        new ConnectionCredentials(AuthenticationKind.Password, Password: "password"));

    private sealed class RemoteListeners : IDisposable
    {
        private readonly TcpListener _command = new(IPAddress.Loopback, 0), _viewer = new(IPAddress.Loopback, 0);
        public RemoteListeners() { _command.Start(); _viewer.Start(); }
        public ConnectRequest Request() => ConnectionCoordinatorTests.Request() with
        {
            WithoutVpn = true,
            Profile = ConnectionCoordinatorTests.Request().Profile with { RelayPort = 0 },
            RelayUserId = Guid.Empty,
            Ipv4Address = "", Ipv6Address = "", DnsServer = "",
            RemoteAccess = new(((IPEndPoint)_command.LocalEndpoint).Port, ((IPEndPoint)_viewer.LocalEndpoint).Port)
        };
        public void Dispose() { _command.Stop(); _viewer.Stop(); }
    }

    private static async Task<ServiceStatus> WaitForState(ConnectionCoordinator coordinator, ConnectionState expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var status = await coordinator.StatusAsync(timeout.Token);
            if (status.State == expected)
                return status;
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class FakeOperations : IConnectionOperations
    {
        public event Action<string>? LogMessage;
        public void Report(string message) => LogMessage?.Invoke(message);
        public readonly List<string> Events = [];
        public bool FailSsh;
        public Exception? SshError;
        public Exception? RoutingError;
        public bool FailArmCleanup;
        public bool HoldSsh;
        public bool? ForwardRelay;
        public Exception? ReverseError;
        public readonly TaskCompletionSource SshStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConnectRequest? RoutingRequest;
        public FakeFilter Filter { get; }
        public FakeTunnel Tunnel { get; }
        public FakeRouting Routing { get; }

        public FakeOperations()
        {
            Filter = new FakeFilter(Events);
            Tunnel = new FakeTunnel(Events);
            Routing = new FakeRouting(Events);
        }
        public Task<IPAddress> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            Events.Add("resolve");
            return Task.FromResult(IPAddress.Parse("203.0.113.1"));
        }
        public IProtectedFilter Arm(IPAddress address, int port)
        {
            Events.Add("arm");
            if (FailArmCleanup)
                throw new AggregateException(new InvalidOperationException());
            return Filter;
        }
        public async Task<IProtectedTunnel> ConnectAsync(SshProfile profile, SshCredentials credentials, IPAddress address,
            CancellationToken cancellationToken, bool forwardRelay = true)
        {
            Events.Add("ssh");
            ForwardRelay = forwardRelay;
            Tunnel.HasLocalRelay = forwardRelay;
            SshStarted.TrySetResult();
            if (HoldSsh)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (SshError is not null || FailSsh)
                throw SshError ?? new InvalidOperationException("private credential", new Win32Exception(5));
            return Tunnel;
        }
        public Task StartReverseAccessAsync(IProtectedTunnel tunnel, ReverseAccessRequest request, CancellationToken cancellationToken)
        {
            Events.Add("reverse");
            if (ReverseError is not null)
                return Task.FromException(ReverseError);
            Tunnel.Ports ??= new(45001, 45002);
            return Task.CompletedTask;
        }
        public Task<IProtectedRouting> StartRoutingAsync(IProtectedTunnel tunnel, IProtectedFilter filter, ConnectRequest request,
            IPAddress address, IPAddress dnsServer, CancellationToken cancellationToken)
        {
            Events.Add("route");
            RoutingRequest = request;
            return RoutingError is not null
                ? Task.FromException<IProtectedRouting>(RoutingError)
                : Task.FromResult<IProtectedRouting>(Routing);
        }
    }

    private sealed class FakeFilter(List<string> events) : IProtectedFilter
    {
        public readonly TaskCompletionSource<Exception> Failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<string> LocalNetworks => [];
        public Task<Exception> Failure => Failed.Task;
        public void Dispose() => events.Add("disarm");
    }
    private sealed class FakeTunnel(List<string> events) : IProtectedTunnel
    {
        public ReverseAccessPorts? Ports;
        public bool ReverseStopped;
        public bool HasLocalRelay = true;
        public ReverseAccessPorts? ReversePorts => Ports;
        public void StopReverseAccess() { Ports = null; ReverseStopped = true; }
        public volatile bool Connected = true;
        public volatile Exception? Error;
        public Exception? DisposeError;
        public bool IsConnected => Connected;
        public uint LocalPort => HasLocalRelay ? 12345u : throw new InvalidOperationException("No relay in SSH-only mode.");
        public Exception? LastError => Error;
        public void Dispose()
        {
            events.Add("stop-ssh");
            if (DisposeError is not null)
                throw DisposeError;
        }
    }
    private sealed class FakeRouting(List<string> events) : IProtectedRouting
    {
        public readonly TaskCompletionSource<int> Exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool FailStop;
        public string Log = "routing log";
        public TaskCompletionSource? HoldStop;
        public ManualResetEventSlim? BlockTraffic;
        public readonly TaskCompletionSource TrafficStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<int> Completion => Exit.Task;
        public string GetLog() => Log;
        public (long Received, long Sent) GetTraffic()
        {
            TrafficStarted.TrySetResult();
            BlockTraffic?.Wait();
            return (0, 0);
        }
        public async ValueTask DisposeAsync()
        {
            events.Add("stop-route");
            if (HoldStop is not null)
                await HoldStop.Task;
            if (FailStop)
                throw new InvalidOperationException();
        }
    }
}
