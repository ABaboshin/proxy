using System.Security.Cryptography;
using Proxy.Service;

namespace Proxy.Tray;

internal sealed class MainForm : Form
{
    private readonly ClientProfileStore _store;
    private readonly Func<ConnectRequest, Task> _connect;
    private readonly Func<Task> _disconnect;
    private readonly Func<Task<string>> _getLog;
    private readonly ComboBox _profiles = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _name = new(), _host = new(), _port = new(), _username = new(), _fingerprint = new();
    private readonly TextBox _relayPort = new(), _relayId = new(), _keyPath = new(), _ipv4 = new(), _ipv6 = new(), _dns = new();
    private readonly TextBox _password = new() { UseSystemPasswordChar = true };
    private readonly TextBox _passphrase = new() { UseSystemPasswordChar = true };
    private readonly CheckBox _ipv4Only = new() { Text = "IPv6-сайты без IPv4 недоступны", AutoSize = true };
    private readonly ComboBox _authentication = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _status = new() { AutoSize = true, Text = "Проверка службы..." };
    private readonly Button _connectButton = new() { Text = "Подключить", AutoSize = true };
    private readonly Button _connectWithoutVpnButton = new() { Text = "Подключить без VPN", AutoSize = true };
    private readonly Button _disconnectButton = new() { Text = "Отключить", AutoSize = true };
    private readonly Button _refreshButton = new() { Text = "Обновить", AutoSize = true };
    private List<ClientProfile> _items = [];
    private bool _updating;
    private bool _ready;

    internal MainForm(ClientProfileStore store, Func<ConnectRequest, Task> connect, Func<Task> disconnect,
        Func<Task<string>> getLog, Func<Task> reloadProfiles)
    {
        _store = store;
        _connect = connect;
        _disconnect = disconnect;
        _getLog = getLog;
        Text = "Proxy — подключение";
        Width = 720;
        Height = 760;
        MinimumSize = new Size(600, 500);
        StartPosition = FormStartPosition.CenterScreen;
        FormClosing += (_, e) => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } };

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(_status);
        var fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true, AutoSize = false };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(fields, "Профиль", _profiles);
        AddRow(fields, "Название", _name);
        AddRow(fields, "SSH-сервер", _host);
        AddRow(fields, "Порт SSH", _port);
        AddRow(fields, "Имя пользователя", _username);
        AddRow(fields, "Отпечаток ключа SSH (SHA256:...)", _fingerprint);
        AddRow(fields, "Порт ретранслятора", _relayPort);
        AddRow(fields, "UUID ретранслятора", _relayId);
        _authentication.Items.AddRange(["Пароль", "Закрытый SSH-ключ"]);
        AddRow(fields, "Способ входа", _authentication);
        var keyPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, Margin = Padding.Empty };
        keyPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        keyPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _keyPath.Dock = DockStyle.Fill;
        var browse = new Button { Text = "Обзор...", AutoSize = true };
        browse.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Title = "Выберите закрытый SSH-ключ", CheckFileExists = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                _keyPath.Text = dialog.FileName;
        };
        keyPanel.Controls.Add(_keyPath);
        keyPanel.Controls.Add(browse);
        AddRow(fields, "Файл закрытого ключа", keyPanel);
        AddRow(fields, "Пароль SSH (только на этот раз)", _password);
        AddRow(fields, "Пароль ключа (только на этот раз)", _passphrase);
        AddRow(fields, "Сохранённые пароли", new Label
        {
            Text = "Пустое поле: использовать пароль из конфигурации.", AutoSize = true
        });
        AddRow(fields, "Адрес TUN IPv4", _ipv4);
        AddRow(fields, "Адрес TUN IPv6", _ipv6);
        AddRow(fields, "DNS-сервер (напрямую)", _dns);
        AddRow(fields, "Сайты: только IPv4", _ipv4Only);
        root.Controls.Add(fields);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        buttons.Controls.Add(_refreshButton);
        AddButton(buttons, "Новый", (_, _) => NewProfile());
        AddButton(buttons, "Сохранить профиль", async (_, _) => await SaveAsync());
        AddButton(buttons, "Удалить профиль", async (_, _) => await DeleteAsync());
        buttons.Controls.Add(_connectButton);
        buttons.Controls.Add(_connectWithoutVpnButton);
        buttons.Controls.Add(_disconnectButton);
        AddButton(buttons, "Скопировать журнал", async (_, _) => await CopyLogAsync());
        AddButton(buttons, "Скрыть", (_, _) => Hide());
        root.Controls.Add(buttons);
        Controls.Add(root);
        _profiles.SelectedIndexChanged += (_, _) => SelectProfile();
        _authentication.SelectedIndexChanged += (_, _) => UpdateAuthentication();
        _connectButton.Click += async (_, _) => await ConnectAsync();
        _connectWithoutVpnButton.Click += async (_, _) => await ConnectAsync(withoutVpn: true);
        _disconnectButton.Click += async (_, _) => await _disconnect();
        _refreshButton.Click += async (_, _) => await reloadProfiles();
        NewProfile();
    }

    internal async Task LoadProfilesAsync(string initialPath, string? installationId = null, bool reloadFromConfiguration = false)
    {
        var selectedName = _profiles.SelectedIndex >= 0 ? _items[_profiles.SelectedIndex].Name : null;
        _items = (reloadFromConfiguration
            ? await _store.ReloadAsync(initialPath, installationId)
            : await _store.LoadAsync(initialPath, installationId)).ToList();
        _ready = true;
        RefreshProfiles(_items.FirstOrDefault(profile =>
            string.Equals(profile.Name, selectedName, StringComparison.OrdinalIgnoreCase))?.Name ?? _items.FirstOrDefault()?.Name);
    }

    internal void UpdateStatus(ServiceStatus? status, bool connecting, bool disconnecting, bool loading, bool serviceUnavailable)
    {
        _status.Text = disconnecting ? "Отключение..." : connecting ? "Подключение..." :
            loading ? "Загрузка профилей..." : serviceUnavailable ? "Служба недоступна или занята." : status?.State switch
        {
            ConnectionState.Disconnected => "Отключено.",
            ConnectionState.Connecting => "Подключение...",
            ConnectionState.Connected => $"Подключено{(status.WithoutVpn ? " без VPN (CMD/VNC)" : "")}: {status.ProfileName}",
            ConnectionState.Blocked => "Соединение прервано. Проверьте защиту и журнал.",
            ConnectionState.Disconnecting => "Отключение...",
            ConnectionState.Faulted => status.WithoutVpn ? "Ошибка завершения SSH без VPN. Проверьте службу и журнал." :
                "Неизвестное состояние защиты. Проверьте службу.",
            _ => "Проверка службы..."
        };
        _connectButton.Enabled = _ready && !connecting && !disconnecting && !loading && !serviceUnavailable &&
                                 status?.State == ConnectionState.Disconnected;
        _connectWithoutVpnButton.Enabled = _connectButton.Enabled;
        _refreshButton.Enabled = !connecting && !disconnecting && !loading;
        _disconnectButton.Enabled = !disconnecting && (connecting || serviceUnavailable ||
            status?.State is ConnectionState.Connecting or ConnectionState.Connected or ConnectionState.Disconnecting or
                ConnectionState.Blocked or ConnectionState.Faulted);
    }

    private static void AddRow(TableLayoutPanel panel, string label, Control control)
    {
        var row = panel.RowCount++;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) }, 0, row);
        control.Dock = DockStyle.Fill;
        control.Margin = new Padding(3);
        panel.Controls.Add(control, 1, row);
    }

    private static void AddButton(FlowLayoutPanel panel, string text, EventHandler click)
    {
        var button = new Button { Text = text, AutoSize = true };
        button.Click += click;
        panel.Controls.Add(button);
    }

    private void NewProfile()
    {
        _updating = true;
        _profiles.SelectedIndex = -1;
        _updating = false;
        _name.Clear(); _host.Clear(); _port.Text = "22"; _username.Clear(); _fingerprint.Clear();
        _relayPort.Text = "18080"; _relayId.Clear(); _authentication.SelectedIndex = 0; _keyPath.Clear();
        _password.Clear(); _passphrase.Clear(); _ipv4.Text = "172.29.0.1/30"; _ipv6.Text = "fd00:1234::1/126";
        _dns.Text = "1.1.1.1";
        _ipv4Only.Checked = false;
        UpdateAuthentication();
    }

    private void SelectProfile()
    {
        if (_updating || _profiles.SelectedIndex < 0)
            return;
        var profile = _items[_profiles.SelectedIndex];
        _name.Text = profile.Name; _host.Text = profile.Host; _port.Text = profile.Port.ToString();
        _username.Text = profile.Username; _fingerprint.Text = profile.HostKeyFingerprint;
        _relayPort.Text = profile.RelayPort.ToString(); _relayId.Text = profile.RelayUserId.ToString();
        _authentication.SelectedIndex = profile.Authentication == AuthenticationKind.Password ? 0 : 1;
        _keyPath.Text = profile.PrivateKeyPath ?? ""; _ipv4.Text = profile.Ipv4Address;
        _ipv6.Text = profile.Ipv6Address; _dns.Text = profile.DnsServer;
        _ipv4Only.Checked = profile.Ipv4Only;
        _password.Clear(); _passphrase.Clear();
        UpdateAuthentication();
    }

    private void UpdateAuthentication()
    {
        var key = _authentication.SelectedIndex == 1;
        _keyPath.Enabled = key;
        _passphrase.Enabled = key;
        _password.Enabled = !key;
    }

    private ClientProfile ReadProfile(bool withoutVpn = false)
    {
        var authentication = _authentication.SelectedIndex == 1 ? AuthenticationKind.PrivateKey : AuthenticationKind.Password;
        var saved = _profiles.SelectedIndex >= 0 ? _items[_profiles.SelectedIndex] : null;
        var profile = new ClientProfile(_name.Text.Trim(), _host.Text.Trim(), int.Parse(_port.Text), _username.Text.Trim(),
            _fingerprint.Text.Trim(), withoutVpn ? 0 : int.Parse(_relayPort.Text), withoutVpn ? Guid.Empty : Guid.Parse(_relayId.Text), authentication,
            authentication == AuthenticationKind.PrivateKey ? _keyPath.Text.Trim() : null,
            _ipv4.Text.Trim(), _ipv6.Text.Trim(), _dns.Text.Trim(), saved?.Password, saved?.Passphrase, _ipv4Only.Checked);
        profile.Validate(withoutVpn);
        return profile;
    }

    private async Task SaveAsync()
    {
        try
        {
            var profile = ReadProfile();
            var updated = _items.ToList();
            if (_profiles.SelectedIndex >= 0)
                updated.RemoveAt(_profiles.SelectedIndex);
            updated.Add(profile);
            await _store.SaveAsync(updated);
            _items = updated;
            _ready = true;
            RefreshProfiles(profile.Name);
        }
        catch (Exception error) { ShowError("Не удалось сохранить профиль", error); }
    }

    private async Task DeleteAsync()
    {
        if (_profiles.SelectedIndex < 0)
            return;
        if (MessageBox.Show(this, "Удалить выбранный профиль?", "Proxy", MessageBoxButtons.YesNo,
                MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        try
        {
            var updated = _items.ToList();
            updated.RemoveAt(_profiles.SelectedIndex);
            await _store.SaveAsync(updated);
            _items = updated;
            RefreshProfiles(updated.FirstOrDefault()?.Name);
        }
        catch (Exception error) { ShowError("Не удалось удалить профиль", error); }
    }

    private async Task ConnectAsync(bool withoutVpn = false)
    {
        byte[]? key = null;
        try
        {
            var profile = ReadProfile(withoutVpn);
            key = await profile.ReadPrivateKeyAsync();
            var credentials = profile.CreateCredentials(key, _password.Text, _passphrase.Text);
            await _connect(new ConnectRequest(profile.ToSshProfile(), profile.RelayUserId, profile.Ipv4Address,
                profile.Ipv6Address, profile.DnsServer, credentials, profile.Ipv4Only, WithoutVpn: withoutVpn));
        }
        catch (Exception error) { ShowError("Не удалось подключиться", error); }
        finally
        {
            if (key is not null)
                CryptographicOperations.ZeroMemory(key);
            _password.Clear();
            _passphrase.Clear();
        }
    }

    internal async Task CopyLogAsync()
    {
        try
        {
            var text = await _getLog();
            if (string.IsNullOrWhiteSpace(text))
                MessageBox.Show(this, "Журнал пока пуст.", "Proxy", MessageBoxButtons.OK, MessageBoxIcon.Information);
            else
            {
                Clipboard.SetText(text);
                MessageBox.Show(this, "Журнал скопирован.", "Proxy", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
        catch (Exception error) { ShowError("Не удалось скопировать журнал", error); }
    }

    private void RefreshProfiles(string? selectedName)
    {
        _updating = true;
        _profiles.Items.Clear();
        foreach (var profile in _items)
            _profiles.Items.Add(profile.Name);
        _profiles.SelectedIndex = _items.FindIndex(x => string.Equals(x.Name, selectedName, StringComparison.OrdinalIgnoreCase));
        _updating = false;
        if (_profiles.SelectedIndex >= 0)
            SelectProfile();
        else
            NewProfile();
    }

    internal static void ShowError(string description, Exception error)
    {
        var details = error.Message.Any(character => character is >= '\u0400' and <= '\u04ff')
            ? error.Message
            : $"Проверьте параметры и доступ. Тип ошибки: {error.GetType().Name}.";
        MessageBox.Show($"{description}.\n{details}", "Proxy", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
