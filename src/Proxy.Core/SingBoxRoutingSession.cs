using System.Diagnostics;
using System.Text;

namespace Proxy.Core;

public sealed class SingBoxRoutingSession : IAsyncDisposable
{
    private const int MaximumLogLines = 1000;
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);
    private readonly Process _process;
    private readonly WindowsProcessJob _job;
    private readonly string _signalHelperPath;
    private readonly Action<string>? _diagnostic;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Queue<string> _log = new();
    private readonly object _logLock = new();
    private readonly SemaphoreSlim _stopLock = new(1, 1);
    private readonly Task _stdout;
    private readonly Task _stderr;
    private readonly Task<int> _processExit;
    private readonly Task<int> _completion;
    private Task? _killSwitchCleanup;
    private SingBoxConfiguration? _configuration;
    private ulong _interfaceLuid;
    private int _discardedLogLines;
    private bool _stopped;

    private SingBoxRoutingSession(Process process, WindowsProcessJob job, string signalHelperPath, Action<string>? diagnostic)
    {
        _process = process;
        _job = job;
        _signalHelperPath = signalHelperPath;
        _diagnostic = diagnostic;
        _stdout = ReadLogAsync(process.StandardOutput);
        _stderr = ReadLogAsync(process.StandardError);
        _processExit = WaitForExitAsync(process);
        _completion = ObserveCompletionAsync();
    }

    public Task<int> Completion => _completion;

    public static async Task<SingBoxRoutingSession> StartAsync(
        string singBoxPath,
        string signalHelperPath,
        SshTunnel tunnel,
        SingBoxConfiguration configuration,
        WindowsKillSwitch killSwitch,
        CancellationToken cancellationToken = default,
        Action<string>? diagnostic = null)
    {
        ArgumentNullException.ThrowIfNull(tunnel);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(killSwitch);
        if (!tunnel.IsConnected)
            throw new InvalidOperationException("The SSH tunnel is not connected.");
        if (tunnel.RemoteAddress is null || !tunnel.RemoteAddress.Equals(configuration.SshServerAddress))
            throw new InvalidOperationException("The SSH tunnel must be connected to the configured server IP address.");
        if (tunnel.LocalPort != configuration.LocalForwardPort)
            throw new InvalidOperationException("The routing configuration does not use this SSH forward.");

        var json = configuration.ToJson();
        diagnostic?.Invoke("Регистрация маршрутизации в защите.");
        killSwitch.BeginRouting(tunnel.RemoteAddress, tunnel.RemotePort, configuration);
        SingBoxRoutingSession? session = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            diagnostic?.Invoke($"Проверка свободного имени интерфейса «{configuration.InterfaceName}» без ожидания удаления старых интерфейсов.");
            WindowsNetworkSnapshot.EnsureTunnelNameAvailable(configuration.InterfaceName, diagnostic);
            session = await StartProcessAsync(singBoxPath, signalHelperPath, json, cancellationToken, diagnostic)
                .ConfigureAwait(false);
            session._killSwitchCleanup = session.ReleaseKillSwitchOnExitAsync(killSwitch);
            cancellationToken.ThrowIfCancellationRequested();
            diagnostic?.Invoke($"Проверка интерфейса «{configuration.InterfaceName}»: ожидаются активное состояние и адреса {configuration.Ipv4Address}, {configuration.Ipv6Address}.");
            session._interfaceLuid = killSwitch.AllowTunnel(configuration);
            diagnostic?.Invoke($"Интерфейс проверен; LUID={session._interfaceLuid}; защита разрешила трафик через этот интерфейс.");
            session._configuration = configuration;
            if (session._process.HasExited)
                throw new InvalidOperationException("The routing process exited during tunnel verification.");
            return session;
        }
        catch (Exception startupError)
        {
            try
            {
                if (session is not null)
                    await session.DisposeAsync().ConfigureAwait(false);
                killSwitch.EndRouting();
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException("Routing startup and cleanup both failed.", startupError, cleanupError);
            }
            throw;
        }
    }

    internal static async Task<SingBoxRoutingSession> StartProcessAsync(
        string singBoxPath, string signalHelperPath, string configurationJson, CancellationToken cancellationToken,
        Action<string>? diagnostic = null, TimeSpan? startupTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(singBoxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(signalHelperPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(configurationJson);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("System-wide routing is supported only on Windows.");
        diagnostic?.Invoke("Проверка наличия исполняемого файла sing-box.");
        if (!Path.IsPathFullyQualified(singBoxPath) || !File.Exists(singBoxPath))
            throw new FileNotFoundException("The sing-box executable must exist at an absolute path.", singBoxPath);
        diagnostic?.Invoke("Проверка наличия помощника остановки процесса.");
        if (!Path.IsPathFullyQualified(signalHelperPath) || !File.Exists(signalHelperPath))
            throw new FileNotFoundException("The console signalling helper must exist at an absolute path.", signalHelperPath);
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo(singBoxPath)
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = Path.GetDirectoryName(singBoxPath)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("stdin");
        startInfo.ArgumentList.Add("--disable-color");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var readinessTimeout = startupTimeout ?? StartupTimeout;
        timeout.CancelAfter(readinessTimeout);
        var job = new WindowsProcessJob();
        var process = new Process { StartInfo = startInfo };
        SingBoxRoutingSession? session = null;
        var started = false;
        try
        {
            diagnostic?.Invoke("Запуск sing-box; конфигурация передаётся через stdin без записи на диск.");
            if (!process.Start())
                throw new InvalidOperationException("Could not start sing-box.");
            started = true;
            job.Add(process);
            session = new SingBoxRoutingSession(process, job, signalHelperPath, diagnostic);
            diagnostic?.Invoke($"Процесс sing-box запущен; PID={process.Id}.");
            await process.StandardInput.WriteAsync(configurationJson.AsMemory(), timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            diagnostic?.Invoke($"Конфигурация передана; ожидание готовности sing-box, тайм-аут запуска {readinessTimeout.TotalMilliseconds:F0} мс.");
            var first = await Task.WhenAny(session._ready.Task, session._completion)
                .WaitAsync(timeout.Token).ConfigureAwait(false);
            if (first == session._completion || process.HasExited)
            {
                await session._completion.ConfigureAwait(false);
                await Task.WhenAll(session._stdout, session._stderr).ConfigureAwait(false);
                throw new SingBoxStartupException(session.GetLog(), process.ExitCode);
            }

            await session._ready.Task.ConfigureAwait(false);
            diagnostic?.Invoke($"Процесс sing-box PID={process.Id} сообщил о готовности.");
            return session;
        }
        catch (Exception startupError)
        {
            var timedOut = startupError is OperationCanceledException &&
                timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            diagnostic?.Invoke(timedOut
                ? $"Истекло время ожидания готовности sing-box ({readinessTimeout.TotalMilliseconds:F0} мс)."
                : cancellationToken.IsCancellationRequested
                    ? "Запуск sing-box отменён вызывающей стороной."
                    : $"Запуск sing-box не завершён ({startupError.GetType().Name}); выполняется очистка запущенного процесса.");
            if (session is not null)
            {
                try
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception cleanupError)
                {
                    throw new AggregateException("Routing startup and cleanup both failed.", startupError, cleanupError);
                }
            }
            else
            {
                try
                {
                    job.Dispose();
                    if (started && !process.HasExited)
                    {
                        process.Kill();
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                    }
                }
                catch (Exception cleanupError)
                {
                    throw new AggregateException("Routing startup and cleanup both failed.", startupError, cleanupError);
                }
                finally
                {
                    process.Dispose();
                }
            }
            if (timedOut)
                throw new TimeoutException("Timed out waiting for sing-box readiness.",
                    new SingBoxStartupException(session?.GetLog() ?? "",
                        session?._processExit.IsCompletedSuccessfully == true ? session._processExit.Result : null));
            throw;
        }
    }

    public string GetLog()
    {
        lock (_logLock)
        {
            var prefix = _discardedLogLines == 0 ? "" : $"[{_discardedLogLines} earlier lines discarded]{Environment.NewLine}";
            return prefix + string.Join(Environment.NewLine, _log);
        }
    }

    public (long Received, long Sent) GetTunnelTraffic()
    {
        var configuration = _configuration ?? throw new InvalidOperationException("The tunnel interface is not available.");
        return WindowsNetworkSnapshot.GetTunnelTraffic(configuration.InterfaceName, configuration.Ipv4Address,
            configuration.Ipv6Address, _interfaceLuid);
    }

    public async ValueTask DisposeAsync()
    {
        await _stopLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_stopped)
                return;
            _stopped = true;
            Exception? stopError = null;
            try
            {
                _diagnostic?.Invoke($"Остановка sing-box PID={_process.Id}: отправка сигнала штатного завершения.");
                if (!_process.HasExited)
                    await SignalStopAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
            {
                stopError = ex;
                _diagnostic?.Invoke($"Штатная остановка sing-box не удалась ({stopError.GetType().Name}); закрытие задания принудительно завершит оставшийся процесс.");
            }
            finally
            {
                _job.Dispose();
            }

            try
            {
                await _processExit.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                _diagnostic?.Invoke($"Процесс sing-box завершён; код={_processExit.Result}.");
                if (_killSwitchCleanup is not null)
                    await _killSwitchCleanup.ConfigureAwait(false);
                await _completion.ConfigureAwait(false);
                await Task.WhenAll(_stdout, _stderr).ConfigureAwait(false);
            }
            catch (Exception cleanupError) when (stopError is not null)
            {
                throw new AggregateException("Routing shutdown and cleanup both failed.", stopError, cleanupError);
            }
            finally
            {
                _process.Dispose();
            }
            if (stopError is not null)
                throw new InvalidOperationException("Routing was forcibly stopped; Windows network cleanup may be required.", stopError);
        }
        finally
        {
            _stopLock.Release();
        }
    }

    private async Task SignalStopAsync()
    {
        var info = new ProcessStartInfo(_signalHelperPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        info.ArgumentList.Add(_process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        info.ArgumentList.Add(_process.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var helper = Process.Start(info) ?? throw new InvalidOperationException("Could not start the console signalling helper.");
        var error = helper.StandardError.ReadToEndAsync();
        var output = helper.StandardOutput.ReadToEndAsync();
        try
        {
            await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (!helper.HasExited)
            {
                helper.Kill();
                await helper.WaitForExitAsync().ConfigureAwait(false);
            }
            throw;
        }
        var errorText = await error.ConfigureAwait(false);
        await output.ConfigureAwait(false);
        if (helper.ExitCode != 0)
            throw new InvalidOperationException($"Could not stop sing-box gracefully: {errorText.Trim()}");
    }

    private async Task ReadLogAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                lock (_logLock)
                {
                    if (_log.Count == MaximumLogLines)
                    {
                        _log.Dequeue();
                        _discardedLogLines++;
                    }
                    _log.Enqueue(line);
                }
                if (line.Contains("sing-box started (", StringComparison.Ordinal))
                    _ready.TrySetResult();
            }
        }
        catch (IOException ex)
        {
            _ready.TrySetException(ex);
            throw;
        }
    }

    private static async Task<int> WaitForExitAsync(Process process)
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        return process.ExitCode;
    }

    private async Task<int> ObserveCompletionAsync()
    {
        var pending = new List<Task> { _processExit, _stdout, _stderr };
        while (pending.Count != 0)
        {
            var completed = await Task.WhenAny(pending).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
            if (completed == _processExit)
                return await _processExit.ConfigureAwait(false);
            pending.Remove(completed);
        }
        throw new InvalidOperationException("The routing process could not be monitored.");
    }

    private async Task ReleaseKillSwitchOnExitAsync(WindowsKillSwitch killSwitch)
    {
        await _processExit.ConfigureAwait(false);
        killSwitch.EndRouting();
    }
}

public sealed class SingBoxStartupException(string log, int? exitCode = null)
    : InvalidOperationException("sing-box exited during startup.")
{
    public string Log { get; } = log;
    public int? ExitCode { get; } = exitCode;
}
