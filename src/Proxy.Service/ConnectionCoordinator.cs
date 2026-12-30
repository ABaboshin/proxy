using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Security.Cryptography;
using System.ComponentModel;
using Proxy.Core;
using Renci.SshNet.Common;

namespace Proxy.Service;

internal sealed class ConnectionCoordinator
{
    private readonly IConnectionOperations operations;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<string> _log = new();
    private readonly object _logLock = new();
    private readonly object _connectionLock = new();
    private string? _previousRoutingLog;
    private CancellationTokenSource? _pendingConnect;
    private ServiceStatus _statusSnapshot = new(ConnectionState.Disconnected, null, false, null)
    { ServiceProcessId = Environment.ProcessId, SupportsWithoutVpn = true };
    private int _remoteAccessOwnerProcessId;
    private ReverseAccessRequest? _remoteAccessRequest;
    private IProtectedFilter? _filter;
    private IProtectedTunnel? _tunnel;
    private IProtectedRouting? _routing;
    private CancellationTokenSource? _monitorCancellation;
    private Task? _monitor;
    private ConnectionState _state = ConnectionState.Disconnected;
    private string? _profile;
    private string? _error;
    private string? _cleanupError;
    private bool _filterStateUnknown;
    private ThroughputState? _throughput;
    private bool _withoutVpn;

    public ConnectionCoordinator(IConnectionOperations operations)
    {
        this.operations = operations;
        operations.LogMessage += AppendLog;
    }

    public async Task<ServiceStatus> ConnectAsync(ConnectRequest request, CancellationToken cancellationToken, int callerProcessId = 0)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            lock (_connectionLock)
            {
                if (_pendingConnect is not null)
                    throw new InvalidOperationException("A connection attempt is already in progress.");
                _pendingConnect = connectCancellation;
            }
            await _gate.WaitAsync(connectCancellation.Token).ConfigureAwait(false);
            try
            {
                if (_state != ConnectionState.Disconnected)
                    throw new InvalidOperationException("Disconnect the existing session first.");
                _state = ConnectionState.Connecting;
                _withoutVpn = request.WithoutVpn;
                _error = null;
                PublishStatus();
                AppendLog("Подключение начато.");
                AppendLog($"Версия службы Proxy: {typeof(ConnectionCoordinator).Assembly.GetName().Version}; PID={Environment.ProcessId}; Windows {Environment.OSVersion.Version}.");
                var started = Stopwatch.GetTimestamp();
                var stageStarted = started;
                var stage = "проверка конфигурации";
                void NextStage(string next, string message)
                {
                    AppendLog($"Этап «{stage}» завершён за {Stopwatch.GetElapsedTime(stageStarted).TotalMilliseconds:F0} мс.");
                    stage = next;
                    stageStarted = Stopwatch.GetTimestamp();
                    AppendLog(message);
                }
                try
                {
                    Validate(request, out var dns);
                    if (request.RemoteAccess is { } remote)
                    {
                        if (callerProcessId <= 0)
                            throw new UnauthorizedAccessException("The initiating tray process could not be identified.");
                        WindowsTcpOwnership.RequireListener(remote.CommandPort, callerProcessId);
                        WindowsTcpOwnership.RequireListener(remote.VncPort, callerProcessId);
                        _remoteAccessOwnerProcessId = callerProcessId;
                        _remoteAccessRequest = remote;
                    }
                    ArgumentNullException.ThrowIfNull(request.Profile);
                    _profile = request.Profile.Name;
                    PublishStatus();
                    AppendLog(RedactCredentials($"Профиль: «{request.Profile.Name.ReplaceLineEndings(" ")}».", request));
                    AppendLog($"Параметры: аутентификация — {(request.Credentials.Kind == AuthenticationKind.Password ? "пароль" : "закрытый ключ")}; " +
                        (request.WithoutVpn ? "без VPN — только SSH, CMD и VNC; маршруты, настройки DNS, сетевые интерфейсы и брандмауэр не изменяются." :
                        $"TUN IPv4={request.Ipv4Address}, IPv6={request.Ipv6Address}; сайты — {(request.Ipv4Only ? "только IPv4" : "IPv4 и IPv6")}; DNS={dns} напрямую через UDP/53."));
                    if (request.WithoutVpn)
                    {
                        lock (_logLock) _previousRoutingLog = null;
                    }
                    NextStage("определение адреса SSH-сервера", "Определение адреса SSH-сервера.");
                    var address = await operations.ResolveAsync(request.Profile.Host, connectCancellation.Token).ConfigureAwait(false);
                    AppendLog($"Выбран адрес SSH-сервера: {new IPEndPoint(address, request.Profile.Port)}.");
                    connectCancellation.Token.ThrowIfCancellationRequested();
                    if (!request.WithoutVpn)
                    {
                        NextStage("настройка защиты", "Настройка защиты.");
                        try { _filter = operations.Arm(address, request.Profile.Port); }
                        catch (AggregateException)
                        {
                            _filterStateUnknown = true;
                            _cleanupError = "Kill-switch setup cleanup failed; its state is unknown.";
                            throw;
                        }
                        AppendLog($"Защита включена; локальных подсетей в обход туннеля: {_filter.LocalNetworks.Count}.");
                        PublishStatus();
                    }
                    connectCancellation.Token.ThrowIfCancellationRequested();
                    NextStage("подключение SSH", "Подключение SSH.");
                    using var key = request.Credentials.Kind == AuthenticationKind.PrivateKey
                        ? new PrivateKeyDataCredentials(request.Credentials.PrivateKey!, request.Credentials.Passphrase)
                        : null;
                    SshCredentials credentials = key is not null ? key : new PasswordCredentials(request.Credentials.Password!);
                    _tunnel = await operations.ConnectAsync(request.Profile, credentials, address, connectCancellation.Token,
                        forwardRelay: !request.WithoutVpn).ConfigureAwait(false);
                    if (!request.WithoutVpn)
                    {
                        AppendLog($"Локальный порт SSH-переадресации: {_tunnel.LocalPort}.");
                        AppendLog($"SSH подключён; переадресация 127.0.0.1:{_tunnel.LocalPort} → 127.0.0.1:{request.Profile.RelayPort} на сервере.");
                    }
                    else
                        AppendLog("SSH подключён без локальной переадресации ретранслятора VPN.");
                    if (request.RemoteAccess is { } endpoints)
                    {
                        NextStage("открытие обратных портов", "Открытие обратных портов CMD и VNC.");
                        await operations.StartReverseAccessAsync(_tunnel, endpoints, connectCancellation.Token).ConfigureAwait(false);
                    }
                    if (!request.WithoutVpn)
                    {
                        NextStage("запуск маршрутизации", "Запуск маршрутизации.");
                        try
                        {
                            if (_filter is null || dns is null)
                                throw new InvalidOperationException("VPN startup requires the kill switch and DNS configuration.");
                            _routing = await operations.StartRoutingAsync(_tunnel, _filter, request, address, dns, connectCancellation.Token).ConfigureAwait(false);
                        }
                        catch (AggregateException)
                        {
                            _cleanupError = "Routing startup cleanup failed; the kill switch remains armed.";
                            throw;
                        }
                    }
                    NextStage("проверка компонентов", request.WithoutVpn ? "Проверка SSH и обратных портов; VPN не включён." :
                        "Проверка состояния SSH, маршрутизации и защиты.");
                    AppendLog($"Компоненты: SSH={(_tunnel.IsConnected ? "подключён" : "отключён")}; " +
                        $"маршрутизация={(_routing is null ? "не используется" : _routing.Completion.Status.ToString())}; " +
                        $"монитор защиты={(_filter is null ? "не используется" : _filter.Failure.Status.ToString())}.");
                    if (!_tunnel.IsConnected || _routing?.Completion.IsCompleted == true || _filter?.Failure.IsCompleted == true ||
                        (request.RemoteAccess is not null && _tunnel.ReversePorts is null))
                        throw new InvalidOperationException("A connection component failed during startup.");
                    connectCancellation.Token.ThrowIfCancellationRequested();
                    _state = ConnectionState.Connected;
                    _throughput = request.WithoutVpn ? null : ThroughputState.Learning;
                    PublishStatus();
                    AppendLog("Connection established.");
                    AppendLog($"Проверка компонентов завершена; подключение установлено за {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} мс.");
                    _monitorCancellation = new CancellationTokenSource();
                    _monitor = MonitorAsync(_tunnel, _routing, _filter, _monitorCancellation.Token);
                }
                catch (Exception error)
                {
                    var failure = $"Ошибка подключения: {stage} ({DescribeException(error)}).";
                    AppendLog(failure);
                    AppendLog($"Этап «{stage}» прерван через {Stopwatch.GetElapsedTime(stageStarted).TotalMilliseconds:F0} мс; " +
                        $"с начала подключения: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} мс; отмена запрошена: {(connectCancellation.IsCancellationRequested ? "да" : "нет")}.");
                    await StopComponentsAsync().ConfigureAwait(false);
                    _state = _filterStateUnknown || (_withoutVpn && _cleanupError is not null) ? ConnectionState.Faulted :
                        _filter is null ? ConnectionState.Disconnected : ConnectionState.Blocked;
                    if (_filter is null && !_filterStateUnknown)
                        _profile = null;
                    _remoteAccessOwnerProcessId = 0;
                    _remoteAccessRequest = null;
                    _error = _cleanupError ?? failure;
                    PublishStatus();
                    AppendLog($"Состояние после ошибки: {_state}; защита: {(_filterStateUnknown ? "неизвестно" : _filter is not null ? "остаётся включённой до явного отключения" : "выключена")}.");
                    foreach (var current in ExceptionChain(error))
                    {
                        if (current is SingBoxStartupException startup && !string.IsNullOrWhiteSpace(startup.Log))
                            AppendLog($"sing-box: {RedactCredentials(startup.Log, request)}");
                    }
                    if (_cleanupError is not null)
                        AppendLog(_cleanupError);
                }
                return CurrentStatus();
            }
            finally { _gate.Release(); }
        }
        finally
        {
            lock (_connectionLock)
            {
                if (ReferenceEquals(_pendingConnect, connectCancellation))
                    _pendingConnect = null;
            }
            if (request.Credentials?.PrivateKey is { } data)
                CryptographicOperations.ZeroMemory(data);
        }
    }

    private static string DescribeException(Exception error)
    {
        var types = new List<string>();
        foreach (var current in ExceptionChain(error))
        {
            var name = current.GetType().Name;
            types.Add(current switch
            {
                SshHostKeyMismatchException => $"{name}, отпечаток ключа сервера не совпадает с профилем",
                SshConnectionException ssh => $"{name}, причина {ssh.DisconnectReason}",
                SshAuthenticationException => $"{name}, сервер отклонил аутентификацию SSH",
                SingBoxStartupException startup => $"{name}, код завершения {startup.ExitCode?.ToString() ?? "не получен"}, подробности в журнале",
                SocketException socket => $"{name}, {socket.SocketErrorCode}, код {socket.NativeErrorCode}",
                Win32Exception native => $"{name}, код {native.NativeErrorCode} ({new Win32Exception(native.NativeErrorCode).Message})",
                TimeoutException => $"{name}, истекло время ожидания",
                OperationCanceledException => $"{name}, операция отменена",
                FileNotFoundException => $"{name}, не найден требуемый файл",
                UnauthorizedAccessException => $"{name}, недостаточно прав доступа",
                IOException io => $"{name}, HResult=0x{io.HResult:X8}",
                InvalidOperationException invalid => invalid.Message switch
                {
                    "The configured tunnel interface name is already in use." =>
                        $"{name}, имя интерфейса туннеля уже занято",
                    "The configured tunnel interface is missing, ambiguous, or not up." =>
                        $"{name}, интерфейс туннеля отсутствует или не активен",
                    "The tunnel interface does not have the configured addresses." =>
                        $"{name}, адреса интерфейса туннеля не совпадают с настройками",
                    "The tunnel interface identity changed." =>
                        $"{name}, изменился идентификатор интерфейса туннеля",
                    "The routing process exited during tunnel verification." =>
                        $"{name}, sing-box завершился во время проверки интерфейса",
                    "A connection component failed during startup." =>
                        $"{name}, один из компонентов завершился во время подключения",
                    _ => name
                },
                _ => name
            });
        }
        return string.Join(" -> ", types);
    }

    private static IEnumerable<Exception> ExceptionChain(Exception error)
    {
        var pending = new Stack<Exception>();
        pending.Push(error);
        for (var count = 0; pending.Count != 0 && count < 8; count++)
        {
            var current = pending.Pop();
            yield return current;
            if (current is AggregateException aggregate)
            {
                for (var index = aggregate.InnerExceptions.Count - 1; index >= 0; index--)
                    pending.Push(aggregate.InnerExceptions[index]);
            }
            else if (current.InnerException is { } inner)
                pending.Push(inner);
        }
    }

    private static bool IsSshConnectionCleanupFailure(Exception error) => error switch
    {
        SshConnectionException => true,
        AggregateException aggregate when aggregate.InnerExceptions.Count > 0 =>
            aggregate.InnerExceptions.All(IsSshConnectionCleanupFailure),
        _ => false
    };

    private static string RedactCredentials(string text, ConnectRequest request)
    {
        foreach (var secret in new[] { request.RelayUserId.ToString(), request.Credentials.Password, request.Credentials.Passphrase })
        {
            if (!string.IsNullOrEmpty(secret))
                text = text.Replace(secret, "[скрыто]", StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }

    public async Task<ServiceStatus> DisconnectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_connectionLock)
            _pendingConnect?.Cancel();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _state = ConnectionState.Disconnecting;
            _throughput = null;
            PublishStatus();
            AppendLog("Отключение начато.");
            var started = Stopwatch.GetTimestamp();
            _monitorCancellation?.Cancel();
            var sshWarning = await StopComponentsAsync().ConfigureAwait(false);
            if (_cleanupError is not null)
            {
                _state = _filterStateUnknown || _withoutVpn ? ConnectionState.Faulted : ConnectionState.Blocked;
                _error = _cleanupError;
                PublishStatus();
                AppendLog(_error);
                return CurrentStatus();
            }
            try
            {
                AppendLog(_withoutVpn ? "Завершение подключения без VPN; сетевые настройки не изменялись." :
                    "Отключение защиты после остановки маршрутизации и SSH.");
                _filter?.Dispose();
                _filter = null;
                _monitorCancellation?.Dispose();
                _monitorCancellation = null;
                _state = ConnectionState.Disconnected;
                _profile = null;
                _remoteAccessOwnerProcessId = 0;
                _remoteAccessRequest = null;
                _error = sshWarning;
                PublishStatus();
                AppendLog("Disconnected.");
                AppendLog(sshWarning is null
                    ? $"Отключение завершено за {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} мс; защита выключена, SSH и маршрутизация Proxy отключены."
                    : $"Отключение завершено за {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} мс; повторное подключение разрешено, завершение SSH не подтверждено.");
            }
            catch (Exception error)
            {
                _state = ConnectionState.Blocked;
                _error = $"Could not disarm the kill switch ({DescribeException(error)}).";
                PublishStatus();
                AppendLog(_error);
                AppendLog("Отключение защиты не подтверждено; состояние службы: Blocked.");
            }
            return CurrentStatus();
        }
        finally { _gate.Release(); }
    }

    public Task<ServiceStatus> StatusAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Volatile.Read(ref _statusSnapshot));
    }

    public Task<string> LogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var routingLog = Volatile.Read(ref _routing)?.GetLog();
        lock (_logLock)
        {
            var serviceLog = string.Join(Environment.NewLine, _log);
            return Task.FromResult(CombineLogs(serviceLog, routingLog ?? _previousRoutingLog));
        }
    }

    private async Task MonitorAsync(IProtectedTunnel tunnel, IProtectedRouting? routing, IProtectedFilter? filter, CancellationToken token)
    {
        var sampler = new TrafficSampler();
        var lastSample = Stopwatch.GetTimestamp();
        string? lastTunnelError = null;
        try
        {
            while (true)
            {
                var delay = Task.Delay(TimeSpan.FromSeconds(1), token);
                var watched = new List<Task> { delay };
                if (routing is not null) watched.Add(routing.Completion);
                if (filter is not null) watched.Add(filter.Failure);
                var completed = await Task.WhenAny(watched).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (_remoteAccessRequest is { } remote)
                {
                    try
                    {
                        WindowsTcpOwnership.RequireListener(remote.CommandPort, _remoteAccessOwnerProcessId);
                        WindowsTcpOwnership.RequireListener(remote.VncPort, _remoteAccessOwnerProcessId);
                    }
                    catch (Exception error) when (error is UnauthorizedAccessException or Win32Exception or IOException)
                    {
                        await _gate.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (!ReferenceEquals(_tunnel, tunnel) || _state != ConnectionState.Connected)
                                return;
                            if (_withoutVpn)
                            {
                                AppendLog($"Локальные приёмники удалённого доступа больше не подтверждены ({DescribeException(error)}); подключение без VPN закрывается.");
                                await StopWithoutVpnAsync(null).ConfigureAwait(false);
                                return;
                            }
                            AppendLog($"Локальные приёмники удалённого доступа больше не подтверждены ({DescribeException(error)}); обратные порты закрываются, прокси продолжает работать.");
                            tunnel.StopReverseAccess();
                            _remoteAccessRequest = null;
                            _remoteAccessOwnerProcessId = 0;
                            PublishStatus();
                        }
                        finally { _gate.Release(); }
                    }
                }
                var tunnelError = tunnel.LastError;
                if (tunnelError is not null)
                {
                    var description = DescribeException(tunnelError);
                    if (!string.Equals(description, lastTunnelError, StringComparison.Ordinal))
                    {
                        AppendLog($"Ошибка SSH-переадресации: {description}.");
                        lastTunnelError = description;
                    }
                }
                if (completed == delay && tunnel.IsConnected)
                {
                    if (routing is not null && Stopwatch.GetElapsedTime(lastSample) >= TimeSpan.FromSeconds(5))
                    {
                        (long Received, long Sent) traffic = default;
                        Exception? samplingError = null;
                        try { traffic = routing.GetTraffic(); }
                        catch (Exception error) { samplingError = error; }
                        await _gate.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (!ReferenceEquals(_tunnel, tunnel) || _state != ConnectionState.Connected)
                                return;
                            var now = Stopwatch.GetTimestamp();
                            if (samplingError is null)
                            {
                                try { _throughput = sampler.Observe(traffic, Stopwatch.GetElapsedTime(lastSample, now)); }
                                catch (Exception error) { samplingError = error; }
                            }
                            if (samplingError is not null)
                            {
                                if (_throughput != ThroughputState.Unavailable)
                                    AppendLog($"Tunnel traffic monitoring failed ({samplingError.GetType().Name}).");
                                sampler.Reset();
                                _throughput = ThroughputState.Unavailable;
                            }
                            PublishStatus();
                            lastSample = now;
                        }
                        finally { _gate.Release(); }
                    }
                    continue;
                }
                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (!ReferenceEquals(_tunnel, tunnel) || _state != ConnectionState.Connected)
                        return;
                    if (_withoutVpn)
                    {
                        AppendLog("SSH-соединение без VPN потеряно; удалённый доступ останавливается. Обычное подключение к интернету не изменялось.");
                        await StopWithoutVpnAsync("SSH-соединение потеряно. Подключитесь повторно для CMD/VNC.").ConfigureAwait(false);
                        return;
                    }
                    _state = ConnectionState.Blocked;
                    _throughput = null;
                    _error = filter is not null && completed == filter.Failure ? "The kill switch reported a failure." :
                        routing is not null && completed == routing.Completion ? "The routing process stopped unexpectedly." : "The SSH connection was lost.";
                    PublishStatus();
                    AppendLog(_error);
                    if (routing is not null && completed == routing.Completion)
                    {
                        if (routing.Completion.IsCompletedSuccessfully)
                            AppendLog($"Код завершения sing-box: {routing.Completion.Result}.");
                        else if (routing.Completion.Exception is { } routingError)
                            AppendLog($"Ошибка процесса маршрутизации: {DescribeException(routingError)}.");
                    }
                    if (filter is not null && completed == filter.Failure && filter.Failure.IsCompletedSuccessfully)
                        AppendLog($"Причина ошибки защиты: {DescribeException(filter.Failure.Result)}.");
                    AppendLog("Защита остаётся включённой до явного отключения.");
                    await StopComponentsAsync().ConfigureAwait(false);
                    if (_cleanupError is not null)
                    {
                        _error = _cleanupError;
                        PublishStatus();
                    }
                    return;
                }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(_tunnel, tunnel) && _state == ConnectionState.Connected)
                {
                    if (_withoutVpn)
                    {
                        var failure = $"Ошибка мониторинга SSH без VPN ({DescribeException(error)}).";
                        AppendLog(failure);
                        await StopWithoutVpnAsync(failure).ConfigureAwait(false);
                        return;
                    }
                    _state = ConnectionState.Blocked;
                    _throughput = null;
                    _error = $"Connection monitoring failed ({error.GetType().Name}).";
                    PublishStatus();
                    AppendLog(_error);
                    await StopComponentsAsync().ConfigureAwait(false);
                    if (_cleanupError is not null)
                    {
                        _error = _cleanupError;
                        PublishStatus();
                    }
                }
            }
            finally { _gate.Release(); }
        }
    }

    private async Task StopWithoutVpnAsync(string? error)
    {
        _state = ConnectionState.Disconnecting;
        _error = error;
        PublishStatus();
        var sshWarning = await StopComponentsAsync().ConfigureAwait(false);
        _state = _cleanupError is null ? ConnectionState.Disconnected : ConnectionState.Faulted;
        if (_cleanupError is null) _profile = null;
        _error = _cleanupError ?? sshWarning ?? error;
        _monitorCancellation?.Dispose();
        _monitorCancellation = null;
        PublishStatus();
        AppendLog(_cleanupError is null && sshWarning is null
            ? "Подключение без VPN завершено; маршруты, настройки DNS и брандмауэр не изменялись."
            : "Завершение SSH без VPN не подтверждено; проверьте журнал. VPN не включался.");
    }

    private async Task<string?> StopComponentsAsync()
    {
        string? sshWarning = null;
        if (_routing is not null)
        {
            try
            {
                var log = _routing.GetLog();
                if (!string.IsNullOrWhiteSpace(log))
                {
                    lock (_logLock)
                        _previousRoutingLog = LimitLog(log);
                }
            }
            catch (Exception error)
            {
                AppendLog($"Could not collect routing logs ({error.GetType().Name}).");
            }
            try
            {
                var started = Stopwatch.GetTimestamp();
                AppendLog("Остановка маршрутизации; ожидание завершения процесса sing-box, но не удаления сетевого интерфейса.");
                await _routing.DisposeAsync().ConfigureAwait(false);
                _routing = null;
                AppendLog($"Маршрутизация остановлена за {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} мс.");
            }
            catch (Exception error)
            {
                _cleanupError = $"Routing cleanup failed ({DescribeException(error)}); the kill switch remains armed.";
                AppendLog(_cleanupError);
            }
        }
        if (_tunnel is not null)
        {
            try
            {
                var started = Stopwatch.GetTimestamp();
                AppendLog("Закрытие SSH-подключения и локальной переадресации.");
                _tunnel.Dispose();
                _tunnel = null;
                _remoteAccessOwnerProcessId = 0;
                _remoteAccessRequest = null;
                PublishStatus();
                AppendLog($"SSH-подключение закрыто за {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} мс.");
            }
            catch (Exception error) when (_withoutVpn && _routing is null && _filter is null &&
                                          !_filterStateUnknown && _cleanupError is null &&
                                          IsSshConnectionCleanupFailure(error))
            {
                sshWarning = $"Ошибка закрытия SSH без VPN ({DescribeException(error)}); завершение SSH не подтверждено, повторное подключение разрешено. Проверьте журнал.";
                AppendLog(sshWarning);
                _tunnel = null;
                _remoteAccessOwnerProcessId = 0;
                _remoteAccessRequest = null;
                PublishStatus();
            }
            catch (Exception error)
            {
                _cleanupError = _withoutVpn ? $"Ошибка закрытия SSH без VPN ({DescribeException(error)}); проверьте службу и журнал." :
                    $"SSH cleanup failed ({DescribeException(error)}); the kill switch remains armed.";
                AppendLog(_cleanupError);
            }
        }
        return sshWarning;
    }

    private static void Validate(ConnectRequest request, out IPAddress? dns)
    {
        ArgumentNullException.ThrowIfNull(request.Profile);
        ArgumentNullException.ThrowIfNull(request.Credentials);
        if (request.RemoteAccess is { } remote &&
            (remote.CommandPort is < 1 or > 65535 || remote.VncPort is < 1 or > 65535 || remote.CommandPort == remote.VncPort))
            throw new ArgumentException("Distinct local command and VNC ports are required.");
        if (request.WithoutVpn && request.RemoteAccess is null)
            throw new ArgumentException("Reverse command and VNC endpoints are required without VPN.");
        request.Profile.Validate(requireRelay: !request.WithoutVpn);
        dns = null;
        if (!request.WithoutVpn)
        {
            dns = IPAddress.Parse(request.DnsServer);
            _ = new SingBoxConfiguration(ConnectionOperations.TunnelName, request.Ipv4Address, request.Ipv6Address,
                IPAddress.Parse("192.0.2.1"), [], 1, request.RelayUserId, dns, request.Ipv4Only).ToJson();
        }
        switch (request.Credentials.Kind)
        {
            case AuthenticationKind.Password when !string.IsNullOrEmpty(request.Credentials.Password) &&
                                                   request.Credentials.PrivateKey is null && request.Credentials.Passphrase is null:
            case AuthenticationKind.PrivateKey when request.Credentials.PrivateKey is { Length: > 0 and <= 262144 } &&
                                                     request.Credentials.Password is null:
                break;
            default:
                throw new ArgumentException("Invalid credentials.");
        }
    }

    private ServiceStatus CurrentStatus() => new(_state, _profile, _filterStateUnknown ? null : _filter is not null, _error, _throughput)
    {
        ServiceProcessId = Environment.ProcessId,
        RemoteAccessOwnerProcessId = _remoteAccessOwnerProcessId,
        ReversePorts = _tunnel?.ReversePorts,
        WithoutVpn = _withoutVpn,
        SupportsWithoutVpn = true
    };

    private void PublishStatus() => Volatile.Write(ref _statusSnapshot, CurrentStatus());

    private static string CombineLogs(string serviceLog, string? routingLog)
    {
        const int maximumLength = 32000;
        if (string.IsNullOrEmpty(routingLog))
            return LimitLog(serviceLog, maximumLength);
        const string separator = "\r\n--- sing-box ---\r\n";
        var available = maximumLength - separator.Length;
        var serviceLength = Math.Min(serviceLog.Length, available / 2);
        var routingLength = Math.Min(routingLog.Length, available - serviceLength);
        serviceLength = Math.Min(serviceLog.Length, available - routingLength);
        return LimitLog(serviceLog, serviceLength) + separator + LimitLog(routingLog, routingLength);
    }

    private static string LimitLog(string log, int maximumLength = 32000)
    {
        const string marker = "[Earlier log text discarded]\r\n";
        if (log.Length <= maximumLength)
            return log;
        if (maximumLength <= marker.Length)
            return log[^maximumLength..];
        return marker + log[^(maximumLength - marker.Length)..];
    }

    private void AppendLog(string message)
    {
        lock (_logLock)
        {
            if (_log.Count == 100)
                _log.Dequeue();
            _log.Enqueue($"{DateTimeOffset.UtcNow:O} {LimitLog(message)}");
        }
    }
}
