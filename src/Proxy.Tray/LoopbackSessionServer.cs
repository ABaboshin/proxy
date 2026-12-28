using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Proxy.Core;

namespace Proxy.Tray;

internal sealed class LoopbackSessionServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, Task> _sessions = new();
    private readonly Func<NetworkStream, CancellationToken, Task> _handler;
    private readonly Func<TcpClient, bool> _accept;
    private readonly Action<string> _log;
    private readonly Task _loop;
    private int _nextId;
    private int _disposed;

    internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    internal LoopbackSessionServer(int serviceProcessId, Func<NetworkStream, CancellationToken, Task> handler,
        Action<string> log, Func<TcpClient, bool>? accept = null)
    {
        _handler = handler;
        _accept = accept ?? (client => WindowsTcpOwnership.IsPeer(client, serviceProcessId));
        _log = log;
        _listener.Start(8);
        _loop = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                if (_sessions.Count >= 8)
                {
                    client.Dispose();
                    _log("Отклонено подключение: уже открыто восемь сеансов этого типа.");
                    continue;
                }
                var id = Interlocked.Increment(ref _nextId);
                var session = Task.Run(() => HandleAsync(client, _stop.Token));
                _sessions[id] = session;
                _ = session.ContinueWith(_ => { _sessions.TryRemove(id, out var removed); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (SocketException) when (_stop.IsCancellationRequested) { }
        catch (Exception error) { _log($"Ошибка локального приёмника ({error.GetType().Name})."); }
        finally { _listener.Stop(); }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            try
            {
                if (!_accept(client))
                {
                    _log("Отклонено локальное подключение: отправитель не является службой Proxy.");
                    return;
                }
                _log("Открыт сеанс удалённого доступа через службу Proxy.");
                await _handler(client.GetStream(), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { _log($"Сеанс удалённого доступа завершён с ошибкой ({error.GetType().Name})."); }
            finally { _log("Сеанс удалённого доступа закрыт."); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        await _loop.ConfigureAwait(false);
        await Task.WhenAll(_sessions.Values).ConfigureAwait(false);
        _stop.Dispose();
    }
}
