using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Proxy.Core;
using Proxy.Service;

namespace Proxy.Tray;

internal sealed class RemoteDesktopSession : IAsyncDisposable
{
    private readonly WindowsProcessJob _job = new();
    private readonly string _directory;
    private readonly string _password;
    private readonly Action<string> _log;
    private Process? _vnc;
    private LoopbackSessionServer? _command, _viewer;
    private int _vncPort;
    private bool _disposed;

    internal ReverseAccessRequest Endpoints => new(_command!.Port, _viewer!.Port);
    internal bool IsRunning => !_disposed && _vnc is { HasExited: false };

    private RemoteDesktopSession(Action<string> log)
    {
        _log = log;
        _password = string.Create(8, RandomNumberGenerator.GetBytes(8), (chars, random) =>
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
            for (var index = 0; index < chars.Length; index++)
                chars[index] = alphabet[random[index] & 63];
        });
        _directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Proxy", "remote", Guid.NewGuid().ToString("N"));
    }

    internal static async Task<RemoteDesktopSession> StartAsync(int serviceProcessId, Action<string> log, CancellationToken token = default)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!Environment.UserInteractive || identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Для удалённого доступа запустите значок Proxy без повышения прав.");
        if (serviceProcessId <= 0)
            throw new InvalidOperationException("Обновите службу Proxy для поддержки удалённого доступа.");
        var session = new RemoteDesktopSession(log);
        try
        {
            await session.StartVncAsync(token).ConfigureAwait(false);
            session._command = new(serviceProcessId, RunCommandAsync, log);
            session._viewer = new(serviceProcessId, session.RunViewerAsync, log);
            log("CMD и VNC запущены от текущего пользователя без повышения прав; локальные приёмники принимают только службу Proxy.");
            return session;
        }
        catch (Exception error)
        {
            try { await session.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanupError) { throw new AggregateException(error, cleanupError); }
            throw;
        }
    }

    private async Task StartVncAsync(CancellationToken token)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "vnc", "winvnc.exe");
        if (!File.Exists(executable))
            throw new FileNotFoundException("Не найден комплектный сервер UltraVNC. Переустановите Proxy.", executable);
        var security = new DirectorySecurity();
        using var identity = WindowsIdentity.GetCurrent();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(identity.User!);
        foreach (var sid in new[] { identity.User!,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(_directory).Create(security);
        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        _vncPort = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var ini = Path.Combine(_directory, "ultravnc.ini");
        await File.WriteAllTextAsync(ini, $"""
            [admin]
            LoopbackOnly=1
            AllowLoopback=1
            AuthRequired=1
            Secure=0
            MSLogonRequired=0
            RequireMSLogonIII=0
            UseDSMPlugin=0
            UseIpv6=0
            SocketConnect=1
            HTTPConnect=0
            EnableTLS=0
            AutoPortSelect=0
            PortNumber={_vncPort}
            QuerySetting=2
            FileTransferEnabled=0
            AllowProperties=0
            AllowEditClients=0
            DisableTrayIcon=0
            RemoveWallpaper=0
            RemoveEffects=0
            RemoveFontSmoothing=0
            DebugMode=0
            DebugLevel=0
            [UltraVNC]
            """, token).ConfigureAwait(false);
        var password = VncAuthentication.EncryptPassword(_password);
        if (!WritePrivateProfileStruct("UltraVNC", "passwd", password, 8, ini))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not configure the private VNC session.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)! };
        foreach (var argument in new[] { "-config", ini, "-multi", "-run" })
            start.ArgumentList.Add(argument);
        _vnc = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить UltraVNC.");
        _job.Add(_vnc);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (_vnc.HasExited)
                    throw new InvalidOperationException($"UltraVNC завершился при запуске (код {_vnc.ExitCode}).");
                try
                {
                    WindowsTcpOwnership.RequireListener(_vncPort, _vnc.Id);
                }
                catch (UnauthorizedAccessException) when (!deadline.IsCancellationRequested)
                {
                    await Task.Delay(100, deadline.Token).ConfigureAwait(false);
                    continue;
                }
                using var check = new TcpClient(AddressFamily.InterNetwork);
                await check.ConnectAsync(IPAddress.Loopback, _vncPort, deadline.Token).ConfigureAwait(false);
                await VncAuthentication.AuthenticateBackendAsync(check.GetStream(), _password, deadline.Token).ConfigureAwait(false);
                break;
            }
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("UltraVNC не подтвердил готовность за 15 секунд.", error);
        }
        _log($"UltraVNC готов; PID={_vnc.Id}; доступ только через защищённый локальный шлюз, без установки VNC-службы.");
    }

    private async Task RunViewerAsync(NetworkStream viewer, CancellationToken token)
    {
        if (_vnc is null || _vnc.HasExited)
            throw new InvalidOperationException("Комплектный сервер VNC остановлен.");
        WindowsTcpOwnership.RequireListener(_vncPort, _vnc.Id);
        using var backend = new TcpClient(AddressFamily.InterNetwork);
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(15));
        await backend.ConnectAsync(IPAddress.Loopback, _vncPort, handshake.Token).ConfigureAwait(false);
        await VncAuthentication.AuthenticateBackendAsync(backend.GetStream(), _password, handshake.Token).ConfigureAwait(false);
        await VncAuthentication.AcceptTrustedViewerAsync(viewer, handshake.Token).ConfigureAwait(false);
        using var relay = CancellationTokenSource.CreateLinkedTokenSource(token);
        var toServer = viewer.CopyToAsync(backend.GetStream(), relay.Token);
        var fromServer = backend.GetStream().CopyToAsync(viewer, relay.Token);
        await Task.WhenAny(toServer, fromServer).ConfigureAwait(false);
        await relay.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(toServer, fromServer).ConfigureAwait(false); }
        catch (OperationCanceledException) when (relay.IsCancellationRequested) { }
    }

    internal static async Task RunCommandAsync(NetworkStream stream, CancellationToken token)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(checked((int)GetOEMCP()));
        using var job = new WindowsProcessJob();
        using var command = new Process
        {
            StartInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                Arguments = "/D /Q",
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = encoding, StandardOutputEncoding = encoding, StandardErrorEncoding = encoding,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            }
        };
        if (!command.Start())
            throw new InvalidOperationException("Не удалось запустить cmd.exe.");
        command.StandardInput.AutoFlush = true;
        try
        {
            job.Add(command);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), false, 4096, leaveOpen: true);
            using var outputLock = new SemaphoreSlim(1, 1);
            async Task Output(StreamReader output)
            {
                var buffer = new char[2048];
                int count;
                while ((count = await output.ReadAsync(buffer, stop.Token).ConfigureAwait(false)) != 0)
                {
                    var bytes = Encoding.UTF8.GetBytes(buffer.AsSpan(0, count).ToString());
                    await outputLock.WaitAsync(stop.Token).ConfigureAwait(false);
                    try { await stream.WriteAsync(bytes, stop.Token).ConfigureAwait(false); }
                    finally { outputLock.Release(); }
                }
            }
            async Task Input()
            {
                while (await reader.ReadLineAsync(stop.Token).ConfigureAwait(false) is { } line)
                    await command.StandardInput.WriteLineAsync(line.AsMemory(), stop.Token).ConfigureAwait(false);
                command.StandardInput.Close();
            }
            var input = Input();
            var stdout = Output(command.StandardOutput);
            var stderr = Output(command.StandardError);
            var exited = command.WaitForExitAsync(stop.Token);
            try
            {
                var pending = new List<Task> { input, stdout, stderr, exited };
                while (!exited.IsCompleted)
                {
                    var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                    await completed.ConfigureAwait(false);
                    pending.Remove(completed);
                }
                await exited.ConfigureAwait(false);
                job.Dispose();
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            }
            finally
            {
                job.Dispose();
                await stop.CancelAsync().ConfigureAwait(false);
                try { await Task.WhenAll(input, stdout, stderr, exited).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
        finally
        {
            job.Dispose();
            if (!command.HasExited)
                await command.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        var errors = new List<Exception>();
        try { _job.Dispose(); }
        catch (Exception error) { errors.Add(error); }
        foreach (var listener in new[] { _command, _viewer })
        {
            if (listener is null) continue;
            try { await listener.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { errors.Add(error); }
        }
        if (_vnc is not null)
        {
            try { await _vnc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception error) { errors.Add(error); }
            finally { _vnc.Dispose(); }
        }
        try
        {
            if (Directory.Exists(_directory))
            {
                File.Delete(Path.Combine(_directory, "ultravnc.ini"));
                Directory.Delete(_directory);
            }
        }
        catch (Exception error) { errors.Add(error); }
        if (errors.Count != 0)
            throw new AggregateException("Не удалось полностью остановить удалённый доступ.", errors);
        _log("Локальные CMD- и VNC-сеансы остановлены.");
    }

    [DllImport("kernel32.dll", EntryPoint = "WritePrivateProfileStructW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WritePrivateProfileStruct(string section, string key, byte[] data, uint size, string path);

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();
}
