using Proxy.Service;
using Microsoft.Win32;

namespace Proxy.Tray;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly ProxyServiceClient _client = new();
    private readonly TrayIcons _icons = new();
    private readonly NotifyIcon _icon;
    private readonly MainForm _form;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 5000 };
    private ServiceStatus? _status;
    private bool _loadingProfiles;
    private bool _connecting;
    private bool _disconnecting;
    private bool _polling;
    private bool _serviceUnavailable;
    private int _operationVersion;
    private string? _lastLog;
    private DateTimeOffset _lastLogTime;
    private bool _logCacheUnavailable;

    internal TrayApplicationContext()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Proxy", "profiles.json");
        _form = new MainForm(new ClientProfileStore(path), ConnectAsync, DisconnectAsync, GetLogAsync);
        _ = _form.Handle;
        var menu = new ContextMenuStrip();
        menu.Items.Add("Профили и подключение...", null, (_, _) => ShowWindow());
        menu.Items.Add("Отключить", null, async (_, _) => await DisconnectAsync());
        menu.Items.Add("Скопировать журнал", null, async (_, _) => await _form.CopyLogAsync());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => Exit());
        _icon = new NotifyIcon
        {
            Icon = _icons.ForStatus(null, false),
            Text = "Proxy — проверка службы",
            ContextMenuStrip = menu,
            Visible = true
        };
        _icon.MouseDoubleClick += (_, _) => ShowWindow();
        _loadingProfiles = true;
        UpdateDisplay();
        _timer.Tick += async (_, _) => await PollAsync();
        _timer.Start();
        _form.BeginInvoke((Action)(async () =>
        {
            try { await _form.LoadProfilesAsync(Path.Combine(AppContext.BaseDirectory, "connection.json"), GetInstallationId()); }
            catch (Exception error)
            {
                global::Proxy.Tray.MainForm.ShowError("Не удалось загрузить конфигурацию профилей", error);
                ShowWindow();
            }
            _loadingProfiles = false;
            UpdateDisplay();
            await PollAsync();
        }));
    }

    private static string? GetInstallationId()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"Software\Proxy");
        var trayDirectory = key?.GetValue("TrayDirectory") as string;
        if (string.IsNullOrWhiteSpace(trayDirectory) ||
            !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(trayDirectory)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)),
                StringComparison.OrdinalIgnoreCase))
            return null;
        return key?.GetValue("ProfileInstallationId") as string is { Length: > 0 } id
            ? id : throw new InvalidOperationException("Не удалось определить установленную конфигурацию профилей.");
    }

    private async Task PollAsync()
    {
        if (_polling)
            return;
        _polling = true;
        var version = _operationVersion;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var status = await _client.GetStatusAsync(timeout.Token);
            if (version == _operationVersion)
            {
                _serviceUnavailable = false;
                ApplyStatus(status);
            }
            if (status.State is ConnectionState.Connecting or ConnectionState.Connected or ConnectionState.Blocked or ConnectionState.Faulted &&
                DateTimeOffset.UtcNow - _lastLogTime >= TimeSpan.FromSeconds(15))
                await RefreshLogCacheAsync();
        }
        catch (Exception)
        {
            if (version == _operationVersion)
            {
                if (!_serviceUnavailable)
                    Notify("Служба недоступна или занята", "Не удалось получить состояние подключения. Проверьте службу Proxy.", ToolTipIcon.Warning);
                _serviceUnavailable = true;
            }
        }
        finally { _polling = false; UpdateDisplay(); }
    }

    private async Task RefreshLogCacheAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            _lastLog = await _client.GetLogAsync(timeout.Token);
            _lastLogTime = DateTimeOffset.UtcNow;
            _logCacheUnavailable = false;
        }
        catch (Exception)
        {
            if (!_logCacheUnavailable)
                Notify("Журнал недоступен", "Не удалось обновить сохранённую копию журнала.", ToolTipIcon.Warning);
            _logCacheUnavailable = true;
        }
    }

    private async Task ConnectAsync(ConnectRequest request)
    {
        if (_connecting || _disconnecting || _loadingProfiles)
            throw new InvalidOperationException("Дождитесь завершения текущего запроса.");
        _connecting = true;
        var version = ++_operationVersion;
        UpdateDisplay();
        try
        {
            var status = await _client.ConnectAsync(request);
            if (version != _operationVersion)
                return;
            ++_operationVersion;
            _serviceUnavailable = false;
            ApplyStatus(status);
            if (status.State != ConnectionState.Connected)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(status.Error)
                    ? "Соединение не установлено. Проверьте параметры и журнал."
                    : $"Соединение не установлено. Причина: {status.Error}");
        }
        finally { _connecting = false; UpdateDisplay(); }
    }

    private async Task DisconnectAsync()
    {
        if (_disconnecting)
        {
            global::Proxy.Tray.MainForm.ShowError("Запрос ещё выполняется", new InvalidOperationException("Повторите попытку позже."));
            return;
        }
        _disconnecting = true;
        ++_operationVersion;
        UpdateDisplay();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var status = await _client.DisconnectAsync(timeout.Token);
            ++_operationVersion;
            _serviceUnavailable = false;
            ApplyStatus(status);
            if (status.State != ConnectionState.Disconnected)
                throw new InvalidOperationException("Не удалось отключить защиту. Проверьте службу и журнал.");
        }
        catch (OperationCanceledException)
        {
            global::Proxy.Tray.MainForm.ShowError("Ответ службы не получен",
                new InvalidOperationException("Отключение может продолжаться. Проверьте состояние службы и журнал."));
        }
        catch (Exception error) { global::Proxy.Tray.MainForm.ShowError("Не удалось отключиться", error); }
        finally { _disconnecting = false; UpdateDisplay(); }
    }

    private async Task<string> GetLogAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var log = await _client.GetLogAsync(timeout.Token);
            _lastLog = log;
            _lastLogTime = DateTimeOffset.UtcNow;
            return log;
        }
        catch (Exception error) when (_lastLog is not null &&
            error is IOException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException)
        {
            return $"[Сохранённая копия журнала от {_lastLogTime.ToLocalTime():G}; служба не ответила ({error.GetType().Name}).]{Environment.NewLine}{_lastLog}";
        }
    }

    private void ApplyStatus(ServiceStatus status)
    {
        var previous = _status;
        _status = status;
        foreach (var notification in NotificationPolicy.ForStatus(previous, status))
            Notify(notification.Title, notification.Message, notification.Icon);
    }

    private void UpdateDisplay()
    {
        _form.UpdateStatus(_status, _connecting, _disconnecting, _loadingProfiles, _serviceUnavailable);
        _icon.Icon = _icons.ForStatus(_status?.State, _serviceUnavailable);
        _icon.Text = _serviceUnavailable ? "Proxy — служба недоступна или занята" : _status?.State switch
        {
            ConnectionState.Connected => "Proxy — подключено",
            ConnectionState.Blocked or ConnectionState.Faulted => "Proxy — проверьте защиту",
            _ => "Proxy — отключено"
        };
    }

    private void Notify(string title, string message, ToolTipIcon icon)
    {
        _icon.BalloonTipTitle = title;
        _icon.BalloonTipText = message;
        _icon.BalloonTipIcon = icon;
        _icon.ShowBalloonTip(5000);
    }

    private void ShowWindow()
    {
        _form.Show();
        _form.WindowState = FormWindowState.Normal;
        _form.Activate();
    }

    private void Exit()
    {
        if (_connecting || _disconnecting || _loadingProfiles)
        {
            MessageBox.Show("Дождитесь завершения текущего запроса.", "Proxy", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (_status?.State is ConnectionState.Connected or ConnectionState.Blocked or ConnectionState.Faulted &&
            MessageBox.Show("Соединение и служба продолжат работать. Закрыть значок?", "Proxy",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        ExitThread();
    }

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _timer.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        _icons.Dispose();
        _form.Dispose();
        base.ExitThreadCore();
    }
}
